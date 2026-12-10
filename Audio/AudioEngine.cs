using System.Diagnostics;
using System.Runtime.InteropServices;
using PipeDown.Dsp;

namespace PipeDown.Audio;

/// <summary>
/// Manages low-latency 48 kHz WASAPI Shared Mode Capture -> VoiceIsolationProcessor -> Virtual Cable Render + Headphone Monitor + A/B Clip Playback.
/// Includes Phase 3.3 IMMNotificationClient hot-plug resilience: if the preferred physical mic disconnects or sleeps,
/// holds pure digital silence (0.0f) on CABLE Input (never falling back to an open webcam mic) and hot-reconnects automatically on wake/replug.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const int TargetSampleRate = 48000;

    private readonly VoiceIsolationProcessor _processor = new();
    private readonly AudioEndpointWatcher _endpointWatcher = new();
    private readonly AutoResetEvent _hotplugWakeEvent = new(false);

    private Thread? _workerThread;
    private volatile bool _running;

    private volatile string? _inputDeviceId;
    private volatile string? _inputDeviceName;
    private volatile string? _outputCableDeviceId;
    private volatile string? _monitorDeviceId;
    private volatile bool _monitorEnabled;
    private volatile bool _isMicDisconnectedWaiting;

    // One-shot A/B buffer playback over headphones
    private volatile float[]? _clipSamples;
    private volatile int _clipReadPos;

    public VoiceIsolationProcessor Processor => _processor;
    public AudioEndpointWatcher EndpointWatcher => _endpointWatcher;
    public bool IsRunning => _running;
    public bool IsMicDisconnectedWaiting => _isMicDisconnectedWaiting;
    public string? ActiveInputDeviceId => _inputDeviceId;

    public bool MonitorEnabled
    {
        get => _monitorEnabled;
        set => _monitorEnabled = value;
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
        ActiveError = null;

        if (string.IsNullOrWhiteSpace(_inputDeviceId))
        {
            ActiveError = "No physical microphone selected.";
            return;
        }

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
            _workerThread.Join(1000);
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

    public bool IsPlayingClip => _clipSamples != null;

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
            long bufferDurationHns = 30_0000; // 30 ms safety buffer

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
            int maxAllowedPadding = TargetSampleRate * 28 / 1000; // 28 ms cap prevents drift accumulation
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

    private static bool InitializeFloat48k(IAudioClient client, int channels, uint flags, long durationHns)
    {
        WaveFormatEx fmt = WaveFormatEx.CreateIeeeFloat(TargetSampleRate, channels);
        IntPtr fmtPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WaveFormatEx>());
        try
        {
            Marshal.StructureToPtr(fmt, fmtPtr, false);
            int hr = client.Initialize(AudioClientShareMode.Shared, flags, durationHns, 0, fmtPtr, IntPtr.Zero);
            return hr == 0;
        }
        finally
        {
            Marshal.FreeHGlobal(fmtPtr);
        }
    }

    /// <summary>
    /// Outer hot-plug supervisor loop: runs active WASAPI capture when preferred mic is connected,
    /// or enters clean silence-hold mode (feeding 0.0f to CABLE Input) if unplugged/sleeping until that mic returns.
    /// </summary>
    private void SupervisorAudioLoop()
    {
        float[] silence10Ms = new float[480]; // 10 ms @ 48 kHz

        while (_running)
        {
            string? targetMicId = ResolveReconnectablePreferredMicId();
            if (string.IsNullOrWhiteSpace(targetMicId))
            {
                // Preferred physical mic is unplugged or asleep -> hold pure silence on CABLE Input, never fall back to webcam!
                _isMicDisconnectedWaiting = true;
                ActiveError = null;
                _processor.ReportDisconnectedSilenceState();

                WasapiRenderEndpoint? silentCable = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(_outputCableDeviceId))
                        silentCable = WasapiRenderEndpoint.Open(_outputCableDeviceId);

                    while (_running)
                    {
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
            ActiveError = null;

            bool disconnectedDuringStream = RunActiveCaptureSession(targetMicId);
            if (_running && disconnectedDuringStream)
            {
                _isMicDisconnectedWaiting = true;
                Thread.Sleep(50);
            }
            else if (_running)
            {
                break;
            }
        }
    }

    private string? ResolveReconnectablePreferredMicId()
    {
        string? prefId = _inputDeviceId;
        if (!string.IsNullOrWhiteSpace(prefId) && AudioDeviceManager.IsActiveDevicePresent(prefId))
            return prefId;

        // If Windows re-enumerated the same USB headset/mic on a different USB port, match by exact hardware friendly name (never a virtual cable or different mic!)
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

    private unsafe bool RunActiveCaptureSession(string activeMicId)
    {
        IMMDevice? capDevice = null;
        IAudioClient? capClient = null;
        IAudioCaptureClient? capService = null;
        EventWaitHandle? captureEvent = null;
        WasapiRenderEndpoint? cableEndpoint = null;
        WasapiRenderEndpoint? monitorEndpoint = null;
        bool monitorEndpointActive = false;

        try
        {
            capDevice = AudioDeviceManager.GetNativeDeviceById(activeMicId);
            if (capDevice == null)
                return true; // Device disappeared right before open -> enter silence-hold

            Guid iidClient = WasapiGuids.IID_IAudioClient;
            if (capDevice.Activate(ref iidClient, NativeMethods.CLSCTX_ALL, IntPtr.Zero, out object clientObj) != 0 ||
                clientObj is not IAudioClient cClient)
            {
                return true;
            }
            capClient = cClient;

            captureEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
            uint capFlags = NativeMethods.AUDCLNT_STREAMFLAGS_EVENTCALLBACK
                            | NativeMethods.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
                            | NativeMethods.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;

            long capBufferHns = 20_0000; // 20 ms low-latency shared capture buffer
            int capChannels = 1;
            if (!InitializeFloat48k(capClient, 1, capFlags, capBufferHns))
            {
                capChannels = 2;
                if (!InitializeFloat48k(capClient, 2, capFlags, capBufferHns))
                {
                    capFlags = NativeMethods.AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | NativeMethods.AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
                    captureEvent.Dispose();
                    captureEvent = null;

                    capChannels = 1;
                    if (!InitializeFloat48k(capClient, 1, capFlags, capBufferHns))
                    {
                        capChannels = 2;
                        if (!InitializeFloat48k(capClient, 2, capFlags, capBufferHns))
                        {
                            ActiveError = "Microphone driver rejected standard 48 kHz WASAPI shared capture.";
                            return false;
                        }
                    }
                }
            }

            if (captureEvent != null)
            {
                capClient.SetEventHandle(captureEvent.SafeWaitHandle.DangerousGetHandle());
            }

            Guid iidCap = WasapiGuids.IID_IAudioCaptureClient;
            if (capClient.GetService(ref iidCap, out object capObj) != 0 || capObj is not IAudioCaptureClient cService)
            {
                ActiveError = "Could not initialize WASAPI capture service.";
                return false;
            }
            capService = cService;

            if (!string.IsNullOrWhiteSpace(_outputCableDeviceId))
            {
                cableEndpoint = WasapiRenderEndpoint.Open(_outputCableDeviceId);
            }

            if (capClient.Start() != 0)
                return true;

            float[] monoIn = new float[4096];
            float[] monoOut = new float[4096];
            float[] clipMix = new float[4096];

            int cpuCores = Math.Max(1, Environment.ProcessorCount);
            long windowStartStamp = Stopwatch.GetTimestamp();
            long dspTicksAccum = 0;
            float measuredCpuPercent = 0.15f;
            const float baseWasapiLatencyMs = 10.0f;

            while (_running)
            {
                if (captureEvent != null)
                    captureEvent.WaitOne(12);
                else
                    Thread.Sleep(4);

                if (!AudioDeviceManager.IsActiveDevicePresent(activeMicId))
                    return true; // Unplugged!

                bool needMonitor = _monitorEnabled || _clipSamples != null;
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
                        return true; // USB/wireless mic disconnected -> supervisor enters silence-hold
                    }

                    if (hrNext != 0 || packetFrames == 0)
                        break;

                    int hrBuf = capService.GetBuffer(out IntPtr dataPtr, out uint framesRead, out uint bufferFlags, out _, out _);
                    if (hrBuf == NativeMethods.AUDCLNT_E_DEVICE_INVALIDATED || hrBuf == NativeMethods.AUDCLNT_E_RESOURCES_INVALIDATED)
                        return true;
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

                    long t0 = Stopwatch.GetTimestamp();
                    _processor.Process(monoIn.AsSpan(0, frames), monoOut.AsSpan(0, frames), measuredCpuPercent, baseWasapiLatencyMs);
                    long t1 = Stopwatch.GetTimestamp();
                    dspTicksAccum += (t1 - t0);

                    long wallElapsed = t1 - windowStartStamp;
                    if (wallElapsed >= Stopwatch.Frequency / 2)
                    {
                        float rawCpu = (float)((double)dspTicksAccum / (wallElapsed * cpuCores) * 100.0);
                        measuredCpuPercent = Math.Clamp(rawCpu, 0.05f, 99f);
                        dspTicksAccum = 0;
                        windowStartStamp = t1;
                    }

                    if (cableEndpoint != null && !cableEndpoint.WriteMonoSamples(monoOut.AsSpan(0, frames)))
                    {
                        // Virtual cable endpoint reset -> reopen lazily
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

            return false;
        }
        catch (COMException)
        {
            return true; // Device invalidated mid-call -> recover via silence-hold supervisor
        }
        catch (Exception ex)
        {
            ActiveError = $"Audio stream error: {ex.Message}";
            return false;
        }
        finally
        {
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
