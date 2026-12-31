using System.Diagnostics;
using PipeDown.Dsp;
using PipeDown.Services;

namespace PipeDown.Audio;

/// <summary>
/// Decoupled real-time 48 kHz PipeWire / PulseAudio streaming engine for Linux:
/// - Dedicated capture thread (pa_simple_read, 256-sample / 5.33 ms hops) into a lock-guarded float ring
/// - Dedicated DSP + virtual-sink playback thread (VoiceIsolationProcessor -> pipedown_virtual_sink)
/// - Independent non-blocking headphone monitor & 10-second A/B test playback thread
/// - Event-driven hot-plug supervisor (`pactl subscribe`) with graceful silence holding and auto-reconnect
/// </summary>
public sealed unsafe class LinuxAudioEngine : IDisposable
{
    public const int TargetSampleRate = 48000;
    private const int HopSamples = 256; // 5.33 ms @ 48 kHz
    private const int CaptureRingCapacity = 16384;
    private const int MonitorRingCapacity = 16384;

    private readonly VoiceIsolationProcessor _processor = new();
    private readonly AutoResetEvent _hotplugWakeEvent = new(false);

    private Thread? _supervisorThread;
    private Thread? _watcherThread;
    private Process? _subscribeProcess;

    private volatile bool _running;
    private volatile bool _gamingBufferMode = true;
    private volatile bool _monitorEnabled;
    private volatile bool _micMuted;
    private volatile bool _isMicDisconnectedWaiting;

    private volatile string? _inputSourceId;
    private volatile string? _inputSourceName;
    private volatile string? _outputSinkName;
    private volatile string? _monitorSinkId;

    private int _topologyDirtyFlag;
    private int _monitorDirtyFlag;

    // One-shot A/B test clip playback
    private volatile float[]? _clipSamples;
    private volatile int _clipReadPos;

    public VoiceIsolationProcessor Processor => _processor;
    public RealtimeTelemetry Telemetry => _processor.Telemetry;
    public bool IsRunning => _running;
    public bool IsMicDisconnectedWaiting => _isMicDisconnectedWaiting;
    public string? ActiveInputDeviceId => _inputSourceId;
    public string? ActiveOutputSinkName => _outputSinkName;
    public string? ActiveError { get; private set; }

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

    public event Action? DeviceTopologyChanged;

    public LinuxAudioEngine()
    {
        StartTopologyWatcher();
    }

    public void Start(string? inputSourceId, string? inputSourceName, string? outputSinkName, string? monitorSinkId)
    {
        Stop();

        _inputSourceId = inputSourceId;
        _inputSourceName = inputSourceName;
        _outputSinkName = outputSinkName;
        _monitorSinkId = monitorSinkId;
        _isMicDisconnectedWaiting = false;
        ActiveError = null;

        if (string.IsNullOrWhiteSpace(_inputSourceId) && string.IsNullOrWhiteSpace(_inputSourceName))
        {
            ActiveError = "No microphone selected";
            LinuxDiagnosticLogger.Warn("LinuxAudioEngine.Start called with no input source.");
            return;
        }

        LinuxDiagnosticLogger.Info($"LinuxAudioEngine starting (mic='{_inputSourceName ?? _inputSourceId}', sink='{_outputSinkName ?? "(none)"}').");
        _running = true;
        _supervisorThread = new Thread(SupervisorLoop)
        {
            Name = "PipeDown-Linux-Supervisor",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };
        _supervisorThread.Start();
    }

    public void UpdateMonitorDevice(string? monitorSinkId)
    {
        _monitorSinkId = monitorSinkId;
        Interlocked.Exchange(ref _monitorDirtyFlag, 1);
    }

    public void PlayAudioClip(float[] samples48k)
    {
        if (samples48k == null || samples48k.Length == 0)
            return;
        _clipReadPos = 0;
        _clipSamples = samples48k;
    }

    public void StopAudioClip()
    {
        _clipSamples = null;
        _clipReadPos = 0;
    }

    public void Stop()
    {
        _running = false;
        _hotplugWakeEvent.Set();
        try { _supervisorThread?.Join(2500); } catch { }
        _supervisorThread = null;
        _isMicDisconnectedWaiting = false;
    }

    private void StartTopologyWatcher()
    {
        _watcherThread = new Thread(TopologyWatcherLoop)
        {
            Name = "PipeDown-PA-Subscribe",
            IsBackground = true
        };
        _watcherThread.Start();
    }

