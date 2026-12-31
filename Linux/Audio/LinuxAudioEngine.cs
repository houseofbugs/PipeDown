using System.Diagnostics;
using PipeDown.Dsp;
using PipeDown.Services;

namespace PipeDown.Audio;

public enum AudioEngineState
{
    Stopped = 0,
    Starting = 1,
    Streaming = 2,
    WaitingForMic = 3,
    Degraded = 4,
    Failed = 5
}

public sealed class AudioSessionMetrics
{
    public long DroppedCaptureFrames { get; init; }
    public int PeakCaptureQueueFrames { get; init; }
    public double OldestQueuedCaptureAgeMs { get; init; }
    public double LastHopInferenceMs { get; init; }
    public double LastWriteDurationMs { get; init; }
    public double MaxWriteDurationMs { get; init; }
    public long LastConfirmedWriteAgeMs { get; init; } = -1;
}

/// <summary>
/// Hardened real-time 48 kHz PipeWire / PulseAudio streaming engine for Linux:
/// - Strict generation-tracked privacy gates for Mute and Voice Enrollment (zero leaked samples across transitions)
/// - Decoupled 3-thread audio pipeline (Capture -> DSP -> Output Writer) with bounded 40-hop (213.33 ms) burst ceiling
///   and whole-hop oldest-discard accounting under sustained pressure
/// - Each native PulseAudio handle is opened and freed exclusively by its owning thread (zero cross-thread use-after-free)
/// - Explicit lifecycle states (Stopped/Starting/Streaming/WaitingForMic/Degraded/Failed) and verified write health
/// - Ownership-gated topology watcher (`pactl subscribe`) started explicitly only by the primary instance
/// </summary>
public sealed unsafe class LinuxAudioEngine : IDisposable
{
    public const int TargetSampleRate = 48000;
    public const int HopSamples = 256; // 5.333 ms @ 48 kHz
    public const int CaptureRingCapacity = 16384; // 64 hops backing ring
    public const int CaptureBurstHops = 40;       // 10,240 frames = 213.33 ms unified burst budget
    public const int CaptureBurstFrames = CaptureBurstHops * HopSamples;
    private const int OutputRingHops = 8;         // Bounded writer decoupling inside unified 40-hop budget
    private const int CaptureQueueMaxHops = CaptureBurstHops - OutputRingHops; // 32 + 8 = 40 hops total ceiling
    private const int MonitorRingCapacity = 16384;
    private const int ProcessorFlushZeroHops = 28; // 7,168 samples = 149.3 ms > max hybrid+RNNoise+gate delay (~95 ms)

    private readonly VoiceIsolationProcessor _processor = new();
    private readonly AutoResetEvent _hotplugWakeEvent = new(false);

    // Serializes mute, enrollment, generation transitions, and gate state
    private readonly object _gateLock = new();
    private long _audioGeneration = 1;
    private bool _micMuted;
    private bool _confirmedMuted;
    private long _confirmedWriteGeneration;
    private bool _enrollmentActive;
    private long _enrollmentSessionId;
    private bool _preEnrollmentMutedState;
    private bool _needsCaptureServerFlush;
    private bool _needsProcessorReset;
    private bool _liveOutputGateOpen = true;
    private bool _resetFailedHoldSilence;
    private long _activePendingInvalidateGen;

    // Session lifecycle lock
    private readonly object _sessionLock = new();
    private SessionContext? _activeSession;
    private volatile bool _disposed;
    private volatile bool _shutdown;
    private volatile bool _gamingBufferMode = true;
    private volatile bool _monitorEnabled;
    private volatile AudioEngineState _state = AudioEngineState.Stopped;
    private volatile string? _activeError;
    private volatile bool _isMicDisconnectedWaiting;

    // Topology watcher (started explicitly via StartTopologyWatcher() only after instance ownership!)
    private readonly object _watcherLock = new();
    private Thread? _watcherThread;
    private Process? _subscribeProcess;
    private CancellationTokenSource? _watcherCts;
    private bool _watcherStarted;

    // One-shot A/B test clip playback (invalidated on mute / enrollment / stop)
    private volatile float[]? _clipSamples;
    private volatile int _clipReadPos;
    private volatile string? _monitorSinkId;
    private int _monitorDirtyFlag;

    // Live metrics
    private long _droppedCaptureFrames;
    private int _peakCaptureQueueFrames;
    private long _lastConfirmedWriteTick;
    private double _oldestQueuedAgeMs;
    private double _lastHopInferenceMs;
    private double _lastWriteDurationMs;
    private double _maxWriteDurationMs;

    private sealed class SessionContext
    {
        public required string InputSourceId { get; init; }
        public required string InputSourceName { get; init; }
        public required string OutputSinkName { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public Thread? SupervisorThread { get; set; }
        public readonly ManualResetEventSlim Completed = new(false);
        public volatile bool TimedOutStopping;
    }

    private sealed class HopSlot
    {
        public readonly float[] Samples = new float[HopSamples];
        public long Generation;
        public long CaptureTimestampTicks;
        public bool IsSilence;
        public bool IsEnrollmentOnly;
    }

    public VoiceIsolationProcessor Processor => _processor;
    public RealtimeTelemetry Telemetry => _processor.Telemetry;
    public AudioEngineState State => _state;
    public bool IsRunning => _activeSession != null && !_activeSession.Cts.IsCancellationRequested && _state is AudioEngineState.Starting or AudioEngineState.Streaming or AudioEngineState.WaitingForMic or AudioEngineState.Degraded;
    public bool IsStreamingHealthy => _state == AudioEngineState.Streaming && HasConfirmedWriteForCurrentGeneration;
    public bool IsMicDisconnectedWaiting => _isMicDisconnectedWaiting;
    public bool IsEnrollmentActive { get { lock (_gateLock) return _enrollmentActive || _processor.IsRecordingEnrollment; } }
    public string? ActiveInputDeviceId => _activeSession?.InputSourceId;
    public string? ActiveOutputSinkName => _activeSession?.OutputSinkName;
    public string? ActiveError => _activeError;

