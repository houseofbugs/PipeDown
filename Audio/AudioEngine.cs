using System.Diagnostics;
using System.Runtime.InteropServices;
using PipeDown.Dsp;
using PipeDown.Services;

namespace PipeDown.Audio;

/// <summary>
/// Manages low-jitter 48 kHz WASAPI Shared Mode I/O decoupled from neural DSP inference:
/// - Dedicated MMCSS "Pro Audio" WASAPI thread (zero inference blocking, event-driven hot-plug monitoring)
/// - Dedicated background DSP/TSE worker thread connected by lock-guarded circular float rings
/// - Configurable Smart Gaming Buffer (~60 ms shock absorber) or Low-Latency (~32 ms) with clickless fade recovery
/// - IMMNotificationClient hot-plug supervision (holds pure 0.0f silence on CABLE Input when mic disconnects)
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const int TargetSampleRate = 48000;

    private readonly VoiceIsolationProcessor _processor = new();
    private readonly AudioEndpointWatcher _endpointWatcher = new();
    private readonly AutoResetEvent _hotplugWakeEvent = new(false);

    private enum CaptureSessionOutcome
    {
        Stopped = 0,
        Disconnected = 1,
        TransientError = 2,
        PrivacyBlocked = 3
    }

    private Thread? _workerThread;
    private volatile bool _running;
    private volatile bool _gamingBufferMode = true;
    private int _topologyDirtyFlag;
    private int _monitorDeviceDirtyFlag;
    private int _cableDeviceDirtyFlag;

    private volatile string? _inputDeviceId;
    private volatile string? _inputDeviceName;
    private volatile string? _outputCableDeviceId;
    private volatile string? _monitorDeviceId;
    private volatile bool _monitorEnabled;
    private volatile bool _micMuted;
    private volatile bool _isMicDisconnectedWaiting;
    private volatile bool _isMicPrivacyBlocked;

    // One-shot A/B buffer playback over headphones
    private volatile float[]? _clipSamples;
    private volatile int _clipReadPos;

    public VoiceIsolationProcessor Processor => _processor;
    public AudioEndpointWatcher EndpointWatcher => _endpointWatcher;
    public bool IsRunning => _running;
    public bool IsMicDisconnectedWaiting => _isMicDisconnectedWaiting;
    public bool IsMicPrivacyBlocked => _isMicPrivacyBlocked;
    public string? ActiveInputDeviceId => _inputDeviceId;
    public string? ActiveOutputCableDeviceId => _outputCableDeviceId;

    public bool GamingBufferMode
    {
        get => _gamingBufferMode;
        set => _gamingBufferMode = value;
    }

    public bool MonitorEnabled
    {
        get => _monitorEnabled;
        set => _monitorEnabled = value;
    }

    public bool MicMuted
    {
        get => _micMuted;
        set => _micMuted = value;
    }

    public string? ActiveError { get; private set; }

    public event Action? DeviceTopologyChanged;

    public AudioEngine()
    {
        _endpointWatcher.DeviceStateChanged += OnEndpointChanged;
        _endpointWatcher.DeviceAdded += _ => OnEndpointChanged("", NativeMethods.DEVICE_STATE_ACTIVE);
        _endpointWatcher.DeviceRemoved += id => OnEndpointChanged(id, NativeMethods.DEVICE_STATE_NOTPRESENT);
    }

    private void OnEndpointChanged(string deviceId, uint newState)
    {
        Interlocked.Exchange(ref _topologyDirtyFlag, 1);
        _hotplugWakeEvent.Set();
        try { DeviceTopologyChanged?.Invoke(); } catch { }
    }

    public void Start(string? inputDeviceId, string? inputDeviceName, string? outputCableDeviceId, string? monitorHeadphonesId)
    {
        Stop();

        _inputDeviceId = inputDeviceId;
        _inputDeviceName = inputDeviceName;
        _outputCableDeviceId = outputCableDeviceId;
        _monitorDeviceId = monitorHeadphonesId;
        _isMicDisconnectedWaiting = false;
        _isMicPrivacyBlocked = false;
        ActiveError = null;

        if (string.IsNullOrWhiteSpace(_inputDeviceId) && string.IsNullOrWhiteSpace(_inputDeviceName))
        {
            ActiveError = "No microphone selected";
            DiagnosticLogger.Warn("AudioEngine.Start called with no input device ID or name.");
            return;
        }

        DiagnosticLogger.Info($"AudioEngine starting (micName='{_inputDeviceName ?? "(none)"}', micId='{_inputDeviceId ?? "(none)"}', cableOutId='{_outputCableDeviceId ?? "(none)"}').");
        _running = true;
        _workerThread = new Thread(SupervisorAudioLoop)
        {
            Name = "PipeDown-WASAPI-Realtime",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };
        _workerThread.SetApartmentState(ApartmentState.MTA);
        _workerThread.Start();
    }

    public void Stop()
    {
        _running = false;
        _hotplugWakeEvent.Set();
        if (_workerThread is { IsAlive: true })
        {
            _workerThread.Join(1500);
        }
        _workerThread = null;
        _isMicDisconnectedWaiting = false;
    }

    public void PlayClipToMonitor(float[]? samples)
    {
        if (samples == null || samples.Length == 0) return;
        _clipReadPos = 0;
        _clipSamples = samples;
    }

    public void StopClipPlayback()
    {
        _clipSamples = null;
        _clipReadPos = 0;
    }

    public void UpdateMonitorDevice(string? monitorHeadphonesId)
    {
        if (string.Equals(_monitorDeviceId, monitorHeadphonesId, StringComparison.OrdinalIgnoreCase))
            return;
        _monitorDeviceId = monitorHeadphonesId;
        Interlocked.Exchange(ref _monitorDeviceDirtyFlag, 1);
    }

    public void UpdateOutputCableDevice(string? outputCableDeviceId)
    {
        if (string.Equals(_outputCableDeviceId, outputCableDeviceId, StringComparison.OrdinalIgnoreCase))
            return;
        _outputCableDeviceId = outputCableDeviceId;
        Interlocked.Exchange(ref _cableDeviceDirtyFlag, 1);
        _hotplugWakeEvent.Set();
        DiagnosticLogger.Info($"AudioEngine output cable updated to '{outputCableDeviceId ?? "(none)"}'.");
    }

    public bool IsPlayingClip => _clipSamples != null;

    private sealed class AudioSampleRing
    {
        private readonly float[] _buf;
        private readonly object _lock = new();
        private int _read;
        private int _write;
        private int _count;

        public AudioSampleRing(int capacity = TargetSampleRate)
        {
            _buf = new float[capacity];
        }

        public int Count
        {
            get { lock (_lock) return _count; }
        }

        public void Write(ReadOnlySpan<float> src)
        {
            lock (_lock)
            {
                if (src.Length >= _buf.Length)
                {
                    src = src.Slice(src.Length - (_buf.Length - 1));
                    _read = 0;
                    _write = 0;
                    _count = 0;
                }

                int overflow = (_count + src.Length) - _buf.Length;
                if (overflow > 0)
                {
                    _read = (_read + overflow) % _buf.Length;
                    _count -= overflow;
                }

                int first = Math.Min(src.Length, _buf.Length - _write);
                src.Slice(0, first).CopyTo(_buf.AsSpan(_write, first));
                int rem = src.Length - first;
                if (rem > 0)
                    src.Slice(first, rem).CopyTo(_buf.AsSpan(0, rem));

                _write = (_write + src.Length) % _buf.Length;
                _count += src.Length;
            }
        }

        public int Read(Span<float> dst)
        {
            lock (_lock)
            {
                int n = Math.Min(dst.Length, _count);
                if (n <= 0) return 0;

                int first = Math.Min(n, _buf.Length - _read);
                _buf.AsSpan(_read, first).CopyTo(dst.Slice(0, first));
                int rem = n - first;
                if (rem > 0)
                    _buf.AsSpan(0, rem).CopyTo(dst.Slice(first, rem));

                _read = (_read + n) % _buf.Length;
                _count -= n;
                return n;
            }
        }

        public void TrimToCount(int targetCount)
        {
            lock (_lock)
            {
                if (_count <= targetCount) return;
                int drop = _count - Math.Max(0, targetCount);
                _read = (_read + drop) % _buf.Length;
                _count -= drop;
            }
        }
    }

    private sealed class WasapiRenderEndpoint : IDisposable
    {
        public IMMDevice? Device;
        public IAudioClient? Client;
        public IAudioRenderClient? Render;
        public int Channels;
        public uint BufferFrames;

        public static WasapiRenderEndpoint? Open(string? deviceId)
        {
            if (string.IsNullOrWhiteSpace(deviceId))
                return null;

            IMMDevice? dev = AudioDeviceManager.GetNativeDeviceById(deviceId);
            if (dev == null) return null;

            Guid iidClient = WasapiGuids.IID_IAudioClient;
            if (dev.Activate(ref iidClient, NativeMethods.CLSCTX_ALL, IntPtr.Zero, out object clientObj) != 0 ||
                clientObj is not IAudioClient client)
            {
                Marshal.ReleaseComObject(dev);
                return null;
            }

            uint flags = NativeMethods.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | NativeMethods.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
            long bufferDurationHns = 150_0000; // 150 ms jitter-immune render buffer

            int channels = 2;
            if (!InitializeFloat48k(client, 2, flags, bufferDurationHns))
            {
                channels = 1;
                if (!InitializeFloat48k(client, 1, flags, bufferDurationHns))
                {
                    Marshal.ReleaseComObject(client);
                    Marshal.ReleaseComObject(dev);
                    return null;
                }
            }

            client.GetBufferSize(out uint bufFrames);
            Guid iidRender = WasapiGuids.IID_IAudioRenderClient;
            if (client.GetService(ref iidRender, out object renderObj) != 0 || renderObj is not IAudioRenderClient render)
            {
                Marshal.ReleaseComObject(client);
                Marshal.ReleaseComObject(dev);
                return null;
            }

            client.Start();
            return new WasapiRenderEndpoint
            {
                Device = dev,
                Client = client,
                Render = render,
                Channels = channels,
                BufferFrames = bufFrames
            };
        }

        public unsafe bool WriteMonoSamples(ReadOnlySpan<float> mono)
        {
            if (Client == null || Render == null || mono.IsEmpty)
                return false;

            int hrPad = Client.GetCurrentPadding(out uint padding);
            if (hrPad == NativeMethods.AUDCLNT_E_DEVICE_INVALIDATED || hrPad == NativeMethods.AUDCLNT_E_RESOURCES_INVALIDATED)
                return false;
            if (hrPad != 0)
                return true;

            int availableSpace = (int)BufferFrames - (int)padding;
            int maxAllowedPadding = TargetSampleRate * 130 / 1000; // 130 ms cap prevents unbounded drift
            if ((int)padding > maxAllowedPadding)
                return true;

            int toWrite = Math.Min(mono.Length, availableSpace);
            if (toWrite <= 0)
                return true;

            if (Render.GetBuffer((uint)toWrite, out IntPtr ptr) != 0 || ptr == IntPtr.Zero)
                return true;

            float* dst = (float*)ptr;
            if (Channels == 1)
            {
                for (int i = 0; i < toWrite; i++)
                    dst[i] = mono[i];
            }
            else
            {
                for (int i = 0; i < toWrite; i++)
                {
                    float s = mono[i];
                    dst[i * 2] = s;
                    dst[i * 2 + 1] = s;
                }
            }

            Render.ReleaseBuffer((uint)toWrite, 0);
            return true;
        }

        public void Dispose()
        {
            try { Client?.Stop(); } catch { }
            if (Render != null) Marshal.ReleaseComObject(Render);
            if (Client != null) Marshal.ReleaseComObject(Client);
            if (Device != null) Marshal.ReleaseComObject(Device);
        }
    }

    private const int HrAccessDenied = unchecked((int)0x80070005);

    private static bool InitializeFloat48k(IAudioClient client, int channels, uint flags, long durationHns, out int hr)
    {
        WaveFormatEx fmt = WaveFormatEx.CreateIeeeFloat(TargetSampleRate, channels);
        IntPtr fmtPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
        try
        {
            Marshal.StructureToPtr(fmt, fmtPtr, false);
            hr = client.Initialize(AudioClientShareMode.Shared, flags, durationHns, 0, fmtPtr, IntPtr.Zero);
            return hr == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(fmtPtr);
        }
    }

    private static bool InitializeFloat48k(IAudioClient client, int channels, uint flags, long durationHns)
        => InitializeFloat48k(client, channels, flags, durationHns, out _);

    /// <summary>
    /// Outer hot-plug supervisor loop with MMCSS "Pro Audio" priority:
    /// runs decoupled WASAPI capture when preferred mic is connected, or holds pure 0.0f silence on CABLE Input when unplugged.
    /// </summary>
    private void SupervisorAudioLoop()
    {
        uint mmcssTaskIndex = 0;
        IntPtr mmcssHandle = IntPtr.Zero;
        try
        {
            mmcssHandle = NativeMethods.AvSetMmThreadCharacteristicsW("Pro Audio", ref mmcssTaskIndex);
            if (mmcssHandle != IntPtr.Zero)
                NativeMethods.AvSetMmThreadPriority(mmcssHandle, NativeMethods.AVRT_PRIORITY_CRITICAL);
        }
        catch { }

        float[] silence10Ms = new float[480];
        int consecutiveErrors = 0;

        try
        {
            while (_running)
            {
                string? targetMicId = ResolveReconnectablePreferredMicId();
                if (string.IsNullOrWhiteSpace(targetMicId))
                {
                    if (!_isMicDisconnectedWaiting)
                        DiagnosticLogger.Info($"Waiting for saved microphone '{_inputDeviceName ?? _inputDeviceId ?? "(unknown)"}' to come online...");

                    _isMicDisconnectedWaiting = true;
                    ActiveError = null;
                    _processor.ReportDisconnectedSilenceState();

                    WasapiRenderEndpoint? silentCable = null;
                    try
                    {
                        Interlocked.Exchange(ref _cableDeviceDirtyFlag, 0);
                        if (!string.IsNullOrWhiteSpace(_outputCableDeviceId))
                            silentCable = WasapiRenderEndpoint.Open(_outputCableDeviceId);

                        long lastCableRetryStamp = Stopwatch.GetTimestamp();
                        while (_running)
                        {
                            if (Interlocked.Exchange(ref _cableDeviceDirtyFlag, 0) != 0)
                            {
                                silentCable?.Dispose();
                                silentCable = !string.IsNullOrWhiteSpace(_outputCableDeviceId)
                                    ? WasapiRenderEndpoint.Open(_outputCableDeviceId)
                                    : null;
                            }
                            else if (silentCable == null && !string.IsNullOrWhiteSpace(_outputCableDeviceId))
                            {
                                long nowCable = Stopwatch.GetTimestamp();
                                if (nowCable - lastCableRetryStamp >= Stopwatch.Frequency)
                                {
                                    lastCableRetryStamp = nowCable;
                                    silentCable = WasapiRenderEndpoint.Open(_outputCableDeviceId);
                                }
                            }

                            silentCable?.WriteMonoSamples(silence10Ms);
                            if (_hotplugWakeEvent.WaitOne(10))
                            {
                                if (!string.IsNullOrWhiteSpace(ResolveReconnectablePreferredMicId()))
                                    break;
                            }
                            else if (Environment.TickCount64 % 500 < 15)
                            {
                                if (!string.IsNullOrWhiteSpace(ResolveReconnectablePreferredMicId()))
                                    break;
                            }
                        }
                    }
                    finally
                    {
                        silentCable?.Dispose();
                    }

                    continue;
                }

                _inputDeviceId = targetMicId;
                _isMicDisconnectedWaiting = false;

                CaptureSessionOutcome outcome = RunActiveCaptureSession(targetMicId, ref consecutiveErrors);
                if (!_running || outcome == CaptureSessionOutcome.Stopped)
                    break;

                if (outcome == CaptureSessionOutcome.Disconnected)
                {
                    _isMicDisconnectedWaiting = true;
                    _hotplugWakeEvent.WaitOne(80);
                }
                else if (outcome == CaptureSessionOutcome.PrivacyBlocked)
                {
                    _hotplugWakeEvent.WaitOne(1500);
                }
                else
                {
                    consecutiveErrors++;
                    int delayMs = Math.Min(2000, 250 * (1 << Math.Min(3, consecutiveErrors - 1)));
                    if (consecutiveErrors <= 5 || consecutiveErrors % 10 == 0)
                        DiagnosticLogger.Warn($"Transient WASAPI session error on '{_inputDeviceName ?? targetMicId}' (attempt {consecutiveErrors}, retrying in {delayMs} ms): {ActiveError ?? "unknown"}");
                    _hotplugWakeEvent.WaitOne(delayMs);
                }
            }
        }
        finally
        {
            if (mmcssHandle != IntPtr.Zero)
            {
                try { NativeMethods.AvRevertMmThreadCharacteristics(mmcssHandle); } catch { }
            }
        }
    }

    private string? ResolveReconnectablePreferredMicId()
    {
        string? prefId = _inputDeviceId;
        if (!string.IsNullOrWhiteSpace(prefId) && AudioDeviceManager.IsActiveDevicePresent(prefId))
            return prefId;

        string? prefName = _inputDeviceName;
        if (!string.IsNullOrWhiteSpace(prefName))
        {
            var captures = AudioDeviceManager.GetCaptureDevices();
            var sameHardware = captures.FirstOrDefault(d =>
                !d.IsVirtualCable &&
                string.Equals(d.Name, prefName, StringComparison.OrdinalIgnoreCase));
            if (sameHardware != null)
                return sameHardware.Id;
        }

        return null;
    }

    private unsafe CaptureSessionOutcome RunActiveCaptureSession(string activeMicId, ref int consecutiveErrors)
    {
        IMMDevice? capDevice = null;
        IAudioClient? capClient = null;
        IAudioCaptureClient? capService = null;
        EventWaitHandle? captureEvent = null;
        WasapiRenderEndpoint? cableEndpoint = null;
        WasapiRenderEndpoint? monitorEndpoint = null;
        bool monitorEndpointActive = false;

        var capRing = new AudioSampleRing(TargetSampleRate);
        var renderRing = new AudioSampleRing(TargetSampleRate);
        using var dspWakeEvent = new AutoResetEvent(false);
        int sessionActive = 1;
        Thread? dspWorkerThread = null;

        try
        {
            capDevice = AudioDeviceManager.GetNativeDeviceById(activeMicId);
            if (capDevice == null)
                return CaptureSessionOutcome.Disconnected;

            Guid iidClient = WasapiGuids.IID_IAudioClient;
            int hrAct = capDevice.Activate(ref iidClient, NativeMethods.CLSCTX_ALL, IntPtr.Zero, out object clientObj);
            if (hrAct == HrAccessDenied)
            {
                _isMicPrivacyBlocked = true;
                ActiveError = "Mic blocked by Windows Privacy";
                DiagnosticLogger.Warn($"IMMDevice.Activate returned E_ACCESSDENIED (0x{hrAct:X8}) for '{_inputDeviceName ?? activeMicId}'.");
                return CaptureSessionOutcome.PrivacyBlocked;
            }
            if (hrAct != 0 || clientObj is not IAudioClient cClient)
            {
                ActiveError = "Waiting for microphone...";
                DiagnosticLogger.Warn($"IMMDevice.Activate failed (hr=0x{hrAct:X8}) for '{_inputDeviceName ?? activeMicId}'.");
                return CaptureSessionOutcome.TransientError;
            }
            capClient = cClient;

            captureEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
            uint capFlags = NativeMethods.AUDCLNT_STREAMFLAGS_EVENTCALLBACK
                            | NativeMethods.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                            | NativeMethods.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

            long capBufferHns = 100_0000; // 100 ms shared capture buffer absorbs OS/game stalls
            int capChannels = 1;
            if (!InitializeFloat48k(capClient, 1, capFlags, capBufferHns, out int hrInit))
            {
                if (hrInit == HrAccessDenied)
                {
                    _isMicPrivacyBlocked = true;
                    ActiveError = "Mic blocked by Windows Privacy";
                    DiagnosticLogger.Warn($"IAudioClient.Initialize(1ch, event) returned E_ACCESSDENIED (0x{hrInit:X8}).");
                    return CaptureSessionOutcome.PrivacyBlocked;
                }

                capChannels = 2;
                if (!InitializeFloat48k(capClient, 2, capFlags, capBufferHns, out hrInit))
                {
                    if (hrInit == HrAccessDenied)
                    {
                        _isMicPrivacyBlocked = true;
                        ActiveError = "Mic blocked by Windows Privacy";
                        DiagnosticLogger.Warn($"IAudioClient.Initialize(2ch, event) returned E_ACCESSDENIED (0x{hrInit:X8}).");
                        return CaptureSessionOutcome.PrivacyBlocked;
                    }

                    capFlags = NativeMethods.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | NativeMethods.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                    captureEvent.Dispose();
                    captureEvent = null;

                    capChannels = 1;
                    if (!InitializeFloat48k(capClient, 1, capFlags, capBufferHns, out hrInit))
                    {
                        if (hrInit == HrAccessDenied)
                        {
                            _isMicPrivacyBlocked = true;
                            ActiveError = "Mic blocked by Windows Privacy";
                            DiagnosticLogger.Warn($"IAudioClient.Initialize(1ch, poll) returned E_ACCESSDENIED (0x{hrInit:X8}).");
                            return CaptureSessionOutcome.PrivacyBlocked;
                        }

                        capChannels = 2;
                        if (!InitializeFloat48k(capClient, 2, capFlags, capBufferHns, out hrInit))
                        {
                            if (hrInit == HrAccessDenied)
                            {
                                _isMicPrivacyBlocked = true;
                                ActiveError = "Mic blocked by Windows Privacy";
                                DiagnosticLogger.Warn($"IAudioClient.Initialize(2ch, poll) returned E_ACCESSDENIED (0x{hrInit:X8}).");
                                return CaptureSessionOutcome.PrivacyBlocked;
                            }

                            ActiveError = "Couldn't open this microphone — retrying...";
                            DiagnosticLogger.Warn($"IAudioClient.Initialize failed all modes (last hr=0x{hrInit:X8}) for '{_inputDeviceName ?? activeMicId}'.");
                            return CaptureSessionOutcome.TransientError;
                        }
                    }
                }
            }

            if (captureEvent != null)
            {
                capClient.SetEventHandle(captureEvent.SafeWaitHandle.DangerousGetHandle());
            }

            Guid iidCap = WasapiGuids.IID_IAudioCaptureClient;
            int hrSvc = capClient.GetService(ref iidCap, out object capObj);
            if (hrSvc != 0 || capObj is not IAudioCaptureClient cService)
            {
                ActiveError = "Couldn't start listening to this microphone";
                DiagnosticLogger.Warn($"GetService(IAudioCaptureClient) failed (hr=0x{hrSvc:X8}).");
                return CaptureSessionOutcome.TransientError;
            }
            capService = cService;

            Interlocked.Exchange(ref _cableDeviceDirtyFlag, 0);
            if (!string.IsNullOrWhiteSpace(_outputCableDeviceId))
            {
                cableEndpoint = WasapiRenderEndpoint.Open(_outputCableDeviceId);
            }

            int hrStart = capClient.Start();
            if (hrStart == HrAccessDenied)
            {
                _isMicPrivacyBlocked = true;
                ActiveError = "Mic blocked by Windows Privacy";
                DiagnosticLogger.Warn($"IAudioClient.Start returned E_ACCESSDENIED (0x{hrStart:X8}).");
                return CaptureSessionOutcome.PrivacyBlocked;
            }
            if (hrStart != 0)
            {
                ActiveError = "Waiting for microphone...";
                DiagnosticLogger.Warn($"IAudioClient.Start failed (hr=0x{hrStart:X8}) for '{_inputDeviceName ?? activeMicId}'.");
                return CaptureSessionOutcome.TransientError;
            }

            consecutiveErrors = 0;
            _isMicPrivacyBlocked = false;
            ActiveError = null;
            DiagnosticLogger.Info($"WASAPI capture active: mic='{_inputDeviceName ?? activeMicId}', ch={capChannels}, eventMode={captureEvent != null}, cableOpen={cableEndpoint != null}.");

            // Dedicated DSP + ONNX inference worker thread decoupled from real-time MMCSS Pro Audio WASAPI packet draining
            dspWorkerThread = new Thread(() =>
            {
                const int hop = 256;
                float[] dspIn = new float[hop];
                float[] dspOut = new float[hop];
                int cpuCores = Math.Max(1, Environment.ProcessorCount);
                long windowStartStamp = Stopwatch.GetTimestamp();
                long dspTicksAccum = 0;
                float measuredCpuPercent = 0.25f;

                while (Volatile.Read(ref sessionActive) == 1 && _running)
                {
                    dspWakeEvent.WaitOne(8);
                    while (Volatile.Read(ref sessionActive) == 1 && _running && capRing.Count >= hop)
                    {
                        int read = capRing.Read(dspIn);
                        if (read <= 0) break;

                        float cushionMs = _gamingBufferMode ? 60.0f : 32.0f;
                        long t0 = Stopwatch.GetTimestamp();
                        _processor.Process(dspIn.AsSpan(0, read), dspOut.AsSpan(0, read), measuredCpuPercent, 10.0f + cushionMs);
                        long t1 = Stopwatch.GetTimestamp();
                        dspTicksAccum += (t1 - t0);

                        renderRing.Write(dspOut.AsSpan(0, read));

                        long wallElapsed = t1 - windowStartStamp;
                        if (wallElapsed >= Stopwatch.Frequency / 2)
                        {
                            float rawCpu = (float)((double)dspTicksAccum / (wallElapsed * cpuCores) * 100.0);
                            measuredCpuPercent = Math.Clamp(rawCpu, 0.05f, 99f);
                            dspTicksAccum = 0;
                            windowStartStamp = t1;
                        }
                    }
                }
            })
            {
                Name = "PipeDown-DSP-Worker",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            dspWorkerThread.SetApartmentState(ApartmentState.MTA);
            dspWorkerThread.Start();

            float[] monoIn = new float[4096];
            float[] monoOut = new float[4096];
            float[] clipMix = new float[4096];

            bool primed = false;
            bool needFadeIn = false;
            float muteEnvelope = _micMuted ? 0f : 1f;
            const float muteRampStep = 1.0f / 240.0f; // Clickless 5 ms ramp at 48 kHz
            long lastPresenceCheckStamp = Stopwatch.GetTimestamp();
            long oneSecondTicks = Stopwatch.Frequency;
            Interlocked.Exchange(ref _topologyDirtyFlag, 0);

            while (_running)
            {
                if (captureEvent != null)
                    captureEvent.WaitOne(12);
                else
                    Thread.Sleep(4);

                long nowStamp = Stopwatch.GetTimestamp();
                if (Interlocked.Exchange(ref _cableDeviceDirtyFlag, 0) != 0)
                {
                    cableEndpoint?.Dispose();
                    cableEndpoint = !string.IsNullOrWhiteSpace(_outputCableDeviceId)
                        ? WasapiRenderEndpoint.Open(_outputCableDeviceId)
                        : null;
                    DiagnosticLogger.Info($"Rebound live virtual output cable (open={cableEndpoint != null}).");
                }

                if (Interlocked.Exchange(ref _topologyDirtyFlag, 0) != 0 || (nowStamp - lastPresenceCheckStamp) >= oneSecondTicks)
                {
                    lastPresenceCheckStamp = nowStamp;
                    if (!AudioDeviceManager.IsActiveDevicePresent(activeMicId))
                    {
                        DiagnosticLogger.Info($"Active microphone '{_inputDeviceName ?? activeMicId}' disappeared; switching to waiting mode.");
                        return CaptureSessionOutcome.Disconnected;
                    }

                    if (cableEndpoint == null && !string.IsNullOrWhiteSpace(_outputCableDeviceId))
                    {
                        cableEndpoint = WasapiRenderEndpoint.Open(_outputCableDeviceId);
                        if (cableEndpoint != null)
                            DiagnosticLogger.Info("Virtual output cable came online and attached successfully.");
                    }
                }

                bool needMonitor = _monitorEnabled || _clipSamples != null;
                if (Interlocked.Exchange(ref _monitorDeviceDirtyFlag, 0) != 0 && monitorEndpointActive)
                {
                    monitorEndpoint?.Dispose();
                    monitorEndpoint = null;
                    monitorEndpointActive = false;
                }

                if (needMonitor && !monitorEndpointActive && !string.IsNullOrWhiteSpace(_monitorDeviceId))
                {
                    if (_monitorDeviceId != _outputCableDeviceId)
                        monitorEndpoint = WasapiRenderEndpoint.Open(_monitorDeviceId);
                    monitorEndpointActive = true;
                }
                else if (!needMonitor && monitorEndpointActive)
                {
                    monitorEndpoint?.Dispose();
                    monitorEndpoint = null;
                    monitorEndpointActive = false;
                }

                while (true)
                {
                    int hrNext = capService.GetNextPacketSize(out uint packetFrames);
                    if (hrNext == NativeMethods.AUDCLNT_E_DEVICE_INVALIDATED ||
                        hrNext == NativeMethods.AUDCLNT_E_RESOURCES_INVALIDATED ||
                        hrNext == NativeMethods.AUDCLNT_E_SERVICE_NOT_RUNNING)
                    {
                        DiagnosticLogger.Warn($"GetNextPacketSize invalidated (hr=0x{hrNext:X8}).");
                        return CaptureSessionOutcome.Disconnected;
                    }

                    if (hrNext != 0 || packetFrames == 0)
                        break;

                    int hrBuf = capService.GetBuffer(out IntPtr dataPtr, out uint framesRead, out uint bufferFlags, out _, out _);
                    if (hrBuf == NativeMethods.AUDCLNT_E_DEVICE_INVALIDATED || hrBuf == NativeMethods.AUDCLNT_E_RESOURCES_INVALIDATED)
                    {
                        DiagnosticLogger.Warn($"GetBuffer invalidated (hr=0x{hrBuf:X8}).");
                        return CaptureSessionOutcome.Disconnected;
                    }
                    if (hrBuf != 0)
                        break;

                    int frames = (int)Math.Min(framesRead, (uint)monoIn.Length);
                    bool silent = (bufferFlags & NativeMethods.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;

                    if (silent)
                    {
                        Array.Clear(monoIn, 0, frames);
                    }
                    else
                    {
                        float* src = (float*)dataPtr;
                        if (capChannels == 1)
                        {
                            for (int i = 0; i < frames; i++)
                                monoIn[i] = src[i];
                        }
                        else
                        {
                            for (int i = 0; i < frames; i++)
                            {
                                float l = src[i * 2];
                                float r = src[i * 2 + 1];
                                monoIn[i] = MathF.Abs(l) > MathF.Abs(r) * 8f ? l : (l + r) * 0.5f;
                            }
                        }
                    }

                    capService.ReleaseBuffer(framesRead);

                    // Push raw captured samples to DSP worker immediately without blocking WASAPI
                    capRing.Write(monoIn.AsSpan(0, frames));
                    dspWakeEvent.Set();

                    int targetCushion = _gamingBufferMode ? 2880 : 1536; // 60 ms Smart Gaming Buffer vs 32 ms Low-Latency
                    int available = renderRing.Count;

                    if (!primed)
                    {
                        if (available >= targetCushion)
                        {
                            primed = true;
                            needFadeIn = true;
                        }
                        else
                        {
                            Array.Clear(monoOut, 0, frames);
                        }
                    }

                    if (primed)
                    {
                        if (available > targetCushion + 3360)
                        {
                            renderRing.TrimToCount(targetCushion + 768);
                            needFadeIn = true;
                        }

                        int got = renderRing.Read(monoOut.AsSpan(0, frames));
                        if (got < frames)
                        {
                            // Smooth fade-out on underrun tail so momentary stalls never click
                            int fadeLen = Math.Min(96, got);
                            for (int k = 0; k < fadeLen; k++)
                                monoOut[got - fadeLen + k] *= 1f - (float)(k + 1) / fadeLen;
                            Array.Clear(monoOut, got, frames - got);
                            primed = false;
                            needFadeIn = true;
                        }
                        else if (needFadeIn)
                        {
                            int fadeLen = Math.Min(96, frames);
                            for (int k = 0; k < fadeLen; k++)
                                monoOut[k] *= (float)(k + 1) / fadeLen;
                            needFadeIn = false;
                        }
                    }

                    // Clickless Quick Mic Mute ("Cough / Talk Privately") silences outbound stream across Discord & all games
                    float targetMuteGain = _micMuted ? 0f : 1f;
                    if (muteEnvelope != targetMuteGain || targetMuteGain == 0f)
                    {
                        for (int k = 0; k < frames; k++)
                        {
                            if (muteEnvelope < targetMuteGain)
                                muteEnvelope = MathF.Min(1f, muteEnvelope + muteRampStep);
                            else if (muteEnvelope > targetMuteGain)
                                muteEnvelope = MathF.Max(0f, muteEnvelope - muteRampStep);
                            monoOut[k] *= muteEnvelope;
                        }
                    }

                    if (cableEndpoint != null && !cableEndpoint.WriteMonoSamples(monoOut.AsSpan(0, frames)))
                    {
                        cableEndpoint.Dispose();
                        cableEndpoint = WasapiRenderEndpoint.Open(_outputCableDeviceId);
                    }

                    var activeClip = _clipSamples;
                    if (activeClip != null)
                    {
                        int pos = _clipReadPos;
                        int remain = activeClip.Length - pos;
                        if (remain <= 0)
                        {
                            _clipSamples = null;
                        }
                        else
                        {
                            int copy = Math.Min(frames, remain);
                            Array.Copy(activeClip, pos, clipMix, 0, copy);
                            if (copy < frames)
                                Array.Clear(clipMix, copy, frames - copy);
                            _clipReadPos = pos + copy;
                            if (_clipReadPos >= activeClip.Length)
                                _clipSamples = null;

                            if (monitorEndpoint != null && !monitorEndpoint.WriteMonoSamples(clipMix.AsSpan(0, frames)))
                            {
                                monitorEndpoint.Dispose();
                                monitorEndpoint = WasapiRenderEndpoint.Open(_monitorDeviceId);
                            }
                            else if (monitorEndpoint == null && _monitorDeviceId == _outputCableDeviceId)
                            {
                                cableEndpoint?.WriteMonoSamples(clipMix.AsSpan(0, frames));
                            }
                        }
                    }
                    else if (_monitorEnabled && monitorEndpoint != null)
                    {
                        if (!monitorEndpoint.WriteMonoSamples(monoOut.AsSpan(0, frames)))
                        {
                            monitorEndpoint.Dispose();
                            monitorEndpoint = WasapiRenderEndpoint.Open(_monitorDeviceId);
                        }
                    }
                }
            }

            return CaptureSessionOutcome.Stopped;
        }
        catch (COMException ex) when (ex.HResult == HrAccessDenied)
        {
            _isMicPrivacyBlocked = true;
            ActiveError = "Mic blocked by Windows Privacy";
            DiagnosticLogger.Warn($"COMException E_ACCESSDENIED (0x{ex.HResult:X8}) in capture session.");
            return CaptureSessionOutcome.PrivacyBlocked;
        }
        catch (COMException ex)
        {
            DiagnosticLogger.Warn($"COMException in capture session (hr=0x{ex.HResult:X8}): {ex.Message}");
            return CaptureSessionOutcome.Disconnected;
        }
        catch (Exception ex)
        {
            ActiveError = "Microphone interrupted — retrying...";
            DiagnosticLogger.Error("Unexpected exception in capture session", ex);
            return CaptureSessionOutcome.TransientError;
        }
        finally
        {
            Volatile.Write(ref sessionActive, 0);
            dspWakeEvent.Set();
            if (dspWorkerThread is { IsAlive: true })
                dspWorkerThread.Join(1200);

            try { capClient?.Stop(); } catch { }
            cableEndpoint?.Dispose();
            monitorEndpoint?.Dispose();
            captureEvent?.Dispose();
            if (capService != null) Marshal.ReleaseComObject(capService);
            if (capClient != null) Marshal.ReleaseComObject(capClient);
            if (capDevice != null) Marshal.ReleaseComObject(capDevice);
        }
    }

    public void Dispose()
    {
        Stop();
        _endpointWatcher.Dispose();
        _hotplugWakeEvent.Dispose();
        _processor.Dispose();
    }
}