    private void TopologyWatcherLoop()
    {
        while (true)
        {
            try
            {
                var psi = new ProcessStartInfo("pactl", "subscribe")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.Environment["LC_ALL"] = "C";
                using var proc = Process.Start(psi);
                _subscribeProcess = proc;
                if (proc == null)
                    return;

                long lastNotifyTicks = 0;
                while (!proc.HasExited)
                {
                    string? line = proc.StandardOutput.ReadLine();
                    if (line == null)
                        break;

                    bool relevant = (line.Contains(" on source ", StringComparison.OrdinalIgnoreCase) ||
                                     line.Contains(" on sink ", StringComparison.OrdinalIgnoreCase) ||
                                     line.Contains(" on card ", StringComparison.OrdinalIgnoreCase)) &&
                                    (line.Contains("'new'", StringComparison.OrdinalIgnoreCase) ||
                                     line.Contains("'remove'", StringComparison.OrdinalIgnoreCase));
                    if (!relevant)
                        continue;

                    long now = Stopwatch.GetTimestamp();
                    if ((now - lastNotifyTicks) * 1000.0 / Stopwatch.Frequency < 350.0)
                        continue;
                    lastNotifyTicks = now;

                    Interlocked.Exchange(ref _topologyDirtyFlag, 1);
                    _hotplugWakeEvent.Set();
                    try { DeviceTopologyChanged?.Invoke(); } catch { }
                }
            }
            catch
            {
                // pactl may not exist in minimal headless CI containers; exit watcher quietly
                return;
            }
            finally
            {
                _subscribeProcess = null;
            }

            Thread.Sleep(2000);
        }
    }

    private void SupervisorLoop()
    {
        while (_running)
        {
            bool ok = RunStreamingSession(out bool disconnected, out string? error);
            if (!_running)
                break;

            if (disconnected)
            {
                _isMicDisconnectedWaiting = true;
                ActiveError = error ?? "Waiting for microphone...";
                _processor.ReportDisconnectedSilenceState();

                // Feed pure silence to virtual sink briefly and wait for hot-plug or retry
                _hotplugWakeEvent.WaitOne(1200);

                // Attempt to re-resolve microphone by saved name if its PulseAudio ID changed
                try
                {
                    var caps = LinuxAudioDeviceManager.GetCaptureDevices();
                    var resolved = LinuxAudioDeviceManager.ResolveSavedOrInitialMicrophone(
                        caps, _inputSourceId, _inputSourceName, out _);
                    if (resolved != null)
                    {
                        _inputSourceId = resolved.Id;
                        _inputSourceName = resolved.Name;
                    }
                }
                catch { }
            }
            else if (!ok)
            {
                ActiveError = error ?? "Audio stream interrupted";
                _hotplugWakeEvent.WaitOne(1000);
            }
        }
    }