    public bool HasConfirmedWriteForCurrentGeneration
    {
        get
        {
            long tick = Interlocked.Read(ref _lastConfirmedWriteTick);
            if (tick <= 0) return false;
            lock (_gateLock)
            {
                return _confirmedWriteGeneration > 0 && _activeSession != null && !_activeSession.Cts.IsCancellationRequested;
            }
        }
    }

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
        get { lock (_gateLock) return _micMuted; }
        set => SetMicMuted(value);
    }

    public bool IsConfirmedMuted
    {
        get { lock (_gateLock) return _micMuted && _confirmedMuted; }
    }

    public AudioSessionMetrics GetMetrics()
    {
        long lastTick = Interlocked.Read(ref _lastConfirmedWriteTick);
        long ageMs = lastTick > 0
            ? (long)Math.Max(0, (Stopwatch.GetTimestamp() - lastTick) * 1000.0 / Stopwatch.Frequency)
            : -1;
        return new AudioSessionMetrics
        {
            DroppedCaptureFrames = Interlocked.Read(ref _droppedCaptureFrames),
            PeakCaptureQueueFrames = Volatile.Read(ref _peakCaptureQueueFrames),
            OldestQueuedCaptureAgeMs = Volatile.Read(ref _oldestQueuedAgeMs),
            LastHopInferenceMs = Volatile.Read(ref _lastHopInferenceMs),
            LastWriteDurationMs = Volatile.Read(ref _lastWriteDurationMs),
            MaxWriteDurationMs = Volatile.Read(ref _maxWriteDurationMs),
            LastConfirmedWriteAgeMs = ageMs
        };
    }

    public event Action? DeviceTopologyChanged;

    public LinuxAudioEngine()
    {
        // Note: Topology watcher is NOT started in constructor so non-owner / test instances
        // never spawn `pactl subscribe` child processes. Call StartTopologyWatcher() after ownership!
    }

    /// <summary>
    /// Starts the background `pactl subscribe` hot-plug watcher. Must only be called by the owning instance.
    /// </summary>
    public void StartTopologyWatcher()
    {
        lock (_watcherLock)
        {
            if (_disposed || _shutdown || _watcherStarted)
                return;

            _watcherStarted = true;
            _watcherCts = new CancellationTokenSource();
            _watcherThread = new Thread(() => TopologyWatcherLoop(_watcherCts.Token))
            {
                Name = "PipeDown-PA-Subscribe",
                IsBackground = true
            };
            _watcherThread.Start();
        }
    }

    /// <summary>
    /// Generation-serialized mute transition:
    /// - Immediately closes the live output gate and increments session generation
    /// - Invalidates queued capture, output, clip, and monitor audio
    /// - On unmute, keeps gate closed until server capture backlog is flushed and DSP history is reset on its owner
    /// </summary>
    public void SetMicMuted(bool muted)
    {
        lock (_gateLock)
        {
            if (_micMuted == muted && !_resetFailedHoldSilence)
                return;

            _micMuted = muted;
            _audioGeneration++;
            _activePendingInvalidateGen = _audioGeneration;
            _liveOutputGateOpen = false;
            _confirmedMuted = false;
            _clipSamples = null;
            _clipReadPos = 0;

            if (muted)
            {
                _needsProcessorReset = true;
            }
            else
            {
                _resetFailedHoldSilence = false;
                _needsCaptureServerFlush = true;
                _needsProcessorReset = true;
            }
        }
    }

    /// <summary>
    /// Starts private voice enrollment under strict output isolation.
    /// Closes live &amp; monitor output gates, invalidates queued audio, and routes consented capture
    /// solely to the enrollment recorder while sending pure 0.0f silence to the virtual microphone.
    /// </summary>
    public (bool Started, long SessionId, string? Error) StartPrivateEnrollment(EnrollmentRole role, float durationSeconds = 15f, bool appendBlockedSlot = false)
    {
        lock (_gateLock)
        {
            if (_disposed || _shutdown)
                return (false, 0, "Audio engine is shutting down.");

            if (_activeSession == null || _activeSession.Cts.IsCancellationRequested)
                return (false, 0, "Microphone stream is not active.");

            if (_enrollmentActive || _processor.IsRecordingEnrollment)
                return (false, 0, "Voice recording is already in progress.");

            _preEnrollmentMutedState = _micMuted;
            _enrollmentActive = true;
            _enrollmentSessionId++;
            _audioGeneration++;
            _activePendingInvalidateGen = _audioGeneration;
            _liveOutputGateOpen = false;
            _confirmedMuted = false;
            _clipSamples = null;
            _clipReadPos = 0;
            _needsProcessorReset = true;

            try
            {
                _processor.StartVoiceEnrollmentRecording(role, durationSeconds, appendBlockedSlot);
            }
            catch (Exception ex)
            {
                _enrollmentActive = false;
                _needsProcessorReset = true;
                return (false, 0, ex.Message);
            }

            return (true, _enrollmentSessionId, null);
        }
    }

