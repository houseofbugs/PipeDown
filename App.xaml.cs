using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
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
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            if (ev.ExceptionObject is Exception ex)
                DiagnosticLogger.Error("Unhandled AppDomain exception", ex);
            EmergencyRestoreMic();
        };
        DispatcherUnhandledException += (_, ev) =>
        {
            DiagnosticLogger.Error("Unhandled UI Dispatcher exception", ev.Exception);
            EmergencyRestoreMic();
        };
        TaskScheduler.UnobservedTaskException += (_, ev) =>
        {
            DiagnosticLogger.Error("Unobserved Task exception", ev.Exception);
        };
        SessionEnding += (_, _) =>
        {
            DiagnosticLogger.Info("Windows session ending; restoring microphone defaults if needed.");
            EmergencyRestoreMic();
        };
        Exit += (_, _) =>
        {
            DiagnosticLogger.Info("PipeDown exiting cleanly.");
            EmergencyRestoreMic();
            ReleaseSingleInstanceResources();
        };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => EmergencyRestoreMic();

        bool isAutostart = e.Args.Any(a => string.Equals(a, "--autostart", StringComparison.OrdinalIgnoreCase));
        DiagnosticLogger.Info($"PipeDown starting (args=[{string.Join(' ', e.Args)}], autostart={isAutostart}, os={Environment.OSVersion}, uptimeMs={Environment.TickCount64}).");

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
            if (!string.IsNullOrWhiteSpace(summary))
                DiagnosticLogger.Info($"Startup recovery banner: {summary}");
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

        if (isAutostart && mainWin.ShouldHideToTrayOnAutostart)
        {
            DiagnosticLogger.Info("Launching minimized to system tray (--autostart).");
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
    /// 1) Pure CPU AVX2/VNNI execution of VoxLock v2 INT8 (27M 128x6), native 48 kHz DeepFilterNet3 (df.dll), &amp; WeSpeaker CAM++ (512-dim)
    /// 2) Locally compiled Xiph RNNoise v0.2 P/Invoke (rnnoise.dll)
    /// 3) Lazy GlobalHotkeyManager Raw Input registration + VB-Cable &amp; GitHubUpdater strict HTTPS domain pinning / SHA-256 verification
    /// 4) CoreAudioCrashJournal atomic last_mic_state.json write/read/clear lifecycle
    /// 5) AVX2/FMA SIMD parity, 91-tap Kaiser FIR response, sample-aligned hybrid crossfade, Dual-Speaker -inf dB clamp + double-talk preservation, &amp; real-time speed (RTF)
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
            int propVarSize = Marshal.SizeOf<PropVariant>();
            if (propVarSize != 24)
            {
                Log($"[PipeDown Check] FAILED: Win64 PropVariant size={propVarSize} (expected 24 bytes)!");
                File.WriteAllText(reportPath, log.ToString());
                return 4;
            }

            var captures = AudioDeviceManager.GetCaptureDevices();
            var renders = AudioDeviceManager.GetRenderDevices();
            Log($"[PipeDown Check] Win64 PropVariant={propVarSize}B | Capture devices: {captures.Count}, Render devices: {renders.Count}");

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

            // 4. Verify CPU AVX2/VNNI VoxLock v2 INT8 + DeepFilterNet3 48 kHz + WeSpeaker CAM++ + Xiph RNNoise v0.2
            using var proc = new VoiceIsolationProcessor();
            Log($"[PipeDown Check] SIMD:  {SimdDsp.SimdCapabilityLabel} (Avx2+Fma={SimdDsp.IsAvx2FmaSupported})");
            Log($"[PipeDown Check] TSE:   {proc.TseEngine.ModelDiagnostics}");
            Log($"[PipeDown Check] DFN3:  {proc.DeepFilterNet.Diagnostics}");
            Log($"[PipeDown Check] CAM++: {proc.CamEncoder.Diagnostics}");
            Log($"[PipeDown Check] RNNoise Native Loaded: {proc.RnNoise.IsNativeLoaded}");

            if (!proc.TseEngine.IsModelLoaded || !proc.DeepFilterNet.IsNativeLoaded || !proc.CamEncoder.IsLoaded || !proc.RnNoise.IsNativeLoaded)
            {
                Log("[PipeDown Check] FAILED: Neural or native engine failed to initialize!");
                File.WriteAllText(reportPath, log.ToString());
                return 2;
            }

            // 4a. Test A: Verify AVX2/FMA SIMD dot-product numerical parity against scalar reference on non-8-aligned length (517)
            var rng = new Random(42);
            float[] simdA = new float[517];
            float[] simdB = new float[517];
            for (int i = 0; i < simdA.Length; i++)
            {
                simdA[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
                simdB[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
            }
            float simdDot = SimdDsp.DotProduct(simdA, simdB);
            float scalarDot = SimdDsp.DotProductScalar(simdA, simdB);
            float dotErr = MathF.Abs(simdDot - scalarDot);
            Log($"[PipeDown Check] SIMD DotProduct Parity (N=517): SIMD={simdDot:F6} vs Scalar={scalarDot:F6} | Err={dotErr:E2}");
            if (dotErr > 1e-4f)
            {
                Log("[PipeDown Check] FAILED: SIMD DotProduct parity error exceeded 1e-4!");
                File.WriteAllText(reportPath, log.ToString());
                return 15;
            }

            // 4b. Test B: Verify 91-tap Kaiser FIR frequency response (flat @ 6 kHz, <= -40 dB @ 8 kHz Nyquist, <= -68 dB @ 8.5/12 kHz)
            static double EvalFirDb(ReadOnlySpan<float> h, double freqHz)
            {
                int mid = (h.Length - 1) / 2;
                double w = 2.0 * Math.PI * freqHz / 48000.0;
                double re = 0.0, im = 0.0;
                for (int i = 0; i < h.Length; i++)
                {
                    double ang = w * (i - mid);
                    re += h[i] * Math.Cos(ang);
                    im -= h[i] * Math.Sin(ang);
                }
                return 20.0 * Math.Log10(Math.Sqrt(re * re + im * im) + 1e-12);
            }
            var fir = proc.TseEngine.FirCoefficients;
            double db6k = EvalFirDb(fir, 6000.0);
            double db8k = EvalFirDb(fir, 8000.0);
            double db8500 = EvalFirDb(fir, 8500.0);
            double db12k = EvalFirDb(fir, 12000.0);
            Log($"[PipeDown Check] 91-Tap Kaiser FIR: 6kHz={db6k:F2} dB | 8kHz={db8k:F2} dB | 8.5kHz={db8500:F2} dB | 12kHz={db12k:F2} dB");
            if (Math.Abs(db6k) > 0.35 || db8k > -40.0 || db8500 > -68.0 || db12k > -68.0)
            {
                Log("[PipeDown Check] FAILED: 91-tap Kaiser FIR stopband/passband check failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 16;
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

            // 4c. Test C: Verify zero high-band air bleed on pure VoxLock path (10.5 kHz tone must be attenuated > 55 dB)
            {
                using var bleedVox = new VoxLockTseEngine();
                bleedVox.ApplyEnrollment(targetEnr.TargetTse);
                float[] hfTone = new float[48000];
                for (int i = 0; i < hfTone.Length; i++)
                    hfTone[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 10500.0f * i / 48000.0f);
                float[] hfOut = new float[48000];
                for (int pos = 0; pos + 256 <= hfTone.Length; pos += 256)
                    bleedVox.Process48k(hfTone.AsSpan(pos, 256), hfOut.AsSpan(pos, 256), 1.0f, true, null, ecoIdleEnabled: false);
                float inRmsHf = MathF.Sqrt(SimdDsp.SumSquares(hfTone.AsSpan(24000, 20000)) / 20000f);
                float outRmsHf = MathF.Sqrt(SimdDsp.SumSquares(hfOut.AsSpan(24000, 20000)) / 20000f);
                float attenHfDb = 20f * MathF.Log10((inRmsHf + 1e-9f) / (outRmsHf + 1e-9f));
                Log($"[PipeDown Check] Pure VoxLock Zero Air-Bleed (10.5 kHz): Attenuation={attenHfDb:F1} dB (Expected > 55 dB)");
                if (attenHfDb < 55f)
                {
                    Log("[PipeDown Check] FAILED: Unexpected high-band (>8 kHz) bleed through VoxLock path!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 17;
                }
            }

            // 4d. Test D: Verify DeepFilterNet3 48 kHz broadband noise suppression (>=18 dB) + >8.5 kHz studio air preservation
            {
                using var dfnTest = new DeepFilterNet3Filter(26.0f);
                float[] noiseIn = new float[48000];
                float[] noiseOut = new float[48000];
                var nRng = new Random(1337);
                for (int i = 0; i < noiseIn.Length; i++)
                    noiseIn[i] = (float)((nRng.NextDouble() * 2.0 - 1.0) * 0.08);
                for (int pos = 0; pos + 256 <= noiseIn.Length; pos += 256)
                    dfnTest.Process(noiseIn.AsSpan(pos, 256), noiseOut.AsSpan(pos, 256), 1.0f, ecoSleeping: false);
                float nInRms = MathF.Sqrt(SimdDsp.SumSquares(noiseIn.AsSpan(24000, 20000)) / 20000f);
                float nOutRms = MathF.Sqrt(SimdDsp.SumSquares(noiseOut.AsSpan(24000, 20000)) / 20000f);
                float nAttenDb = 20f * MathF.Log10((nInRms + 1e-9f) / (nOutRms + 1e-9f));

                // Clean target voice + gentle speech-modulated upper vocal air (9.6 kHz + 11.4 kHz) on a fresh DFN3 instance
                using var dfnVoiceTest = new DeepFilterNet3Filter(26.0f);
                float[] airVoice = new float[48000];
                float[] airVoiceOut = new float[48000];
                float[] voxAirOut = new float[48000];
                for (int i = 0; i < airVoice.Length; i++)
                {
                    double t = i / 48000.0;
                    double env = 0.65 + 0.35 * Math.Sin(2.0 * Math.PI * 3.4 * t);
                    double hfFormant = 0.018 * Math.Sin(2.0 * Math.PI * 9600.0 * t) + 0.014 * Math.Sin(2.0 * Math.PI * 11400.0 * t);
                    airVoice[i] = (float)(targetSpeech48k[i] + env * hfFormant);
                }

                using var cmpVox = new VoxLockTseEngine();
                cmpVox.ApplyEnrollment(targetEnr.TargetTse);
                for (int pos = 0; pos + 256 <= airVoice.Length; pos += 256)
                {
                    dfnVoiceTest.Process(airVoice.AsSpan(pos, 256), airVoiceOut.AsSpan(pos, 256), 1.0f, ecoSleeping: false);
                    cmpVox.Process48k(airVoice.AsSpan(pos, 256), voxAirOut.AsSpan(pos, 256), 1.0f, true, null, ecoIdleEnabled: false);
                }
                float voiceOutRms = MathF.Sqrt(SimdDsp.SumSquares(airVoiceOut.AsSpan(24000, 20000)) / 20000f);
                // Exact DFT magnitude projection at 9,600 Hz (zero skirt leakage from the 2,450 Hz vocal formant)
                static double MeasureToneAmp(ReadOnlySpan<float> buf, int start, int count, double freqHz)
                {
                    double c = 0.0, s = 0.0;
                    double w = 2.0 * Math.PI * freqHz / 48000.0;
                    for (int i = 0; i < count; i++)
                    {
                        double x = buf[start + i];
                        double ang = w * (start + i);
                        c += x * Math.Cos(ang);
                        s += x * Math.Sin(ang);
                    }
                    return 2.0 * Math.Sqrt(c * c + s * s) / count;
                }
                double dfn9600 = MeasureToneAmp(airVoiceOut, 24000, 20000, 9600.0);
                double vox9600 = MeasureToneAmp(voxAirOut, 24000, 20000, 9600.0);
                Log($"[PipeDown Check] DeepFilterNet3 48 kHz: WhiteNoiseAtten={nAttenDb:F1} dB (>=18 dB) | VoiceOutRms={voiceOutRms:F4} | 9.6kHz DFN3={dfn9600:F6} vs VoxLock={vox9600:F6} | LSNR={dfnVoiceTest.LastLocalSnrDb:F1} dB");
                if (nAttenDb < 18.0f || voiceOutRms < 0.03f || dfn9600 < 0.0003 || dfn9600 <= vox9600 * 20.0)
                {
                    Log("[PipeDown Check] FAILED: DeepFilterNet3 48 kHz noise suppression or high-band preservation check failed!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 18;
                }
            }

            // 4e. Test E: Verify exact <= 2 sample cross-correlation phase alignment between aligned DeepFilterNet3 & VoxLockTseEngine
            int measuredLag = VoiceIsolationProcessor.MeasureDifferentialLagSamples(targetEnr.TargetTse, targetSpeech48k);
            Log($"[PipeDown Check] Hybrid Crossfade Phase Alignment (DFN3 vs VoxLock): Lag={measuredLag} samples @ 48 kHz (Expected |lag| <= 2)");
            if (Math.Abs(measuredLag) > 2)
            {
                Log($"[PipeDown Check] FAILED: Hybrid crossfade alignment lag={measuredLag} exceeds +/-2 samples!");
                File.WriteAllText(reportPath, log.ToString());
                return 19;
            }

            // 5. Benchmark 1.0 second of Hybrid 48 kHz (DeepFilterNet3 + VoxLock v2 INT8 + CAM++ + DualSpeakerGate) streaming speed!
            var cfg = new FilterSettings();
            cfg.UniversalVoiceMode = false;
            cfg.ApplyPreset(IsolationPreset.SelectiveHearing);
            cfg.Hybrid48kStudioMode = true;
            cfg.BlockedVoiceEnabled = true;
            proc.UpdateSettings(cfg);

            long t0 = Stopwatch.GetTimestamp();
            int steps1Sec = 48000 / 256;
            for (int h = 0; h < steps1Sec; h++)
                proc.Process(targetSpeech48k.AsSpan((h * 256) % (targetSpeech48k.Length - 256), 256), outHop, 0.3f, 10f);
            long elapsedTicks = Stopwatch.GetTimestamp() - t0;
            double wallMs = elapsedTicks * 1000.0 / Stopwatch.Frequency;
            double rtf = wallMs / 1000.0;
            Log($"[PipeDown Check] 1000 ms 48 kHz Hybrid ({proc.TseEngine.ActiveProvider}, AvgStep={proc.TseEngine.AvgStepInferenceMs:F2} ms) took {wallMs:F2} ms wall time (RTF={rtf:F4})");
            if (rtf > 0.75)
            {
                Log($"[PipeDown Check] FAILED: CPU INT8 real-time factor RTF={rtf:F4} exceeded 0.75!");
                File.WriteAllText(reportPath, log.ToString());
                return 20;
            }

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
            Log($"[PipeDown Check] Double-Talk Gate Status={gateTest.CurrentStatus} | GateGain={gateTest.CurrentGainLinear:F3}");
            if (gateTest.CurrentStatus != LiveSpeakerStatus.BothSpeaking || gateTest.CurrentGainLinear < 0.99f)
            {
                Log("[PipeDown Check] FAILED: Double-talk preservation check failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 10;
            }

            // 6. Verify KeyboardClickShaver, Late-Night Whisper Boost, Clutch Scream Ear-Saver & Eco Idle CPU Sleep (10s)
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

            // Feed 10.3 seconds of silence to verify Eco Idle CPU Sleep (10s) engages, then wakes instantaneously on speech!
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
            Log($"[PipeDown Check] Eco Idle CPU Sleep (10s) Entered={enteredEcoSleep} | Pre-Roll Instant Wake={wokeCleanly}");
            if (!enteredEcoSleep || !wokeCleanly)
            {
                Log("[PipeDown Check] FAILED: Eco Idle CPU Sleep (10s) or pre-roll wake failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 13;
            }

            // 7. Verify DeepFilterNet3 10 ms instant pre-roll wake even before VoxLock finishes its 48 ms step (zero first-syllable clipping)
            {
                using var dfnWakeTest = new DeepFilterNet3Filter(26.0f);
                float[] quietHop = new float[256];
                for (int h = 0; h < 20; h++)
                    dfnWakeTest.Process(quietHop, outHop, 1.0f, ecoSleeping: true);

                // Feed 10 hops (2,560 samples = 53.3 ms > 1,920-sample latency) of speech while host ecoSleeping flag is STILL true
                float[] wakeStreamOut = new float[256 * 10];
                for (int h = 0; h < 10; h++)
                    dfnWakeTest.Process(targetSpeech48k.AsSpan(h * 256, 256), wakeStreamOut.AsSpan(h * 256, 256), 1.0f, ecoSleeping: true);

                float firstSyllableRms = MathF.Sqrt(SimdDsp.SumSquares(wakeStreamOut.AsSpan(1920, 640)) / 640f);
                Log($"[PipeDown Check] DeepFilterNet3 10 ms Pre-Roll Wake RMS={firstSyllableRms:F4} (Expected > 0.010)");
                if (firstSyllableRms < 0.010f || wakeStreamOut.Any(float.IsNaN))
                {
                    Log("[PipeDown Check] FAILED: DeepFilterNet3 clipped first syllable during Eco-Sleep wake!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 21;
                }
            }

            // 8. Verify Full Muzzle custom-slider strict lock & post-transition 0-sample hybrid phase lock
            {
                cfg.ApplyPreset(IsolationPreset.FullMuzzle);
                cfg.ActivePreset = IsolationPreset.Custom; // Simulate nudging Mic Volume slider after selecting Full Muzzle
                cfg.OutputGainDb = 2.5f;
                cfg.EcoIdleGpuSleep = false;
                proc.UpdateSettings(cfg);

                // Run 17 unaligned 256-sample hops (4,352 samples — neither mod 480 nor mod 2,304 aligned)
                for (int h = 0; h < 17; h++)
                    proc.Process(targetSpeech48k.AsSpan(h * 256, 256), outHop, 0.2f, 10f);

                bool stayedStrictVoiceLock = !proc.Telemetry.IsDeepFilterNetActive && proc.Telemetry.IsRnNoiseActive;

                // Switch back to Selective Hearing 48 kHz Hybrid and measure live differential lag across proc.TseEngine & proc.DeepFilterNet
                cfg.ApplyPreset(IsolationPreset.SelectiveHearing);
                cfg.Hybrid48kStudioMode = true;
                proc.UpdateSettings(cfg);
                proc.Process(targetSpeech48k.AsSpan(0, 256), outHop, 0.2f, 10f); // Triggers synchronized ResetStreamAlignment()

                int totalAlignSamples = (int)(1.2 * 48000 / 256) * 256;
                float[] liveVox = new float[totalAlignSamples];
                float[] liveDfnAligned = new float[totalAlignSamples];
                float[] testAlignRing = new float[4096];
                int testAlignWrite = 0;
                float[] burstSig = new float[totalAlignSamples];
                for (int i = 0; i < totalAlignSamples; i++)
                {
                    double t = i / 48000.0;
                    bool b = (t >= 0.40 && t < 0.48) || (t >= 0.59 && t < 0.65) || (t >= 0.74 && t < 0.83);
                    burstSig[i] = b ? targetSpeech48k[i] : targetSpeech48k[i] * 0.15f;
                }
                Span<float> hV = stackalloc float[256];
                Span<float> hD = stackalloc float[256];
                for (int pos = 0; pos < totalAlignSamples; pos += 256)
                {
                    proc.TseEngine.Process48k(burstSig.AsSpan(pos, 256), hV, 1.0f, true, null, ecoIdleEnabled: false);
                    proc.DeepFilterNet.Process(burstSig.AsSpan(pos, 256), hD, 1.0f, ecoSleeping: false);
                    hV.CopyTo(liveVox.AsSpan(pos, 256));
                    for (int i = 0; i < 256; i++)
                    {
                        testAlignRing[testAlignWrite] = hD[i];
                        int rIdx = (testAlignWrite - VoiceIsolationProcessor.DfnExtraAlignDelaySamples) & 4095;
                        liveDfnAligned[pos + i] = testAlignRing[rIdx];
                        testAlignWrite = (testAlignWrite + 1) & 4095;
                    }
                }

                int corrStart = (int)(0.38 * 48000);
                int corrLen = (int)(0.48 * 48000);
                int postSwitchLag = 0;
                double bestC = double.NegativeInfinity;
                for (int lag = -600; lag <= 600; lag++)
                {
                    double c = SimdDsp.DotProduct(liveVox.AsSpan(corrStart, corrLen), liveDfnAligned.AsSpan(corrStart + lag, corrLen));
                    if (c > bestC) { bestC = c; postSwitchLag = lag; }
                }

                Log($"[PipeDown Check] FullMuzzle Custom Lock={stayedStrictVoiceLock} | Post-Switch Hybrid Lag={postSwitchLag} samples @ 48 kHz (Expected |lag| <= 2)");
                if (!stayedStrictVoiceLock || Math.Abs(postSwitchLag) > 2)
                {
                    Log("[PipeDown Check] FAILED: FullMuzzle custom lock or post-switch hybrid phase alignment failed!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 22;
                }
            }

            // 9. Verify DiagnosticLogger rolling rotation, PII scrubbing & pre-filled GitHub Issue URL safety
            {
                string tmpLogDir = Path.Combine(Path.GetTempPath(), "pd_log_check_" + Guid.NewGuid().ToString("N")[..8]);
                string tmpLog = Path.Combine(tmpLogDir, "pipedown.log");
                string tmpOld = Path.Combine(tmpLogDir, "pipedown.old.log");
                try
                {
                    DiagnosticLogger.WriteToPath(tmpLog, tmpOld, 128, "INFO", new string('A', 90));
                    DiagnosticLogger.WriteToPath(tmpLog, tmpOld, 128, "INFO", new string('B', 90));
                    DiagnosticLogger.WriteToPath(tmpLog, tmpOld, 128, "INFO", "Final entry");
                    bool rolled = File.Exists(tmpOld) && File.Exists(tmpLog);

                    string rawPii = $@"Path C:\Users\TestGamer\AppData\Local\PipeDown user={Environment.UserName} pc={Environment.MachineName}";
                    string scrubbed = DiagnosticLogger.ScrubPii(rawPii);
                    bool piiClean = !scrubbed.Contains("TestGamer", StringComparison.OrdinalIgnoreCase) &&
                                    (Environment.UserName.Length < 2 || !scrubbed.Contains(Environment.UserName, StringComparison.OrdinalIgnoreCase)) &&
                                    (Environment.MachineName.Length < 2 || !scrubbed.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase));

                    string issueUrl = DiagnosticLogger.BuildPreFilledGitHubIssueUrl(new string('X', 5000), "Boot test");
                    bool urlSafe = issueUrl.StartsWith("https://github.com/houseofbugs/PipeDown/issues/new?", StringComparison.Ordinal) &&
                                   issueUrl.Length < 7000;

                    Log($"[PipeDown Check] DiagnosticLogger Rolled={rolled} | PiiScrubbed={piiClean} | IssueUrlSafe={urlSafe} (len={issueUrl.Length})");
                    if (!rolled || !piiClean || !urlSafe)
                    {
                        Log("[PipeDown Check] FAILED: DiagnosticLogger verification failed!");
                        File.WriteAllText(reportPath, log.ToString());
                        return 23;
                    }
                }
                finally
                {
                    try { Directory.Delete(tmpLogDir, recursive: true); } catch { }
                }
            }

            // 10. Verify ResolveSavedOrInitialMicrophone waits silently on missing preferred headset & rebinds by Name
            {
                var fakeBootDevices = new List<AudioDeviceInfo>
                {
                    new() { Id = "{cam-1}", Name = "HD Webcam Mic", IsDefault = true, IsVirtualCable = false }
                };
                var bootRes = AudioDeviceManager.ResolveSavedOrInitialMicrophone(fakeBootDevices, "{headset-old-guid}", "HyperX Cloud III Wireless", out bool waitFlag);
                fakeBootDevices.Add(new AudioDeviceInfo { Id = "{headset-new-guid}", Name = "HyperX Cloud III Wireless", IsDefault = false, IsVirtualCable = false });
                var wakeRes = AudioDeviceManager.ResolveSavedOrInitialMicrophone(fakeBootDevices, "{headset-old-guid}", "HyperX Cloud III Wireless", out bool waitAfterWake);
                Log($"[PipeDown Check] Boot Mic Guard Waiting={waitFlag} (Null={bootRes == null}) | ReboundByName={wakeRes?.Id == "{headset-new-guid}"} (Waiting={waitAfterWake})");
                if (!waitFlag || bootRes != null || waitAfterWake || wakeRes?.Id != "{headset-new-guid}")
                {
                    Log("[PipeDown Check] FAILED: ResolveSavedOrInitialMicrophone boot guard or name rebind failed!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 24;
                }
            }

            // 11. Verify atomic Win32 ClipboardHelper roundtrip & preserve existing user clipboard text
            {
                bool savedPrev = ClipboardHelper.TryGetText(IntPtr.Zero, out string? prevClipboard);
                const string probe = "PipeDown-Clipboard-Check-v1.3.0";
                bool wroteOk = ClipboardHelper.TrySetText(probe, IntPtr.Zero, out string? clipErr);
                bool readOk = wroteOk && ClipboardHelper.TryGetText(IntPtr.Zero, out string? clipReadBack) && string.Equals(clipReadBack, probe, StringComparison.Ordinal);
                if (savedPrev && !string.IsNullOrEmpty(prevClipboard))
                    ClipboardHelper.TrySetText(prevClipboard, IntPtr.Zero, out _);

                Log($"[PipeDown Check] ClipboardHelper Atomic Roundtrip={readOk} (WriteOk={wroteOk}, Err='{clipErr ?? "none"}')");
                if (!readOk)
                {
                    Log("[PipeDown Check] FAILED: ClipboardHelper atomic roundtrip failed!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 25;
                }
            }

            // 12. Verify Universal ("Any Voice") 48 kHz Zero-Enrollment Pipeline across PoliteNod / SelectiveHearing / FullMuzzle
            {
                using var uniProc = new VoiceIsolationProcessor();
                bool allDfnActive = true;
                var noiseRng = new Random(1337);
                float[] noiseIn = new float[48000];
                for (int i = 0; i < noiseIn.Length; i++)
                    noiseIn[i] = (float)((noiseRng.NextDouble() * 2.0 - 1.0) * 0.045);

                float[] uniOut = new float[256];
                double uniNoiseOutSq = 0;
                int uniNoiseSamples = 0;
                foreach (var preset in new[] { IsolationPreset.PoliteNod, IsolationPreset.SelectiveHearing, IsolationPreset.FullMuzzle })
                {
                    var uSet = new FilterSettings
                    {
                        FilterEnabled = true,
                        UniversalVoiceMode = true,
                        EcoIdleGpuSleep = false,
                        BlockedVoiceEnabled = false
                    };
                    uSet.ApplyPreset(preset);
                    uniProc.UpdateSettings(uSet);

                    for (int pos = 0; pos + 256 <= noiseIn.Length; pos += 256)
                    {
                        uniProc.Process(noiseIn.AsSpan(pos, 256), uniOut, 0.2f, 10f);
                        if (preset == IsolationPreset.SelectiveHearing && pos >= 16384)
                        {
                            uniNoiseOutSq += SimdDsp.SumSquares(uniOut);
                            uniNoiseSamples += 256;
                        }
                    }

                    if (!uniProc.Telemetry.IsDeepFilterNetActive || !uniProc.Telemetry.IsUniversalModeActive)
                        allDfnActive = false;
                }

                double noiseInRms = Math.Sqrt(SimdDsp.SumSquares(noiseIn.AsSpan(16384, uniNoiseSamples)) / uniNoiseSamples);
                double noiseOutRms = Math.Sqrt(uniNoiseOutSq / Math.Max(1, uniNoiseSamples));
                double uniNoiseAttenDb = 20.0 * Math.Log10((noiseInRms + 1e-9) / (noiseOutRms + 1e-9));

                var selSet = new FilterSettings
                {
                    FilterEnabled = true,
                    UniversalVoiceMode = true,
                    EcoIdleGpuSleep = false,
                    BlockedVoiceEnabled = false
                };
                selSet.ApplyPreset(IsolationPreset.SelectiveHearing);
                uniProc.UpdateSettings(selSet);
                for (int pos = 0; pos + 256 <= 48000; pos += 256)
                    uniProc.Process(targetSpeech48k.AsSpan(pos, 256), uniOut, 0.2f, 10f);

                bool uniSpeakingDetected = uniProc.Telemetry.IsUserSpeaking && uniProc.Telemetry.SpeakerStatus == LiveSpeakerStatus.TargetSpeaking;
                Log($"[PipeDown Check] Universal Mode (0 enrolled): AllPresetsDfn={allDfnActive} | NoiseAtten={uniNoiseAttenDb:F1} dB (>=18 dB) | Speaking={uniSpeakingDetected}");
                if (!allDfnActive || uniNoiseAttenDb < 18.0 || !uniSpeakingDetected)
                {
                    Log("[PipeDown Check] FAILED: Universal Any Voice 48 kHz pipeline check failed!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 26;
                }

                // 13. Verify Smart Close-Mic Distance Gate in Universal Mode
                float[] closeVoice = SynthesizeVoice48k(1.0, baseF0: 210.0, formant1: 760.0, formant2: 2200.0, amp: 0.28f);
                float[] farChatter = SynthesizeVoice48k(1.5, baseF0: 145.0, formant1: 520.0, formant2: 1650.0, amp: 0.008f);
                var dgSet = new FilterSettings
                {
                    FilterEnabled = true,
                    UniversalVoiceMode = true,
                    EcoIdleGpuSleep = false,
                    BlockedVoiceEnabled = false,
                    CloseMicDistanceGate = 0.85f,
                    NeuralVoiceIsolation = 0.88f,
                    VoiceSmoothingAgc = 0.0f,
                    SilenceCleanup = 0.0f,
                    OutputGainDb = 0.0f
                };
                uniProc.UpdateSettings(dgSet);

                for (int pos = 0; pos + 256 <= closeVoice.Length; pos += 256)
                    uniProc.Process(closeVoice.AsSpan(pos, 256), uniOut, 0.2f, 10f);

                float farGateGainMin = 1.0f;
                for (int pos = 0; pos + 256 <= farChatter.Length; pos += 256)
                {
                    uniProc.Process(farChatter.AsSpan(pos, 256), uniOut, 0.2f, 10f);
                    if (pos >= 32768)
                        farGateGainMin = Math.Min(farGateGainMin, uniProc.Telemetry.DistanceGateGainLinear);
                }

                float recoveryGateGain = 0f;
                for (int pos = 0; pos + 256 <= closeVoice.Length; pos += 256)
                {
                    uniProc.Process(closeVoice.AsSpan(pos, 256), uniOut, 0.2f, 10f);
                    recoveryGateGain = uniProc.Telemetry.DistanceGateGainLinear;
                }
                double farGateAttenDb = -20.0 * Math.Log10(Math.Max(farGateGainMin, 1e-4f));
                Log($"[PipeDown Check] Close-Mic Distance Gate: FarAtten={farGateAttenDb:F1} dB (>=10 dB) | RecoveryGain={recoveryGateGain:F2} (>=0.90)");
                if (farGateAttenDb < 10.0 || recoveryGateGain < 0.90f)
                {
                    Log("[PipeDown Check] FAILED: Smart Close-Mic Distance Gate check failed!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 27;
                }
            }

            // 14. Verify Blocked-Voice -inf dB single-talk clamp works in Universal Mode (with NO Target Voice enrolled!)
            {
                using var blkUniProc = new VoiceIsolationProcessor();
                var blkSet = new FilterSettings
                {
                    FilterEnabled = true,
                    UniversalVoiceMode = true,
                    EcoIdleGpuSleep = false,
                    BlockedVoiceEnabled = true,
                    BlockedVoiceThreshold = 0.36f,
                    CloseMicDistanceGate = 0.55f
                };
                blkUniProc.UpdateSettings(blkSet);
                blkUniProc.LoadSavedProfiles(new NeuralVoiceEnrollment(), new SpeakerEmbeddingProfile(), blockedEnr.Embedding);

                float[] blkOut = new float[256];
                float blkMinTailPeak = float.MaxValue;
                bool blkSawMuted = false;
                for (int pass = 0; pass < 1; pass++)
                {
                    for (int pos = 0; pos + 256 <= 192000 && pos + 256 <= blockedDesk48k.Length; pos += 256)
                    {
                        blkUniProc.Process(blockedDesk48k.AsSpan(pos, 256), blkOut, 0.2f, 10f);
                        if (pos >= 72000)
                        {
                            float pk = 0f;
                            for (int k = 0; k < 256; k++)
                                pk = Math.Max(pk, MathF.Abs(blkOut[k]));
                            blkMinTailPeak = Math.Min(blkMinTailPeak, pk);
                            if (blkUniProc.Telemetry.SpeakerStatus == LiveSpeakerStatus.BlockedMuted)
                                blkSawMuted = true;
                        }
                    }
                }
                Log($"[PipeDown Check] Universal Blocked-Voice Clamp (No Target): MutedSeen={blkSawMuted} | MinTailPeak={blkMinTailPeak:E3} (Expected 0.000E+000)");
                if (!blkSawMuted || blkMinTailPeak > 1e-6f)
                {
                    Log("[PipeDown Check] FAILED: Universal mode Blocked-Voice single-talk clamp failed!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 28;
                }
            }

            // 15. Verify Universal Mode 10s 0% CPU Eco-Sleep & instant pre-roll wake
            {
                using var ecoUniProc = new VoiceIsolationProcessor();
                ecoUniProc.UpdateSettings(new FilterSettings
                {
                    FilterEnabled = true,
                    UniversalVoiceMode = true,
                    EcoIdleGpuSleep = true,
                    BlockedVoiceEnabled = false,
                    VoiceSmoothingAgc = 0.0f
                });
                float[] quietHop = new float[256];
                float[] ecoOut = new float[256];
                for (int h = 0; h < 2000; h++) // ~10.67 s silence
                    ecoUniProc.Process(quietHop, ecoOut, 0.2f, 10f);
                bool uniSlept = ecoUniProc.Telemetry.IsEcoSleeping;

                float wakeBurstPeak = 0f;
                for (int pos = 0; pos + 256 <= 14400; pos += 256)
                {
                    ecoUniProc.Process(targetSpeech48k.AsSpan(pos, 256), ecoOut, 0.2f, 10f);
                    for (int k = 0; k < 256; k++)
                        wakeBurstPeak = Math.Max(wakeBurstPeak, MathF.Abs(ecoOut[k]));
                }
                bool uniWoke = !ecoUniProc.Telemetry.IsEcoSleeping;
                Log($"[PipeDown Check] Universal Eco-Sleep (10s): Entered={uniSlept} | Woke={uniWoke} | WakePeak={wakeBurstPeak:F3} (>0.015)");
                if (!uniSlept || !uniWoke || wakeBurstPeak <= 0.015f)
                {
                    Log("[PipeDown Check] FAILED: Universal mode Eco-Sleep or pre-roll wake failed!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 29;
                }
            }

            // 16. Verify RnNoiseAiFilter 0-sample dry/wet phase alignment (no 10 ms comb-filter) & NaN/Infinity immunity
            {
                using var rnWet = new RnNoiseAiFilter();
                using var rnDry = new RnNoiseAiFilter();
                int rnLen = 48000;
                float[] rnTest = new float[rnLen];
                for (int i = 0; i < rnLen; i++)
                {
                    double t = i / 48000.0;
                    bool burst = (t >= 0.45 && t < 0.53) || (t >= 0.64 && t < 0.70) || (t >= 0.78 && t < 0.87);
                    rnTest[i] = burst ? targetSpeech48k[i] : targetSpeech48k[i] * 0.12f;
                }
                float[] wetOut = new float[rnLen];
                float[] dryOut = new float[rnLen];
                for (int pos = 0; pos + 256 <= rnLen; pos += 256)
                {
                    rnWet.Process(rnTest.AsSpan(pos, 256), wetOut.AsSpan(pos, 256), 1.0f);
                    rnDry.Process(rnTest.AsSpan(pos, 256), dryOut.AsSpan(pos, 256), 0.02f);
                }
                int rnStart = (int)(0.42 * 48000);
                int rnCorrLen = (int)(0.46 * 48000);
                int rnBestLag = 0;
                double rnBestCorr = double.NegativeInfinity;
                for (int lag = -720; lag <= 720; lag++)
                {
                    double c = SimdDsp.DotProduct(wetOut.AsSpan(rnStart, rnCorrLen), dryOut.AsSpan(rnStart + lag, rnCorrLen));
                    if (c > rnBestCorr) { rnBestCorr = c; rnBestLag = lag; }
                }

                // NaN / +-Infinity poisoning check
                using var nanProc = new VoiceIsolationProcessor();
                nanProc.UpdateSettings(new FilterSettings { FilterEnabled = true, UniversalVoiceMode = true, EcoIdleGpuSleep = false });
                float[] poison = new float[256];
                poison[10] = float.NaN;
                poison[50] = float.PositiveInfinity;
                poison[90] = float.NegativeInfinity;
                float[] nanOut = new float[256];
                nanProc.Process(poison, nanOut, 0.2f, 10f);
                bool allFinite = true;
                for (int i = 0; i < 12; i++)
                {
                    nanProc.Process(targetSpeech48k.AsSpan(i * 256, 256), nanOut, 0.2f, 10f);
                    for (int k = 0; k < 256; k++)
                    {
                        if (!float.IsFinite(nanOut[k]))
                            allFinite = false;
                    }
                }
                Log($"[PipeDown Check] RNNoise Dry/Wet Lag={rnBestLag} samples (Expected |lag|<=2) | NaN/Inf Immunity={allFinite}");
                if (Math.Abs(rnBestLag) > 2 || !allFinite)
                {
                    Log("[PipeDown Check] FAILED: RNNoise dry/wet phase alignment or NaN/Infinity immunity failed!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 30;
                }
            }

            // 17. Verify Hold-to-Mute / Hold-to-Talk HotkeyReleased lifecycle, ToggleVoiceMode binding & GetMicEndpointHealth safety
            {
                using var hkHold = new GlobalHotkeyManager();
                var pressedList = new List<HotkeyAction>();
                var releasedList = new List<HotkeyAction>();
                hkHold.HotkeyPressed += a => pressedList.Add(a);
                hkHold.HotkeyReleased += a => releasedList.Add(a);
                hkHold.ApplyBindings("Ctrl+M", "Prior", "Next", "Ctrl+Shift+P", "Ctrl+Alt+V", "Ctrl+Shift+W", "Ctrl+Shift+U");
                bool countOk = hkHold.ActiveBindingCount == 7;

                // Hold 'V' (0x56) with Ctrl+Alt across repeated auto-repeat ticks, then release modifiers BEFORE 'V'
                hkHold.SimulateKeyTransitionForSelfCheck(0x56, isBreak: false, GlobalHotkeyManager.MOD_CONTROL | GlobalHotkeyManager.MOD_ALT, 1000);
                hkHold.SimulateKeyTransitionForSelfCheck(0x56, isBreak: false, GlobalHotkeyManager.MOD_CONTROL | GlobalHotkeyManager.MOD_ALT, 3500); // > 1.5s hold!
                hkHold.SimulateKeyTransitionForSelfCheck(0x56, isBreak: true, 0, 4000); // mods released first!

                // ToggleVoiceMode ('U' = 0x55 with Ctrl+Shift)
                hkHold.SimulateKeyTransitionForSelfCheck(0x55, isBreak: false, GlobalHotkeyManager.MOD_CONTROL | GlobalHotkeyManager.MOD_SHIFT, 4200);
                hkHold.SimulateKeyTransitionForSelfCheck(0x55, isBreak: true, 0, 4300);
                hkHold.ApplyBindings("", "", "", "", "", "", "");

                var nullHealth = AudioDeviceManager.GetMicEndpointHealth(null, null);
                bool holdOk = countOk &&
                              pressedList.Count == 2 &&
                              pressedList[0] == HotkeyAction.ToggleMicMute &&
                              pressedList[1] == HotkeyAction.ToggleVoiceMode &&
                              releasedList.Count == 2 &&
                              releasedList[0] == HotkeyAction.ToggleMicMute &&
                              releasedList[1] == HotkeyAction.ToggleVoiceMode &&
                              !nullHealth.IsAvailable;
                Log($"[PipeDown Check] Hotkey Hold/Release & 7-Slot Lifecycle={holdOk} (Pressed={pressedList.Count}, Released={releasedList.Count}) | MicHealthNullSafe={!nullHealth.IsAvailable}");
                if (!holdOk)
                {
                    Log("[PipeDown Check] FAILED: Hotkey Hold/Release lifecycle or ToggleVoiceMode binding failed!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 31;
                }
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
