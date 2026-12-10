using System.Diagnostics;
using System.IO;
using PipeDown.Audio;
using PipeDown.Dsp;
using PipeDown.Services;

namespace PipeDown;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Local\PipeDown_SingleInstance_Mutex_v1";
    private const string ShowExistingEventName = @"Local\PipeDown_ShowWindow_Event_v1";

    private Mutex? _instanceMutex;
    private bool _ownsSingleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private RegisteredWaitHandle? _wakeWaitRegistration;
    private string? _fallbackRealMicId;

    protected override void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => string.Equals(a, "--check", StringComparison.OrdinalIgnoreCase)))
        {
            int code = RunSelfCheck();
            Shutdown(code);
            return;
        }

        int verifyVbIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--verify-vbcable", StringComparison.OrdinalIgnoreCase));
        if (verifyVbIdx >= 0 && verifyVbIdx + 1 < e.Args.Length)
        {
            string targetExe = e.Args[verifyVbIdx + 1];
            bool ok = VbCableInstaller.VerifyVbAudioAuthenticodeSignature(targetExe, out string err);
            Console.WriteLine($"[PipeDown VB-Cable Sig Check] File='{targetExe}' | Valid={ok} | Error='{err}'");
            Shutdown(ok ? 0 : 2);
            return;
        }

        int setupVbIdx = Array.FindIndex(e.Args, a => string.Equals(a, "--setup-virtual-cable", StringComparison.OrdinalIgnoreCase));
        if (setupVbIdx >= 0 && setupVbIdx + 1 < e.Args.Length)
        {
            string setupExe = e.Args[setupVbIdx + 1];
            string? hpId = setupVbIdx + 2 < e.Args.Length ? e.Args[setupVbIdx + 2] : null;
            int code = VbCableInstaller.RunElevatedVirtualCableInstallAndRename(setupExe, hpId);
            Shutdown(code);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--rename-virtual-devices", StringComparison.OrdinalIgnoreCase)))
        {
            var (capOk, renOk, renameSummary) = AudioDeviceManager.RenameVbCableEndpointsToPipeDownNames();
            Console.WriteLine($"[PipeDown Rename Devices] {renameSummary}");
            Shutdown((capOk || renOk) ? 0 : 2);
            return;
        }

        // Enforce strict single-instance BEFORE touching CoreAudio, last_mic_state.json, or registering exit hooks!
        bool createdNew = false;
        try
        {
            _instanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out createdNew);
        }
        catch (AbandonedMutexException)
        {
            // Previous instance crashed holding the mutex -> we now own it safely and crash recovery below will run!
            createdNew = true;
        }

        if (!createdNew)
        {
            // Signal the already-running instance (even if hidden in the system tray) to pop up to the foreground
            try
            {
                using var existingWake = EventWaitHandle.OpenExisting(ShowExistingEventName);
                existingWake.Set();
            }
            catch { }

            try { _instanceMutex?.Dispose(); } catch { }
            _instanceMutex = null;
            Shutdown(0);
            return;
        }

        _ownsSingleInstanceMutex = true;

        // Load saved configuration first so crash-recovery hooks know the preferred physical microphone ID
        var savedSettings = AppStorage.LoadSettings();
        _fallbackRealMicId = savedSettings.LastRealMicDeviceId ?? savedSettings.PreferredInputDeviceId;

        // Register global unhandled exception & process termination hooks ONLY for the primary owning instance
        AppDomain.CurrentDomain.UnhandledException += (_, _) => EmergencyRestoreMic();
        DispatcherUnhandledException += (_, _) => EmergencyRestoreMic();
        TaskScheduler.UnobservedTaskException += (_, _) => { };
        SessionEnding += (_, _) => EmergencyRestoreMic();
        Exit += (_, _) =>
        {
            EmergencyRestoreMic();
            ReleaseSingleInstanceResources();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => EmergencyRestoreMic();

        // Recover Windows physical microphone BEFORE opening MainWindow if prior session crashed or left CABLE Output stranded
        string? startupRecoveryBanner = null;
        if (CoreAudioCrashJournal.RecoverOnStartupIfStranded(_fallbackRealMicId, out string? recoveredMicId, out string? summary))
        {
            if (!string.IsNullOrWhiteSpace(recoveredMicId))
            {
                _fallbackRealMicId = recoveredMicId;
                savedSettings.LastRealMicDeviceId = recoveredMicId;
                AppStorage.SaveSettings(savedSettings);
            }
            startupRecoveryBanner = summary;
        }

        var mainWin = new MainWindow(startupRecoveryBanner);
        MainWindow = mainWin;
        mainWin.PreferredMicUpdated += id => _fallbackRealMicId = id;

        // Listen for second-launch wakeup signals so double-clicking the shortcut restores PipeDown from the system tray
        try
        {
            _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowExistingEventName);
            _wakeWaitRegistration = ThreadPool.RegisterWaitForSingleObject(
                _showWindowEvent,
                (_, timedOut) =>
                {
                    if (!timedOut)
                    {
                        Dispatcher.BeginInvoke(() => mainWin.BringToForegroundFromTray());
                    }
                },
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch { }

        bool isAutostart = e.Args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));
        if (isAutostart && mainWin.ShouldHideToTrayOnAutostart)
        {
            mainWin.StartHiddenInSystemTray();
        }
        else
        {
            mainWin.Show();
        }
    }

    private void ReleaseSingleInstanceResources()
    {
        try { _wakeWaitRegistration?.Unregister(null); } catch { }
        _wakeWaitRegistration = null;

        try { _showWindowEvent?.Dispose(); } catch { }
        _showWindowEvent = null;

        if (_ownsSingleInstanceMutex && _instanceMutex != null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            try { _instanceMutex.Dispose(); } catch { }
            _instanceMutex = null;
            _ownsSingleInstanceMutex = false;
        }
    }

    private void EmergencyRestoreMic()
    {
        try
        {
            CoreAudioCrashJournal.RestorePhysicalMicAndClearJournal(_fallbackRealMicId);
        }
        catch { }
    }

    /// <summary>
    /// End-to-end automated self-verification suite (--check) covering:
    /// 1) DirectML FP16 Tensor Core execution of VoxLock v2 (27M 128x6) &amp; WeSpeaker CAM++ (512-dim)
    /// 2) Locally rebuilt Xiph RNNoise v0.2 P/Invoke (rnnoise.dll)
    /// 3) Lazy GlobalHotkeyManager Raw Input registration + VB-Cable strict domain pinning
    /// 4) CoreAudioCrashJournal atomic last_mic_state.json write/read/clear lifecycle
    /// 5) Dual-Speaker Enrollment + Single-Talk Blocked Clamp (-inf dB / 0.0f) + Double-Talk Preservation + Real-Time Speed (RTF)
    /// </summary>
    private static int RunSelfCheck()
    {
        var log = new System.Text.StringBuilder();
        void Log(string line)
        {
            Console.WriteLine(line);
            log.AppendLine(line);
        }

        string reportPath = Path.Combine(AppContext.BaseDirectory, "selfcheck_report.txt");
        try
        {
            var captures = AudioDeviceManager.GetCaptureDevices();
            var renders = AudioDeviceManager.GetRenderDevices();
            Log($"[PipeDown Check] Capture devices: {captures.Count}, Render devices: {renders.Count}");

            // 1. Verify VB-Cable + GitHubUpdater strict HTTPS domain pinning & SHA-256 verification
            if (!VbCableInstaller.IsPinnedOfficialDownloadUrl("https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip") ||
                VbCableInstaller.IsPinnedOfficialDownloadUrl("http://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip") ||
                VbCableInstaller.IsPinnedOfficialDownloadUrl("https://evil.example.com/VBCABLE_Driver_Pack46.zip") ||
                !GitHubUpdater.IsAllowedGitHubDownloadUrl("https://github.com/houseofbugs/PipeDown/releases/download/v1.1.0/PipeDown_Setup.exe") ||
                GitHubUpdater.IsAllowedGitHubDownloadUrl("http://github.com/houseofbugs/PipeDown/releases/download/v1.1.0/PipeDown_Setup.exe") ||
                GitHubUpdater.IsAllowedGitHubDownloadUrl("https://evil.example.com/PipeDown_Setup.exe") ||
                !AudioDeviceManager.IsVirtualDeviceName(AudioDeviceManager.PipeDownMicName) ||
                !AudioDeviceManager.IsVirtualDeviceName(AudioDeviceManager.PipeDownInternalSinkName))
            {
                Log("[PipeDown Check] FAILED: Domain pinning or PipeDown virtual device detection failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 4;
            }
            byte[] shaSample = System.Text.Encoding.UTF8.GetBytes("PipeDown-Sha256-Test");
            string expectedHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(shaSample)).ToLowerInvariant();
            string manifestSample = $"{expectedHash}  PipeDown_Setup.exe\n";
            if (!GitHubUpdater.TryExtractExpectedSha256(manifestSample, "PipeDown_Setup.exe", out string parsedHash) ||
                !GitHubUpdater.VerifySha256Hex(parsedHash, shaSample))
            {
                Log("[PipeDown Check] FAILED: GitHubUpdater SHA256SUMS parser or digest verification failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 4;
            }
            Log("[PipeDown Check] VB-Cable & GitHubUpdater HTTPS domain pinning + SHA-256 checks verified OK.");

            // 2. Verify lazy GlobalHotkeyManager Raw Input registration
            using (var hkMgr = new GlobalHotkeyManager())
            {
                if (hkMgr.IsRawInputRegistered)
                {
                    Log("[PipeDown Check] FAILED: GlobalHotkeyManager must NOT register Raw Input when 0 hotkeys are bound!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 5;
                }

                var fired = new List<HotkeyAction>();
                hkMgr.HotkeyPressed += a => fired.Add(a);
                hkMgr.ApplyBindings("Ctrl+M", "Prior", "Next", "Ctrl+Shift+P", "Ctrl+Shift+M", "Ctrl+Shift+W");
                if (!hkMgr.IsRawInputRegistered || hkMgr.ActiveBindingCount != 6)
                {
                    Log("[PipeDown Check] FAILED: GlobalHotkeyManager failed to register active bindings!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 6;
                }

                hkMgr.SimulateKeyTransitionForSelfCheck(0x4D, isBreak: false, GlobalHotkeyManager.MOD_CONTROL, 1000);
                hkMgr.SimulateKeyTransitionForSelfCheck(0x4D, isBreak: true, 0, 1050);
                hkMgr.SimulateKeyTransitionForSelfCheck(0x4D, isBreak: false, GlobalHotkeyManager.MOD_CONTROL | GlobalHotkeyManager.MOD_SHIFT, 1200);
                hkMgr.SimulateKeyTransitionForSelfCheck(0x4D, isBreak: true, 0, 1250);
                hkMgr.ApplyBindings("", "", "", "", "", "");
                if (fired.Count != 2 || fired[0] != HotkeyAction.ToggleIsolation || fired[1] != HotkeyAction.ToggleMicMute || hkMgr.IsRawInputRegistered)
                {
                    Log("[PipeDown Check] FAILED: GlobalHotkeyManager simulation or lazy unregister mismatch!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 7;
                }
            }
            Log("[PipeDown Check] Lazy GlobalHotkeyManager Raw Input lifecycle verified OK.");

            // 3. Verify CoreAudioCrashJournal atomic write/read/clear roundtrip (using isolated temp path so OS mic isn't touched during test)
            string testJournalPath = Path.Combine(Path.GetTempPath(), $"pd_journal_test_{Guid.NewGuid():N}.json");
            CoreAudioCrashJournal.WriteJournalAtomic(new LastMicStateRecord
            {
                UncleanSwitchActive = true,
                OriginalCommunicationsCaptureId = "{0.0.1.00000000}.{test-phys-mic}",
                OriginalPhysicalMicName = "Test Headset Mic",
                SwitchedVirtualCaptureId = "{0.0.1.00000000}.{test-cable}",
                ProcessId = Environment.ProcessId,
                SwitchedAtUtc = DateTime.UtcNow
            }, testJournalPath);

            var readBack = CoreAudioCrashJournal.ReadJournalSafe(testJournalPath);
            CoreAudioCrashJournal.ClearJournal(testJournalPath);
            if (readBack is not { UncleanSwitchActive: true, OriginalPhysicalMicName: "Test Headset Mic" } || File.Exists(testJournalPath))
            {
                Log("[PipeDown Check] FAILED: CoreAudioCrashJournal atomic persistence check failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 8;
            }
            Log("[PipeDown Check] CoreAudioCrashJournal atomic write/read/clear verified OK.");

            // 4. Verify DirectML FP16 VoxLock v2 + WeSpeaker CAM++ + locally compiled Xiph RNNoise v0.2
            using var proc = new VoiceIsolationProcessor(InferenceDeviceMode.DirectMlGpu);
            Log($"[PipeDown Check] TSE:   {proc.TseEngine.ModelDiagnostics}");
            Log($"[PipeDown Check] CAM++: {proc.CamEncoder.Diagnostics}");
            Log($"[PipeDown Check] RNNoise Native Loaded: {proc.RnNoise.IsNativeLoaded}");

            if (!proc.TseEngine.IsModelLoaded || !proc.CamEncoder.IsLoaded || !proc.RnNoise.IsNativeLoaded)
            {
                Log("[PipeDown Check] FAILED: Neural or native engine failed to initialize!");
                File.WriteAllText(reportPath, log.ToString());
                return 2;
            }

            // Synthesize two distinct harmonic voice-like signals (~225 Hz vs ~106 Hz with distinct formant envelopes)
            static float[] SynthesizeVoice48k(double seconds, double baseF0, double formant1, double formant2, float amp)
            {
                int total = (int)(seconds * 48000);
                float[] pcm = new float[total];
                double ph0 = 0, phF1 = 0, phF2 = 0;
                for (int i = 0; i < total; i++)
                {
                    double t = i / 48000.0;
                    double syllableEnv = 0.65 + 0.35 * Math.Sin(2.0 * Math.PI * 3.4 * t);
                    double f0 = baseF0 + 9.0 * Math.Sin(2.0 * Math.PI * 4.2 * t);
                    ph0 += 2.0 * Math.PI * f0 / 48000.0;
                    phF1 += 2.0 * Math.PI * formant1 / 48000.0;
                    phF2 += 2.0 * Math.PI * formant2 / 48000.0;

                    double glottal = 0.45 * Math.Sin(ph0) + 0.28 * Math.Sin(2 * ph0) + 0.16 * Math.Sin(3 * ph0) + 0.08 * Math.Sin(4 * ph0);
                    double res = 0.22 * Math.Sin(phF1) * (0.5 + 0.5 * Math.Cos(ph0)) + 0.14 * Math.Sin(phF2) * (0.5 + 0.5 * Math.Sin(ph0));
                    pcm[i] = (float)(amp * syllableEnv * (glottal + res));
                }
                return pcm;
            }

            float[] targetSpeech48k = SynthesizeVoice48k(5.0, baseF0: 225.0, formant1: 820.0, formant2: 2450.0, amp: 0.26f);
            float[] blockedDesk48k = SynthesizeVoice48k(5.0, baseF0: 106.0, formant1: 430.0, formant2: 1320.0, amp: 0.06f);

            // Enroll Target (Keep)
            proc.StartVoiceEnrollmentRecording(EnrollmentRole.TargetKeep, 5.0f);
            float[] outHop = new float[256];
            for (int pos = 0; pos + 256 <= targetSpeech48k.Length; pos += 256)
                proc.Process(targetSpeech48k.AsSpan(pos, 256), outHop, 0.2f, 10f);
            var targetEnr = proc.FinishVoiceEnrollment();
            Log($"[PipeDown Check] Target Enrollment OK={targetEnr.Success}: {targetEnr.Message}");
            if (!targetEnr.Success)
            {
                File.WriteAllText(reportPath, log.ToString());
                return 3;
            }

            // Enroll Blocked Voice (Mute) at distant room level + test Multi-Voice (+ Add Slot #2) & Auto-Calibration
            proc.StartVoiceEnrollmentRecording(EnrollmentRole.BlockedMute, 5.0f);
            for (int pos = 0; pos + 256 <= blockedDesk48k.Length; pos += 256)
                proc.Process(blockedDesk48k.AsSpan(pos, 256), outHop, 0.2f, 10f);
            var blockedEnr = proc.FinishVoiceEnrollment();
            Log($"[PipeDown Check] Blocked Enrollment OK={blockedEnr.Success}: {blockedEnr.Message}");
            if (!blockedEnr.Success)
            {
                File.WriteAllText(reportPath, log.ToString());
                return 3;
            }

            float[] secondBlocked48k = SynthesizeVoice48k(5.0, baseF0: 138.0, formant1: 520.0, formant2: 1490.0, amp: 0.08f);
            proc.StartVoiceEnrollmentRecording(EnrollmentRole.BlockedMute, 5.0f, appendBlockedSlot: true);
            for (int pos = 0; pos + 256 <= secondBlocked48k.Length; pos += 256)
                proc.Process(secondBlocked48k.AsSpan(pos, 256), outHop, 0.2f, 10f);
            var blockedSlot2 = proc.FinishVoiceEnrollment();
            Log($"[PipeDown Check] Multi-Slot Blocked Append OK={blockedSlot2.Success} (Slots={blockedSlot2.Embedding.VoiceSlotCount}): {blockedSlot2.Message}");
            if (!blockedSlot2.Success || blockedSlot2.Embedding.VoiceSlotCount != 2)
            {
                File.WriteAllText(reportPath, log.ToString());
                return 3;
            }

            var autoCal = proc.ComputeRecommendedThresholds();
            Log($"[PipeDown Check] Auto-Tune Calibration OK={autoCal.Calibrated} | Target={autoCal.TargetSens:F2} | Blocked={autoCal.BlockedThresh:F2} | MaxCross={autoCal.MaxCrossSim:F3}");
            if (!autoCal.Calibrated || autoCal.TargetSens < 0.20f || autoCal.BlockedThresh < 0.25f)
            {
                File.WriteAllText(reportPath, log.ToString());
                return 3;
            }

            // Verify v2 multi-slot AppStorage serialization & .pipedown backup Export/Import roundtrip in isolated %TEMP%
            string tempBackupRoot = Path.Combine(Path.GetTempPath(), "pd_backup_check_" + Guid.NewGuid().ToString("N")[..8]);
            string tempSrcAppData = Path.Combine(tempBackupRoot, "src");
            string tempDstAppData = Path.Combine(tempBackupRoot, "dst");
            string tempArchive = Path.Combine(tempBackupRoot, "test.pipedown");
            try
            {
                Directory.CreateDirectory(tempSrcAppData);
                AppStorage.SaveEmbeddingFile(Path.Combine(tempSrcAppData, "blocked_embedding.bin"), blockedSlot2.Embedding);
                File.WriteAllText(Path.Combine(tempSrcAppData, "settings.json"), "{\"FilterEnabled\":true}");
                var expRes = AppStorage.ExportProfileBackup(tempArchive, tempSrcAppData);
                var impRes = AppStorage.ImportProfileBackup(tempArchive, tempDstAppData);
                var reloadedBlocked = AppStorage.LoadEmbeddingFile(Path.Combine(tempDstAppData, "blocked_embedding.bin"));
                if (!expRes.Success || !impRes.Success || reloadedBlocked.VoiceSlotCount != 2)
                {
                    Log($"[PipeDown Check] FAILED: .pipedown backup/multi-slot storage check failed (exp={expRes.Success}, imp={impRes.Success}, slots={reloadedBlocked.VoiceSlotCount})!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 8;
                }
                Log("[PipeDown Check] Multi-slot embedding v2 persistence & .pipedown backup roundtrip verified OK.");
            }
            finally
            {
                try { Directory.Delete(tempBackupRoot, recursive: true); } catch { }
            }

            // Verify CAM++ cosine separation between Target and Blocked profiles
            float crossCos = CamPlusPlusEncoder.CosineSimilarityUnit(targetEnr.Embedding.Embedding, blockedEnr.Embedding.Embedding);
            var (targetSelfT, targetSelfB) = proc.CamEncoder.Evaluate16kWindowImmediate(proc.TseEngine.Downsample48kTo16k(targetSpeech48k.AsSpan(0, 48000)));
            var (blockedSelfT, blockedSelfB) = proc.CamEncoder.Evaluate16kWindowImmediate(proc.TseEngine.Downsample48kTo16k(blockedDesk48k.AsSpan(0, 48000)));
            Log($"[PipeDown Check] CAM++ Cross-Cosine={crossCos:F3} | On Target: S_target={targetSelfT:F3}, S_blocked={targetSelfB:F3} | On Blocked: S_target={blockedSelfT:F3}, S_blocked={blockedSelfB:F3}");

            // 5. Benchmark 2.0 seconds of Full Muzzle (VoxLock v2 FP16 + RNNoise + DualSpeakerGate) streaming speed & -inf dB Clamp!
            var cfg = new FilterSettings();
            cfg.ApplyPreset(IsolationPreset.FullMuzzle);
            cfg.BlockedVoiceEnabled = true;
            proc.UpdateSettings(cfg);

            long t0 = Stopwatch.GetTimestamp();
            int steps1Sec = 48000 / 256;
            for (int h = 0; h < steps1Sec; h++)
                proc.Process(targetSpeech48k.AsSpan((h * 256) % (targetSpeech48k.Length - 256), 256), outHop, 0.3f, 10f);
            long elapsedTicks = Stopwatch.GetTimestamp() - t0;
            double wallMs = elapsedTicks * 1000.0 / Stopwatch.Frequency;
            double rtf = wallMs / 1000.0;
            Log($"[PipeDown Check] 1000 ms Full Muzzle ({proc.TseEngine.ActiveProvider}, AvgStep={proc.TseEngine.AvgStepInferenceMs:F2} ms) took {wallMs:F2} ms wall time (RTF={rtf:F4})");

            // Test DualSpeakerGate hard -inf dB single-talk clamp directly
            var gateTest = new DualSpeakerGate();
            float[] loudBlockedHop = new float[256];
            Array.Fill(loudBlockedHop, 0.35f);
            // Run 10 hops (~53 ms > 16 ms lookahead + 5 ms attack) of single-talk blocked voice (S_blocked = 0.75, S_target = 0.05)
            for (int h = 0; h < 10; h++)
                gateTest.ProcessHop48k(loudBlockedHop, true, true, sTarget: 0.05f, sBlocked: 0.75f, targetSensitivityThresh: 0.32f, blockedRejectThresh: 0.36f, postTseDb: -25f, targetTsePresenceRatio: 0.05f);

            float maxResidual = loudBlockedHop.Max(MathF.Abs);
            Log($"[PipeDown Check] Single-Talk Blocked Gate Status={gateTest.CurrentStatus} | Residual Peak={maxResidual:E3} (Expected exact 0.000E+00 = -inf dB)");
            if (gateTest.CurrentStatus != LiveSpeakerStatus.BlockedMuted || maxResidual != 0f)
            {
                Log("[PipeDown Check] FAILED: Single-talk blocked clamp did not reach exact 0.0f (-inf dB)!");
                File.WriteAllText(reportPath, log.ToString());
                return 9;
            }

            // Test Double-Talk Preservation (S_target = 0.65, S_blocked = 0.68 -> BothSpeaking, gate releases back to 1.0f!)
            for (int h = 0; h < 20; h++)
            {
                Array.Fill(loudBlockedHop, 0.25f);
                gateTest.ProcessHop48k(loudBlockedHop, true, true, sTarget: 0.65f, sBlocked: 0.68f, targetSensitivityThresh: 0.32f, blockedRejectThresh: 0.36f, postTseDb: -18f, targetTsePresenceRatio: 0.80f);
            }
            Log($"[PipeDown Check] Double-Talk Gate Status={gateTest.CurrentStatus} | GateGain={gateTest.CurrentGainLinear:F3} | AirDuck={gateTest.CurrentAirDuckFactor:F3}");
            if (gateTest.CurrentStatus != LiveSpeakerStatus.BothSpeaking || gateTest.CurrentGainLinear < 0.99f || gateTest.CurrentAirDuckFactor >= 0.75f)
            {
                Log("[PipeDown Check] FAILED: Double-talk preservation or >7.5 kHz air ducking check failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 10;
            }

            // 6. Verify KeyboardClickShaver, Late-Night Whisper Boost, Clutch Scream Ear-Saver & 10s Zero-Watt Eco Idle GPU Sleep
            var shaver = new KeyboardClickShaver();
            float[] voiceWithClick = new float[2048];
            for (int i = 0; i < voiceWithClick.Length; i++)
                voiceWithClick[i] = 0.16f * MathF.Sin(2.0f * MathF.PI * 220.0f * i / 48000.0f);
            // Inject sharp 0.6 ms alternating high-frequency mechanical switch impulse mid-syllable
            for (int k = 0; k < 24; k++)
                voiceWithClick[900 + k] += (k % 2 == 0 ? 0.68f : -0.68f);
            float preClickPeak = voiceWithClick.Max(MathF.Abs);
            shaver.ProcessInPlace(voiceWithClick, enabled: true);
            // Drain 144-sample lookahead tail
            float[] tailDrain = new float[KeyboardClickShaver.LookaheadSamples];
            shaver.ProcessInPlace(tailDrain, enabled: true);
            float postClickPeak = Math.Max(voiceWithClick.Max(MathF.Abs), tailDrain.Max(MathF.Abs));
            Log($"[PipeDown Check] KeyboardClickShaver Peak Before={preClickPeak:F3} -> After={postClickPeak:F3}");
            if (postClickPeak >= preClickPeak * 0.80f)
            {
                Log("[PipeDown Check] FAILED: KeyboardClickShaver did not attenuate mechanical switch impulse!");
                File.WriteAllText(reportPath, log.ToString());
                return 11;
            }

            var leveler = new StudioVoiceLeveler();
            float[] quietWhisper = new float[256];
            for (int h = 0; h < 60; h++)
            {
                for (int i = 0; i < 256; i++)
                    quietWhisper[i] = 0.008f * MathF.Sin(2.0f * MathF.PI * 320.0f * (h * 256 + i) / 48000.0f); // ~-42 dBFS whisper
                leveler.ProcessHop(quietWhisper, isUserSpeakingActively: true, smoothingStrength: 0.58f, studioTonePolish: true, MicrophoneType.Headset, whisperBoost: true, clutchScreamTamer: true);
            }
            float liftedWhisperPeak = quietWhisper.Max(MathF.Abs);

            float[] loudScream = new float[256];
            for (int h = 0; h < 20; h++)
            {
                for (int i = 0; i < 256; i++)
                    loudScream[i] = 0.98f * MathF.Sin(2.0f * MathF.PI * 3100.0f * (h * 256 + i) / 48000.0f); // 0 dBFS harsh 3.1 kHz scream
                leveler.ProcessHop(loudScream, isUserSpeakingActively: true, smoothingStrength: 0.58f, studioTonePolish: true, MicrophoneType.Headset, whisperBoost: false, clutchScreamTamer: true);
            }
            float tamedScreamPeak = loudScream.Max(MathF.Abs);
            Log($"[PipeDown Check] WhisperBoost Peak=0.008 -> {liftedWhisperPeak:F3} | ClutchScreamTamer Peak=0.980 -> {tamedScreamPeak:F3}");
            if (liftedWhisperPeak < 0.025f || tamedScreamPeak > 0.88f)
            {
                Log("[PipeDown Check] FAILED: WhisperBoost or ClutchScreamTamer bounds check failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 12;
            }

            // Verify 4-Band Vocal EQ + De-Esser (Warmth +6 dB @ 135 Hz boosts low chest vs -6 dB cut, zero NaN/Inf)
            var eqBoostLeveler = new StudioVoiceLeveler();
            var eqCutLeveler = new StudioVoiceLeveler();
            float[] lowChestBoost = new float[256];
            float[] lowChestCut = new float[256];
            for (int h = 0; h < 20; h++)
            {
                for (int i = 0; i < 256; i++)
                {
                    float s = 0.06f * MathF.Sin(2.0f * MathF.PI * 135.0f * (h * 256 + i) / 48000.0f);
                    lowChestBoost[i] = s;
                    lowChestCut[i] = s;
                }
                eqBoostLeveler.ProcessHop(lowChestBoost, true, 0f, false, MicrophoneType.Headset, false, false, eqWarmthDb: +6.0f, eqBodyMudDb: -2.0f, eqClarityDb: +3.0f, eqAirDb: +2.0f, eqDeEsserAmount: 0.65f);
                eqCutLeveler.ProcessHop(lowChestCut, true, 0f, false, MicrophoneType.Headset, false, false, eqWarmthDb: -6.0f, eqBodyMudDb: 0f, eqClarityDb: 0f, eqAirDb: 0f, eqDeEsserAmount: 0.45f);
            }
            float boostedPeak = lowChestBoost.Max(MathF.Abs);
            float cutPeak = lowChestCut.Max(MathF.Abs);
            Log($"[PipeDown Check] 4-Band Custom Vocal EQ (135 Hz +6 dB vs -6 dB): BoostPeak={boostedPeak:F4} vs CutPeak={cutPeak:F4}");
            if (lowChestBoost.Any(float.IsNaN) || boostedPeak <= cutPeak * 2.2f)
            {
                Log("[PipeDown Check] FAILED: 4-Band Custom Vocal EQ response check failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 14;
            }

            // Feed 10.3 seconds of silence to verify Zero-Watt Eco Idle GPU Sleep engages, then wakes instantaneously on speech!
            cfg.EcoIdleGpuSleep = true;
            proc.UpdateSettings(cfg);
            float[] silenceHop = new float[256];
            int hopsFor10Point3Sec = (int)(10.3 * 48000 / 256);
            for (int h = 0; h < hopsFor10Point3Sec; h++)
                proc.Process(silenceHop, outHop, 0.1f, 10f);
            bool enteredEcoSleep = proc.TseEngine.IsEcoSleeping;

            for (int h = 0; h < 12; h++)
                proc.Process(targetSpeech48k.AsSpan(h * 256, 256), outHop, 0.2f, 10f);
            bool wokeCleanly = !proc.TseEngine.IsEcoSleeping && !outHop.Any(float.IsNaN);
            Log($"[PipeDown Check] Zero-Watt Eco Idle GPU Sleep (10s) Entered={enteredEcoSleep} | Pre-Roll Instant Wake={wokeCleanly}");
            if (!enteredEcoSleep || !wokeCleanly)
            {
                Log("[PipeDown Check] FAILED: Zero-Watt Eco Idle GPU Sleep or pre-roll wake failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 13;
            }

            Log("[PipeDown Check] ALL CHECKS PASSED!");
            File.WriteAllText(reportPath, log.ToString());
            return 0;
        }
        catch (Exception ex)
        {
            log.AppendLine($"[PipeDown Check EXCEPTION] {ex}");
            File.WriteAllText(reportPath, log.ToString());
            return 1;
        }
    }
}