    /// <summary>
    /// Finishes the active enrollment session if and only if sessionId matches the current enrollment.
    /// Keeps virtual output strictly silent until live processor state is reset on its owning thread.
    /// </summary>
    public (bool Success, bool WasStale, string Message, EnrollmentRole Role, NeuralVoiceEnrollment TargetTse, SpeakerEmbeddingProfile Embedding) FinishPrivateEnrollment(long expectedSessionId)
    {
        lock (_gateLock)
        {
            if (!_enrollmentActive || _enrollmentSessionId != expectedSessionId)
            {
                return (false, true, "Enrollment was canceled or superseded.", EnrollmentRole.TargetKeep, new NeuralVoiceEnrollment(), new SpeakerEmbeddingProfile());
            }
        }

        // Run ONNX voiceprint extraction outside the fast audio gate lock, while keeping _enrollmentActive = true
        // so live output stays 100% pure 0.0f silence throughout extraction!
        var result = _processor.FinishVoiceEnrollment();

        lock (_gateLock)
        {
            bool stale = !_enrollmentActive || _enrollmentSessionId != expectedSessionId;
            if (stale)
            {
                // Enrollment was canceled while FinishVoiceEnrollment was computing — discard result!
                return (false, true, "Enrollment was canceled before completion.", result.Role, new NeuralVoiceEnrollment(), new SpeakerEmbeddingProfile());
            }

            _enrollmentActive = false;
            _audioGeneration++;
            _activePendingInvalidateGen = _audioGeneration;
            _liveOutputGateOpen = false;
            _micMuted = _preEnrollmentMutedState;
            _needsCaptureServerFlush = !_micMuted;
            _needsProcessorReset = true;
        }

        return (result.Success, false, result.Message, result.Role, result.TargetTse, result.Embedding);
    }

    /// <summary>
    /// Cancels any active enrollment, clears private capture buffers, and restores prior mute state cleanly.
    /// </summary>
    public void CancelPrivateEnrollment()
    {
        lock (_gateLock)
        {
            bool wasActive = _enrollmentActive || _processor.IsRecordingEnrollment;
            _enrollmentActive = false;
            _enrollmentSessionId++;
            try { _processor.CancelEnrollmentRecording(); } catch { }

            if (wasActive)
            {
                _audioGeneration++;
                _activePendingInvalidateGen = _audioGeneration;
                _liveOutputGateOpen = false;
                _micMuted = _preEnrollmentMutedState;
                _needsCaptureServerFlush = !_micMuted;
                _needsProcessorReset = true;
            }
        }
    }