    private bool RunStreamingSession(out bool disconnected, out string? error)
    {
        disconnected = false;
        error = null;

        string? capDev = _inputSourceId;
        string? sinkDev = _outputSinkName;

        var sampleSpec = new PulseSimpleInterop.PaSampleSpec
        {
            Format = PulseSimpleInterop.PA_SAMPLE_FLOAT32LE,
            Rate = TargetSampleRate,
            Channels = 1
        };

        var capAttr = new PulseSimpleInterop.PaBufferAttr
        {
            MaxLength = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO,
            TLength = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO,
            PreBuf = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO,
            MinReq = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO,
            FragSize = HopSamples * sizeof(float) // 5.33 ms capture hops
        };

        IntPtr capHandle = IntPtr.Zero;
        IntPtr outHandle = IntPtr.Zero;
        IntPtr monHandle = IntPtr.Zero;

        try
        {
            capHandle = PulseSimpleInterop.pa_simple_new(
                null,
                "PipeDown",
                PulseSimpleInterop.PA_STREAM_RECORD,
                string.IsNullOrWhiteSpace(capDev) ? null : capDev,
                "PipeDown Mic Capture",
                ref sampleSpec,
                IntPtr.Zero,
                ref capAttr,
                out int capErr);

            if (capHandle == IntPtr.Zero)
            {
                disconnected = true;
                error = $"Capture open failed: {PulseSimpleInterop.GetErrorString(capErr)}";
                LinuxDiagnosticLogger.Warn($"Capture stream open failed on '{capDev}': {error}");
                return false;
            }

            if (!string.IsNullOrWhiteSpace(sinkDev))
            {
                uint targetFrames = _gamingBufferMode ? 2880u : 1440u; // 60 ms shock absorber vs 30 ms low-latency
                var outAttr = new PulseSimpleInterop.PaBufferAttr
                {
                    MaxLength = targetFrames * 2 * sizeof(float),
                    TLength = targetFrames * sizeof(float),
                    PreBuf = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO,
                    MinReq = HopSamples * sizeof(float),
                    FragSize = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO
                };

                outHandle = PulseSimpleInterop.pa_simple_new(
                    null,
                    "PipeDown",
                    PulseSimpleInterop.PA_STREAM_PLAYBACK,
                    sinkDev,
                    "PipeDown Clean Voice Out",
                    ref sampleSpec,
                    IntPtr.Zero,
                    ref outAttr,
                    out int outErr);

                if (outHandle == IntPtr.Zero)
                {
                    LinuxDiagnosticLogger.Warn($"Virtual sink open failed on '{sinkDev}': {PulseSimpleInterop.GetErrorString(outErr)}");
                }
            }

            _isMicDisconnectedWaiting = false;
            ActiveError = null;
            Interlocked.Exchange(ref _topologyDirtyFlag, 0);

            // Lock-guarded ring buffer decoupling real-time capture from DSP inference
            float[] capRing = new float[CaptureRingCapacity];
            int capRead = 0, capWrite = 0, capCount = 0;
            object capRingLock = new();
            using var capDataSignal = new AutoResetEvent(false);

            float[] monRing = new float[MonitorRingCapacity];
            int monRead = 0, monWrite = 0, monCount = 0;
            object monRingLock = new();
            using var monDataSignal = new AutoResetEvent(false);

            int sessionAlive = 1;
            bool captureFailed = false;
            string? captureError = null;

            // Dedicated capture thread
            var capThread = new Thread(() =>
            {
                float[] readBuf = new float[HopSamples];
                while (_running && Volatile.Read(ref sessionAlive) != 0)
                {
                    int rc;
                    int paErr;
                    fixed (float* pRead = readBuf)
                    {
                        rc = PulseSimpleInterop.pa_simple_read(capHandle, pRead, (nuint)(HopSamples * sizeof(float)), out paErr);
                    }

                    if (rc < 0)
                    {
                        captureFailed = true;
                        captureError = PulseSimpleInterop.GetErrorString(paErr);
                        Volatile.Write(ref sessionAlive, 0);
                        capDataSignal.Set();
                        break;
                    }

                    lock (capRingLock)
                    {
                        int maxQueued = _gamingBufferMode ? 4800 : 2400; // cap ring drift at 100 ms / 50 ms
                        if (capCount > maxQueued)
                        {
                            int drop = capCount - HopSamples * 2;
                            capRead = (capRead + drop) % CaptureRingCapacity;
                            capCount -= drop;
                        }

                        for (int i = 0; i < HopSamples; i++)
                        {
                            capRing[capWrite] = readBuf[i];
                            capWrite++;
                            if (capWrite == CaptureRingCapacity) capWrite = 0;
                        }
                        capCount += HopSamples;
                    }
                    capDataSignal.Set();
                }
            })
            {
                Name = "PipeDown-PA-Capture",
                IsBackground = true,
                Priority = ThreadPriority.Highest
            };

            // Dedicated monitor + A/B clip playback thread
            var monThread = new Thread(() =>
            {
                float[] monBuf = new float[HopSamples];
                while (_running && Volatile.Read(ref sessionAlive) != 0)
                {
                    bool wantMon = _monitorEnabled || _clipSamples != null;
                    bool dirty = Interlocked.Exchange(ref _monitorDirtyFlag, 0) != 0;

                    if ((!wantMon || dirty) && monHandle != IntPtr.Zero)
                    {
                        try { PulseSimpleInterop.pa_simple_free(monHandle); } catch { }
                        monHandle = IntPtr.Zero;
                    }

                    if (!wantMon)
                    {
                        monDataSignal.WaitOne(80);
                        continue;
                    }

                    if (monHandle == IntPtr.Zero)
                    {
                        var monAttr = new PulseSimpleInterop.PaBufferAttr
                        {
                            MaxLength = 4096 * sizeof(float),
                            TLength = 1920 * sizeof(float),
                            PreBuf = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO,
                            MinReq = HopSamples * sizeof(float),
                            FragSize = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO
                        };

                        string? mDev = string.IsNullOrWhiteSpace(_monitorSinkId) ? null : _monitorSinkId;
                        if (LinuxAudioDeviceManager.IsVirtualDeviceName(mDev))
                            mDev = null;

                        monHandle = PulseSimpleInterop.pa_simple_new(
                            null,
                            "PipeDown",
                            PulseSimpleInterop.PA_STREAM_PLAYBACK,
                            mDev,
                            "PipeDown Headphone Monitor",
                            ref sampleSpec,
                            IntPtr.Zero,
                            ref monAttr,
                            out _);

                        if (monHandle == IntPtr.Zero)
                        {
                            Thread.Sleep(200);
                            continue;
                        }
                    }

                    bool hasSamples = false;
                    float[]? clip = _clipSamples;
                    if (clip != null)
                    {
                        int pos = _clipReadPos;
                        int avail = clip.Length - pos;
                        if (avail <= 0)
                        {
                            _clipSamples = null;
                            _clipReadPos = 0;
                        }
                        else
                        {
                            int take = Math.Min(HopSamples, avail);
                            Array.Copy(clip, pos, monBuf, 0, take);
                            if (take < HopSamples)
                                Array.Clear(monBuf, take, HopSamples - take);
                            _clipReadPos = pos + take;
                            hasSamples = true;
                        }
                    }
                    else
                    {
                        lock (monRingLock)
                        {
                            if (monCount >= HopSamples)
                            {
                                for (int i = 0; i < HopSamples; i++)
                                {
                                    monBuf[i] = monRing[monRead];
                                    monRead++;
                                    if (monRead == MonitorRingCapacity) monRead = 0;
                                }
                                monCount -= HopSamples;
                                hasSamples = true;
                            }
                        }
                    }

                    if (!hasSamples)
                    {
                        monDataSignal.WaitOne(20);
                        continue;
                    }

                    fixed (float* pMon = monBuf)
                    {
                        int rc = PulseSimpleInterop.pa_simple_write(monHandle, pMon, (nuint)(HopSamples * sizeof(float)), out _);
                        if (rc < 0)
                        {
                            try { PulseSimpleInterop.pa_simple_free(monHandle); } catch { }
                            monHandle = IntPtr.Zero;
                        }
                    }
                }

                if (monHandle != IntPtr.Zero)
                {
                    try { PulseSimpleInterop.pa_simple_free(monHandle); } catch { }
                    monHandle = IntPtr.Zero;
                }
            })
            {
                Name = "PipeDown-PA-Monitor",
                IsBackground = true
            };

            capThread.Start();
            monThread.Start();

            float[] dspIn = new float[HopSamples];
            float[] dspOut = new float[HopSamples];
            float smoothedCpuPct = 0f;
            float baseLatencyMs = _gamingBufferMode ? 45f : 22f;

            while (_running && Volatile.Read(ref sessionAlive) != 0)
            {
                bool gotHop = false;
                lock (capRingLock)
                {
                    if (capCount >= HopSamples)
                    {
                        for (int i = 0; i < HopSamples; i++)
                        {
                            dspIn[i] = capRing[capRead];
                            capRead++;
                            if (capRead == CaptureRingCapacity) capRead = 0;
                        }
                        capCount -= HopSamples;
                        gotHop = true;
                    }
                }

                if (!gotHop)
                {
                    capDataSignal.WaitOne(25);
                    continue;
                }

                long t0 = Stopwatch.GetTimestamp();
                _processor.Process(dspIn, dspOut, smoothedCpuPct, baseLatencyMs);
                double hopMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                float instCpu = (float)Math.Clamp((hopMs / 5.333) * (100.0 / Math.Max(1, Environment.ProcessorCount)), 0.0, 100.0);
                smoothedCpuPct = 0.92f * smoothedCpuPct + 0.08f * instCpu;

                if (_micMuted)
                    Array.Clear(dspOut, 0, HopSamples);

                if (outHandle != IntPtr.Zero)
                {
                    fixed (float* pOut = dspOut)
                    {
                        int wrc = PulseSimpleInterop.pa_simple_write(outHandle, pOut, (nuint)(HopSamples * sizeof(float)), out int wErr);
                        if (wrc < 0)
                        {
                            LinuxDiagnosticLogger.Warn($"Virtual sink write error: {PulseSimpleInterop.GetErrorString(wErr)}");
                            Volatile.Write(ref sessionAlive, 0);
                            break;
                        }
                    }
                }

                if (_monitorEnabled && _clipSamples == null)
                {
                    lock (monRingLock)
                    {
                        if (monCount > 3840)
                        {
                            int drop = monCount - HopSamples * 2;
                            monRead = (monRead + drop) % MonitorRingCapacity;
                            monCount -= drop;
                        }
                        for (int i = 0; i < HopSamples; i++)
                        {
                            monRing[monWrite] = dspOut[i];
                            monWrite++;
                            if (monWrite == MonitorRingCapacity) monWrite = 0;
                        }
                        monCount += HopSamples;
                    }
                    monDataSignal.Set();
                }
            }

            Volatile.Write(ref sessionAlive, 0);
            capDataSignal.Set();
            monDataSignal.Set();
            try { capThread.Join(1200); } catch { }
            try { monThread.Join(1200); } catch { }

            if (captureFailed)
            {
                disconnected = true;
                error = captureError ?? "Microphone disconnected";
                return false;
            }
            return true;
        }
        finally
        {
            if (capHandle != IntPtr.Zero)
            {
                try { PulseSimpleInterop.pa_simple_free(capHandle); } catch { }
            }
            if (outHandle != IntPtr.Zero)
            {
                try { PulseSimpleInterop.pa_simple_free(outHandle); } catch { }
            }
        }
    }

    public void Dispose()
    {
        Stop();
        try
        {
            if (_subscribeProcess != null && !_subscribeProcess.HasExited)
                _subscribeProcess.Kill(entireProcessTree: true);
        }
        catch { }
        _processor.Dispose();
        _hotplugWakeEvent.Dispose();
    }
}