    public void Start(string? inputSourceId, string? inputSourceName, string? outputSinkName, string? monitorSinkId)
    {
        if (_disposed || _shutdown)
            return;

        Stop();

        if (string.IsNullOrWhiteSpace(inputSourceId) && string.IsNullOrWhiteSpace(inputSourceName))
        {
            _activeError = "No microphone selected";
            _state = AudioEngineState.Failed;
            LinuxDiagnosticLogger.Warn("LinuxAudioEngine.Start called with no input source.");
            return;
        }

        if (string.IsNullOrWhiteSpace(outputSinkName))
        {
            _activeError = "No virtual output sink available";
            _state = AudioEngineState.Failed;
            LinuxDiagnosticLogger.Warn("LinuxAudioEngine.Start rejected: outputSinkName is null/empty.");
            return;
        }

        lock (_sessionLock)
        {
            // Refuse to spin up a replacement session against the shared _processor if a prior session timed out stopping
            if (_activeSession != null && !_activeSession.Completed.IsSet)
            {
                _activeError = "Previous audio session is still unwinding";
                _state = AudioEngineState.Failed;
                LinuxDiagnosticLogger.Error("Refusing to start overlapping session while prior session has not released processor.");
                return;
            }

            _monitorSinkId = monitorSinkId;
            _isMicDisconnectedWaiting = false;
            _activeError = null;
            _state = AudioEngineState.Starting;
            Interlocked.Exchange(ref _droppedCaptureFrames, 0);
            Volatile.Write(ref _peakCaptureQueueFrames, 0);
            Interlocked.Exchange(ref _lastConfirmedWriteTick, 0);
            Volatile.Write(ref _maxWriteDurationMs, 0);

            lock (_gateLock)
            {
                _audioGeneration++;
                _activePendingInvalidateGen = _audioGeneration;
                _confirmedWriteGeneration = 0;
                _confirmedMuted = false;
                _resetFailedHoldSilence = false;
                _liveOutputGateOpen = !_micMuted && !_enrollmentActive && !_processor.IsRecordingEnrollment;
                _needsProcessorReset = true;
                _needsCaptureServerFlush = false;
            }

            var ctx = new SessionContext
            {
                InputSourceId = inputSourceId ?? "",
                InputSourceName = inputSourceName ?? inputSourceId ?? "",
                OutputSinkName = outputSinkName,
                Cts = new CancellationTokenSource()
            };

            _activeSession = ctx;
            LinuxDiagnosticLogger.Info($"LinuxAudioEngine starting (mic='{ctx.InputSourceName}', sink='{ctx.OutputSinkName}').");

            ctx.SupervisorThread = new Thread(() => SupervisorLoop(ctx))
            {
                Name = "PipeDown-Linux-Supervisor",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            ctx.SupervisorThread.Start();
        }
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

        lock (_gateLock)
        {
            if (_enrollmentActive || _processor.IsRecordingEnrollment)
                return;
        }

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
        SessionContext? sessionToStop;
        lock (_sessionLock)
        {
            sessionToStop = _activeSession;
            if (sessionToStop == null)
            {
                _state = AudioEngineState.Stopped;
                return;
            }

            CancelPrivateEnrollment();
            _clipSamples = null;
            _clipReadPos = 0;
            try { sessionToStop.Cts.Cancel(); } catch { }
            _hotplugWakeEvent.Set();
        }

        bool exitedCleanly = false;
        try
        {
            exitedCleanly = sessionToStop.Completed.Wait(3500);
            if (exitedCleanly)
                sessionToStop.SupervisorThread?.Join(500);
        }
        catch { }

        lock (_sessionLock)
        {
            if (exitedCleanly)
            {
                if (_activeSession == sessionToStop)
                    _activeSession = null;
                try { sessionToStop.Cts.Dispose(); } catch { }
                try { sessionToStop.Completed.Dispose(); } catch { }
                _isMicDisconnectedWaiting = false;
                if (_state != AudioEngineState.Failed)
                    _state = AudioEngineState.Stopped;
            }
            else
            {
                sessionToStop.TimedOutStopping = true;
                _state = AudioEngineState.Failed;
                _activeError = "Audio session stop timed out waiting on PulseAudio I/O";
                LinuxDiagnosticLogger.Error("Audio session stop timed out; retaining session guard to prevent overlapping processor access.");
            }
        }
    }

    private void TopologyWatcherLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_shutdown)
        {
            Process? proc = null;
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
                psi.Environment["LANG"] = "C";
                proc = Process.Start(psi);
                if (proc == null)
                    return;

                lock (_watcherLock)
                {
                    _subscribeProcess = proc;
                    if (_shutdown || ct.IsCancellationRequested)
                    {
                        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                        return;
                    }
                }

                // Drain stderr asynchronously so child never deadlocks on a full pipe
                _ = proc.StandardError.ReadToEndAsync(ct).ContinueWith(_ => { }, TaskContinuationOptions.None);

                long lastNotifyTicks = 0;
                while (!proc.HasExited && !ct.IsCancellationRequested && !_shutdown)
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

                    _hotplugWakeEvent.Set();
                    if (!_shutdown && !ct.IsCancellationRequested)
                    {
                        try { DeviceTopologyChanged?.Invoke(); } catch { }
                    }
                }
            }
            catch
            {
                if (_shutdown || ct.IsCancellationRequested)
                    return;
            }
            finally
            {
                lock (_watcherLock)
                {
                    if (_subscribeProcess == proc)
                        _subscribeProcess = null;
                }
                if (proc != null)
                {
                    try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                    try { proc.Dispose(); } catch { }
                }
            }

            if (_shutdown || ct.IsCancellationRequested)
                break;

            try { ct.WaitHandle.WaitOne(2000); } catch { break; }
        }
    }

    private void SupervisorLoop(SessionContext ctx)
    {
        var ct = ctx.Cts.Token;
        try
        {
            string currentInputId = ctx.InputSourceId;
            string currentInputName = ctx.InputSourceName;

            while (!ct.IsCancellationRequested && !_shutdown)
            {
                bool ok = RunStreamingSession(ctx, currentInputId, ct, out bool disconnected, out string? error);
                if (ct.IsCancellationRequested || _shutdown)
                    break;

                if (disconnected)
                {
                    // Device loss must cancel any in-flight voice enrollment so stale partial audio is discarded
                    CancelPrivateEnrollment();
                    _isMicDisconnectedWaiting = true;
                    _state = AudioEngineState.WaitingForMic;
                    _activeError = error ?? "Waiting for microphone...";
                    _processor.ReportDisconnectedSilenceState();

                    WaitHandle.WaitAny([ct.WaitHandle, _hotplugWakeEvent], 1200);
                    if (ct.IsCancellationRequested || _shutdown)
                        break;

                    try
                    {
                        var caps = LinuxAudioDeviceManager.GetCaptureDevices();
                        var resolved = LinuxAudioDeviceManager.ResolveSavedOrInitialMicrophone(
                            caps, currentInputId, currentInputName, out _);
                        if (resolved != null)
                        {
                            currentInputId = resolved.Id;
                            currentInputName = resolved.Name;
                        }
                    }
                    catch { }
                }
                else if (!ok)
                {
                    CancelPrivateEnrollment();
                    _state = AudioEngineState.Failed;
                    _activeError = error ?? "Audio stream interrupted";
                    WaitHandle.WaitAny([ct.WaitHandle, _hotplugWakeEvent], 1000);
                }
            }
        }
        finally
        {
            ctx.Completed.Set();
        }
    }

    /// <summary>
    /// Resets all VoiceIsolationProcessor internal delay lines on the processor-owning thread.
    /// Must ONLY be called on the DSP thread so zero concurrent access occurs.
    /// </summary>
    private bool ResetProcessorHistoryOnOwner()
    {
        try
        {
            _processor.DeepFilterNet.ResetStreamAlignment();
            _processor.TseEngine.ResetStreamAlignment();
            _processor.RnNoise.ResetStreamAlignment();
            _processor.DualGate.Reset();

            // Drain _processor._outputRing, _dfnAlignRing, click shaver, HP biquad, and leveler with pure zeros
            Span<float> zeroIn = stackalloc float[HopSamples];
            Span<float> discardOut = stackalloc float[HopSamples];
            zeroIn.Clear();
            for (int i = 0; i < ProcessorFlushZeroHops; i++)
            {
                _processor.Process(zeroIn, discardOut, 0f, 0f);
            }
            return true;
        }
        catch (Exception ex)
        {
            LinuxDiagnosticLogger.Error("Failed to reset DSP processor history during privacy transition", ex);
            return false;
        }
    }

    private bool RunStreamingSession(
        SessionContext ctx,
        string captureDeviceId,
        CancellationToken ct,
        out bool disconnected,
        out string? error)
    {
        disconnected = false;
        error = null;

        var sampleSpec = new PulseSimpleInterop.PaSampleSpec
        {
            Format = PulseSimpleInterop.PA_SAMPLE_FLOAT32LE,
            Rate = TargetSampleRate,
            Channels = 1
        };

        // Bounded circular hop queues (whole-hop slots carry generation + silence/enrollment metadata)
        var capSlots = new HopSlot[CaptureBurstHops + 2];
        for (int i = 0; i < capSlots.Length; i++) capSlots[i] = new HopSlot();
        int capHead = 0, capTail = 0, capCount = 0;
        long capDroppedFrames = 0;
        int capPeakFrames = 0;
        object capQueueLock = new();
        using var capDataSignal = new AutoResetEvent(false);

        var outSlots = new HopSlot[OutputRingHops + 2];
        for (int i = 0; i < outSlots.Length; i++) outSlots[i] = new HopSlot();
        int outHead = 0, outTail = 0, outCount = 0;
        object outQueueLock = new();
        using var outDataSignal = new AutoResetEvent(false);
        using var outSpaceSignal = new AutoResetEvent(false);

        float[] monRing = new float[MonitorRingCapacity];
        int monRead = 0, monWrite = 0, monCount = 0;
        object monRingLock = new();
        using var monDataSignal = new AutoResetEvent(false);

        int sessionAlive = 1;
        int captureEof = 0;
        int dspDone = 0;
        bool captureFailed = false;
        string? captureError = null;
        string? outputError = null;

        // Open-sync signals so we immediately know whether capture & virtual sink opened cleanly
        using var capOpenedEvt = new ManualResetEventSlim(false);
        using var outOpenedEvt = new ManualResetEventSlim(false);
        bool capOpenOk = false;
        bool outOpenOk = false;

        // Helper: scrub queued hops older than currentGen to pure silence in place (preserves cadence, zero audio leak!)
        void ScrubQueuedHopsToSilence(long minValidGen)
        {
            lock (capQueueLock)
            {
                for (int n = 0; n < capCount; n++)
                {
                    int idx = (capHead + n) % capSlots.Length;
                    if (capSlots[idx].Generation < minValidGen)
                    {
                        Array.Clear(capSlots[idx].Samples, 0, HopSamples);
                        capSlots[idx].IsSilence = true;
                        capSlots[idx].IsEnrollmentOnly = false;
                        capSlots[idx].Generation = minValidGen;
                    }
                }
            }
            lock (outQueueLock)
            {
                for (int n = 0; n < outCount; n++)
                {
                    int idx = (outHead + n) % outSlots.Length;
                    if (outSlots[idx].Generation < minValidGen)
                    {
                        Array.Clear(outSlots[idx].Samples, 0, HopSamples);
                        outSlots[idx].IsSilence = true;
                        outSlots[idx].Generation = minValidGen;
                    }
                }
            }
            lock (monRingLock)
            {
                monRead = 0;
                monWrite = 0;
                monCount = 0;
            }
        }

        // =====================================================================
        // THREAD 1: CAPTURE OWNER (sole owner of capHandle open/read/flush/free)
        // =====================================================================
        var capThread = new Thread(() =>
        {
            IntPtr capHandle = IntPtr.Zero;
            try
            {
                var capAttr = new PulseSimpleInterop.PaBufferAttr
                {
                    MaxLength = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO,
                    TLength = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO,
                    PreBuf = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO,
                    MinReq = PulseSimpleInterop.PA_BUFFER_ATTR_AUTO,
                    FragSize = HopSamples * sizeof(float)
                };

                capHandle = PulseSimpleInterop.pa_simple_new(
                    null,
                    "PipeDown",
                    PulseSimpleInterop.PA_STREAM_RECORD,
                    string.IsNullOrWhiteSpace(captureDeviceId) ? null : captureDeviceId,
                    "PipeDown Mic Capture",
                    ref sampleSpec,
                    IntPtr.Zero,
                    ref capAttr,
                    out int capErr);

                if (capHandle == IntPtr.Zero)
                {
                    captureFailed = true;
                    captureError = $"Capture open failed: {PulseSimpleInterop.GetErrorString(capErr)}";
                    LinuxDiagnosticLogger.Warn($"Capture stream open failed on '{captureDeviceId}': {captureError}");
                    capOpenOk = false;
                    capOpenedEvt.Set();
                    return;
                }

                capOpenOk = true;
                capOpenedEvt.Set();

                // Wait until output sink open result is decided before streaming
                outOpenedEvt.Wait(ct);
                if (!outOpenOk)
                    return;

                float[] readBuf = new float[HopSamples];
                long lastHandledInvalidateGen = 0;

                while (!ct.IsCancellationRequested && Volatile.Read(ref sessionAlive) != 0)
                {
                    // Snapshot generation & privacy admission BEFORE blocking inside pa_simple_read
                    long genBefore;
                    bool mutedBefore;
                    bool enrollBefore;
                    bool doServerFlush;
                    long invGen;

                    lock (_gateLock)
                    {
                        genBefore = _audioGeneration;
                        mutedBefore = _micMuted;
                        enrollBefore = _enrollmentActive || _processor.IsRecordingEnrollment;
                        doServerFlush = _needsCaptureServerFlush;
                        if (doServerFlush)
                            _needsCaptureServerFlush = false;
                        invGen = _activePendingInvalidateGen;
                    }

                    if (invGen > lastHandledInvalidateGen)
                    {
                        ScrubQueuedHopsToSilence(invGen);
                        lastHandledInvalidateGen = invGen;
                    }

                    if (doServerFlush)
                    {
                        if (!PulseSimpleInterop.TryFlushStream(capHandle, out int flushErr))
                        {
                            LinuxDiagnosticLogger.Warn($"Capture flush failed on unmute (err={flushErr}); holding silence.");
                            lock (_gateLock)
                            {
                                _resetFailedHoldSilence = true;
                                _liveOutputGateOpen = false;
                            }
                        }
                    }

                    int rc;
                    int paErr;
                    fixed (float* pRead = readBuf)
                    {
                        rc = PulseSimpleInterop.pa_simple_read(capHandle, pRead, (nuint)(HopSamples * sizeof(float)), out paErr);
                    }
                    long readTimestamp = Stopwatch.GetTimestamp();

                    if (rc < 0)
                    {
                        captureFailed = true;
                        captureError = PulseSimpleInterop.GetErrorString(paErr);
                        Volatile.Write(ref captureEof, 1);
                        capDataSignal.Set();
                        break;
                    }

                    // Snapshot generation & privacy admission AFTER pa_simple_read returns
                    long genAfter;
                    bool mutedAfter;
                    bool enrollAfter;
                    bool holdSilenceAfter;
                    long invGenAfter;
                    lock (_gateLock)
                    {
                        genAfter = _audioGeneration;
                        mutedAfter = _micMuted;
                        enrollAfter = _enrollmentActive || _processor.IsRecordingEnrollment;
                        holdSilenceAfter = _resetFailedHoldSilence;
                        invGenAfter = _activePendingInvalidateGen;
                    }

                    if (invGenAfter > lastHandledInvalidateGen)
                    {
                        ScrubQueuedHopsToSilence(invGenAfter);
                        lastHandledInvalidateGen = invGenAfter;
                    }

                    bool spannedTransition = genAfter != genBefore || mutedBefore != mutedAfter || enrollBefore != enrollAfter;
                    bool isEnrollmentHop = enrollBefore && enrollAfter && !spannedTransition;
                    bool isLiveAdmitted = !spannedTransition && !mutedBefore && !mutedAfter && !enrollBefore && !enrollAfter && !holdSilenceAfter;

                    if (!isLiveAdmitted && !isEnrollmentHop)
                    {
                        // Strictly reject muted or boundary-straddling audio; emit a pure silence cadence hop
                        Array.Clear(readBuf, 0, HopSamples);
                    }

                    lock (capQueueLock)
                    {
                        // Unified burst budget: capQueue (32 hops) + outQueue (8 hops) = 40 hops (10,240 frames = 213.33 ms)
                        int outQueuedNow;
                        lock (outQueueLock) { outQueuedNow = outCount; }
                        int effectiveMaxCapHops = Math.Max(1, CaptureBurstHops - outQueuedNow);
                        effectiveMaxCapHops = Math.Min(effectiveMaxCapHops, capSlots.Length - 1);

                        while (capCount >= effectiveMaxCapHops)
                        {
                            // Discard exactly the oldest whole hop (256 frames)
                            capHead = (capHead + 1) % capSlots.Length;
                            capCount--;
                            capDroppedFrames += HopSamples;
                        }

                        var slot = capSlots[capTail];
                        Buffer.BlockCopy(readBuf, 0, slot.Samples, 0, HopSamples * sizeof(float));
                        slot.Generation = genAfter;
                        slot.CaptureTimestampTicks = readTimestamp;
                        slot.IsSilence = !isLiveAdmitted && !isEnrollmentHop;
                        slot.IsEnrollmentOnly = isEnrollmentHop;

                        capTail = (capTail + 1) % capSlots.Length;
                        capCount++;

                        int totalQueuedFrames = (capCount + outQueuedNow) * HopSamples;
                        if (totalQueuedFrames > capPeakFrames)
                            capPeakFrames = totalQueuedFrames;
                        Interlocked.Exchange(ref _droppedCaptureFrames, capDroppedFrames);
                        Volatile.Write(ref _peakCaptureQueueFrames, capPeakFrames);
                    }

                    capDataSignal.Set();
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                capOpenedEvt.Set();
                Volatile.Write(ref captureEof, 1);
                capDataSignal.Set();
                if (capHandle != IntPtr.Zero)
                {
                    try { PulseSimpleInterop.pa_simple_free(capHandle); } catch { }
                }
            }
        })
        {
            Name = "PipeDown-PA-Capture",
            IsBackground = true,
            Priority = ThreadPriority.Highest
        };

        // =====================================================================
        // THREAD 2: OUTPUT WRITER OWNER (sole owner of outHandle open/write/free)
        // =====================================================================
        var outThread = new Thread(() =>
        {
            IntPtr outHandle = IntPtr.Zero;
            try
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
                    ctx.OutputSinkName,
                    "PipeDown Clean Voice Out",
                    ref sampleSpec,
                    IntPtr.Zero,
                    ref outAttr,
                    out int outErr);

                if (outHandle == IntPtr.Zero)
                {
                    outputError = $"Virtual sink open failed on '{ctx.OutputSinkName}': {PulseSimpleInterop.GetErrorString(outErr)}";
                    LinuxDiagnosticLogger.Warn(outputError);
                    outOpenOk = false;
                    outOpenedEvt.Set();
                    return;
                }

                outOpenOk = true;
                outOpenedEvt.Set();

                capOpenedEvt.Wait(ct);
                if (!capOpenOk)
                    return;

                float[] writeBuf = new float[HopSamples];

                while (!ct.IsCancellationRequested)
                {
                    bool gotSlot = false;
                    long slotGen = 0;
                    bool slotSilence = true;

                    lock (outQueueLock)
                    {
                        if (outCount > 0)
                        {
                            var slot = outSlots[outHead];
                            Buffer.BlockCopy(slot.Samples, 0, writeBuf, 0, HopSamples * sizeof(float));
                            slotGen = slot.Generation;
                            slotSilence = slot.IsSilence;
                            outHead = (outHead + 1) % outSlots.Length;
                            outCount--;
                            gotSlot = true;
                        }
                    }

                    if (!gotSlot)
                    {
                        if (Volatile.Read(ref dspDone) != 0 || Volatile.Read(ref sessionAlive) == 0)
                            break;
                        outDataSignal.WaitOne(20);
                        continue;
                    }

                    outSpaceSignal.Set();

                    // Final submission-boundary privacy gate: reject stale generations or closed gates!
                    bool allowAudio;
                    bool nowMuted;
                    long curGen;
                    lock (_gateLock)
                    {
                        curGen = _audioGeneration;
                        nowMuted = _micMuted;
                        bool enrolling = _enrollmentActive || _processor.IsRecordingEnrollment;
                        allowAudio = !slotSilence && !nowMuted && !enrolling && !_resetFailedHoldSilence && _liveOutputGateOpen && slotGen == curGen;
                    }

                    if (!allowAudio)
                    {
                        Array.Clear(writeBuf, 0, HopSamples);
                    }

                    long w0 = Stopwatch.GetTimestamp();
                    int wrc;
                    int wErr;
                    fixed (float* pOut = writeBuf)
                    {
                        wrc = PulseSimpleInterop.pa_simple_write(outHandle, pOut, (nuint)(HopSamples * sizeof(float)), out wErr);
                    }
                    double writeMs = (Stopwatch.GetTimestamp() - w0) * 1000.0 / Stopwatch.Frequency;
                    Volatile.Write(ref _lastWriteDurationMs, writeMs);
                    if (writeMs > Volatile.Read(ref _maxWriteDurationMs))
                        Volatile.Write(ref _maxWriteDurationMs, writeMs);

                    if (wrc < 0)
                    {
                        outputError = $"Virtual sink write error: {PulseSimpleInterop.GetErrorString(wErr)}";
                        LinuxDiagnosticLogger.Warn(outputError);
                        Volatile.Write(ref sessionAlive, 0);
                        capDataSignal.Set();
                        break;
                    }

                    // Confirmed write succeeded on current generation
                    Interlocked.Exchange(ref _lastConfirmedWriteTick, Stopwatch.GetTimestamp());
                    lock (_gateLock)
                    {
                        _confirmedWriteGeneration = curGen;
                        if (_micMuted && !allowAudio)
                            _confirmedMuted = true;
                    }

                    _activeError = null;
                    _state = Interlocked.Read(ref _droppedCaptureFrames) > 0
                        ? AudioEngineState.Degraded
                        : AudioEngineState.Streaming;

                    // Feed monitor ring ONLY when live audio was legitimately allowed (never while enrolling or muted!)
                    if (_monitorEnabled && allowAudio && _clipSamples == null)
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
                                monRing[monWrite] = writeBuf[i];
                                monWrite++;
                                if (monWrite == MonitorRingCapacity) monWrite = 0;
                            }
                            monCount += HopSamples;
                        }
                        monDataSignal.Set();
                    }
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                outOpenedEvt.Set();
                Volatile.Write(ref sessionAlive, 0);
                outSpaceSignal.Set();
                capDataSignal.Set();
                if (outHandle != IntPtr.Zero)
                {
                    try { PulseSimpleInterop.pa_simple_free(outHandle); } catch { }
                }
            }
        })
        {
            Name = "PipeDown-PA-Output",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal
        };

        // =====================================================================
        // THREAD 3: HEADPHONE MONITOR & A/B CLIP OWNER (sole owner of monHandle)
        // =====================================================================
        var monThread = new Thread(() =>
        {
            IntPtr monHandle = IntPtr.Zero;
            try
            {
                float[] monBuf = new float[HopSamples];
                while (!ct.IsCancellationRequested && Volatile.Read(ref sessionAlive) != 0)
                {
                    bool enrollingNow;
                    bool mutedNow;
                    lock (_gateLock)
                    {
                        enrollingNow = _enrollmentActive || _processor.IsRecordingEnrollment;
                        mutedNow = _micMuted;
                    }

                    bool wantMon = !enrollingNow && ((_monitorEnabled && !mutedNow) || _clipSamples != null);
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
            }
            finally
            {
                if (monHandle != IntPtr.Zero)
                {
                    try { PulseSimpleInterop.pa_simple_free(monHandle); } catch { }
                }
            }
        })
        {
            Name = "PipeDown-PA-Monitor",
            IsBackground = true
        };

        capThread.Start();
        outThread.Start();

        try
        {
            capOpenedEvt.Wait(ct);
            outOpenedEvt.Wait(ct);
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref sessionAlive, 0);
        }

        if (!capOpenOk || !outOpenOk)
        {
            Volatile.Write(ref sessionAlive, 0);
            Volatile.Write(ref dspDone, 1);
            capDataSignal.Set();
            outDataSignal.Set();
            try { capThread.Join(1500); } catch { }
            try { outThread.Join(1500); } catch { }

            if (outputError != null)
            {
                error = outputError;
                return false;
            }
            disconnected = true;
            error = captureError ?? "Microphone unavailable";
            return false;
        }

        _isMicDisconnectedWaiting = false;
        monThread.Start();

        // =====================================================================
        // PROCESSOR OWNER LOOP (runs on SupervisorThread, never blocks on write!)
        // =====================================================================
        float[] dspIn = new float[HopSamples];
        float[] dspOut = new float[HopSamples];
        float smoothedCpuPct = 0f;
        float baseLatencyMs = _gamingBufferMode ? 45f : 22f;
        bool wasEnrollingPreviously = false;

        try
        {
            while (!ct.IsCancellationRequested && Volatile.Read(ref sessionAlive) != 0)
            {
                bool gotHop = false;
                long hopGen = 0;
                long hopCapTick = 0;
                bool hopSilence = true;
                bool hopEnrollmentOnly = false;

                lock (capQueueLock)
                {
                    if (capCount > 0)
                    {
                        var slot = capSlots[capHead];
                        Buffer.BlockCopy(slot.Samples, 0, dspIn, 0, HopSamples * sizeof(float));
                        hopGen = slot.Generation;
                        hopCapTick = slot.CaptureTimestampTicks;
                        hopSilence = slot.IsSilence;
                        hopEnrollmentOnly = slot.IsEnrollmentOnly;
                        capHead = (capHead + 1) % capSlots.Length;
                        capCount--;
                        gotHop = true;
                    }
                }

                if (!gotHop)
                {
                    if (Volatile.Read(ref captureEof) != 0)
                        break;
                    capDataSignal.WaitOne(20);
                    continue;
                }

                double queueAgeMs = hopCapTick > 0
                    ? Math.Max(0.0, (Stopwatch.GetTimestamp() - hopCapTick) * 1000.0 / Stopwatch.Frequency)
                    : 0.0;
                Volatile.Write(ref _oldestQueuedAgeMs, queueAgeMs);

                // Check whether enrollment just ended (including direct Processor.StartVoiceEnrollmentRecording calls!)
                bool enrollingNow;
                bool doReset;
                long curGen;
                bool mutedNow;
                bool holdSilence;

                lock (_gateLock)
                {
                    enrollingNow = _enrollmentActive || _processor.IsRecordingEnrollment;
                    if (wasEnrollingPreviously && !enrollingNow)
                    {
                        _needsProcessorReset = true;
                        _liveOutputGateOpen = false;
                    }
                    wasEnrollingPreviously = enrollingNow;

                    doReset = _needsProcessorReset && !enrollingNow;
                    if (doReset)
                        _needsProcessorReset = false;

                    curGen = _audioGeneration;
                    mutedNow = _micMuted;
                    holdSilence = _resetFailedHoldSilence;
                }

                if (doReset)
                {
                    bool resetOk = ResetProcessorHistoryOnOwner();
                    lock (_gateLock)
                    {
                        if (!resetOk)
                        {
                            _resetFailedHoldSilence = true;
                            _liveOutputGateOpen = false;
                        }
                        else if (_audioGeneration == curGen && !_micMuted && !_enrollmentActive && !_processor.IsRecordingEnrollment && !_resetFailedHoldSilence)
                        {
                            // Open the live gate ONLY if this generation is still current and reset succeeded!
                            _liveOutputGateOpen = true;
                        }
                        holdSilence = _resetFailedHoldSilence;
                        curGen = _audioGeneration;
                        mutedNow = _micMuted;
                        enrollingNow = _enrollmentActive || _processor.IsRecordingEnrollment;
                    }
                }

                bool emitLiveAudio = false;
                if (enrollingNow || hopEnrollmentOnly)
                {
                    // Private enrollment path: feed consented audio into enrollment recorder ONLY,
                    // while STRICTLY outputting pure 0.0f silence to the virtual microphone!
                    if (hopEnrollmentOnly && enrollingNow)
                    {
                        _processor.Process(dspIn, dspOut, smoothedCpuPct, baseLatencyMs);
                    }
                    Array.Clear(dspOut, 0, HopSamples);
                    emitLiveAudio = false;
                }
                else if (hopSilence || mutedNow || holdSilence || hopGen != curGen)
                {
                    // Muted or stale hop: NEVER feed into _processor; emit exact 0.0f silence at normal cadence
                    Array.Clear(dspOut, 0, HopSamples);
                    emitLiveAudio = false;
                }
                else
                {
                    long t0 = Stopwatch.GetTimestamp();
                    _processor.Process(dspIn, dspOut, smoothedCpuPct, baseLatencyMs);
                    double hopMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                    Volatile.Write(ref _lastHopInferenceMs, hopMs);
                    float instCpu = (float)Math.Clamp((hopMs / 5.333) * (100.0 / Math.Max(1, Environment.ProcessorCount)), 0.0, 100.0);
                    smoothedCpuPct = 0.92f * smoothedCpuPct + 0.08f * instCpu;

                    // Re-verify generation AFTER DSP processing so a mute/enrollment transition mid-hop is rejected!
                    lock (_gateLock)
                    {
                        if (_audioGeneration == hopGen && !_micMuted && !_enrollmentActive && !_processor.IsRecordingEnrollment && _liveOutputGateOpen && !_resetFailedHoldSilence)
                        {
                            emitLiveAudio = true;
                        }
                        else
                        {
                            Array.Clear(dspOut, 0, HopSamples);
                            emitLiveAudio = false;
                        }
                    }
                }

                // Enqueue to bounded writer ring (wait briefly if writer is currently stalled, bounded by OutputRingHops)
                while (!ct.IsCancellationRequested && Volatile.Read(ref sessionAlive) != 0)
                {
                    bool enqueued = false;
                    lock (outQueueLock)
                    {
                        if (outCount < OutputRingHops)
                        {
                            var slot = outSlots[outTail];
                            Buffer.BlockCopy(dspOut, 0, slot.Samples, 0, HopSamples * sizeof(float));
                            slot.Generation = hopGen;
                            slot.CaptureTimestampTicks = hopCapTick;
                            slot.IsSilence = !emitLiveAudio;
                            outTail = (outTail + 1) % outSlots.Length;
                            outCount++;
                            enqueued = true;
                        }
                    }
                    if (enqueued)
                    {
                        outDataSignal.Set();
                        break;
                    }
                    outSpaceSignal.WaitOne(15);
                }
            }
        }
        finally
        {
            Volatile.Write(ref dspDone, 1);
            outDataSignal.Set();
            outSpaceSignal.Set();
            capDataSignal.Set();
            monDataSignal.Set();

            // Wait for threads to unwind cleanly and free their own native PulseAudio handles
            try { capThread.Join(1800); } catch { }
            try { outThread.Join(1800); } catch { }
            Volatile.Write(ref sessionAlive, 0);
            monDataSignal.Set();
            try { monThread.Join(1500); } catch { }

            LinuxDiagnosticLogger.Info(
                $"Audio session ended: peakQueue={Volatile.Read(ref _peakCaptureQueueFrames)} frames, " +
                $"dropped={Interlocked.Read(ref _droppedCaptureFrames)} frames, " +
                $"maxWriteMs={Volatile.Read(ref _maxWriteDurationMs):F1}, " +
                $"lastInfMs={Volatile.Read(ref _lastHopInferenceMs):F2}.");
        }

        if (outputError != null)
        {
            error = outputError;
            return false;
        }
        if (captureFailed)
        {
            disconnected = true;
            error = captureError ?? "Microphone disconnected";
            return false;
        }
        return true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _shutdown = true;

        // Stop topology watcher cleanly before tearing down audio
        Thread? watcherToJoin = null;
        lock (_watcherLock)
        {
            try { _watcherCts?.Cancel(); } catch { }
            try
            {
                if (_subscribeProcess != null && !_subscribeProcess.HasExited)
                    _subscribeProcess.Kill(entireProcessTree: true);
            }
            catch { }
            watcherToJoin = _watcherThread;
        }
        try { watcherToJoin?.Join(2500); } catch { }
        try { _watcherCts?.Dispose(); } catch { }

        Stop();

        // Only dispose _processor if no timed-out audio session is still unwinding against it
        bool safeToDisposeProcessor;
        lock (_sessionLock)
        {
            safeToDisposeProcessor = _activeSession == null || _activeSession.Completed.IsSet;
        }

        if (safeToDisposeProcessor)
        {
            try { _processor.Dispose(); } catch { }
        }
        else
        {
            LinuxDiagnosticLogger.Warn("Deferring processor disposal because a timed-out audio session has not exited.");
        }

        try { _hotplugWakeEvent.Dispose(); } catch { }
    }
}
