using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using PipeDown.Audio;
using PipeDown.Dsp;

namespace PipeDown.Services;

/// <summary>
/// Full automated Linux DSP, Native Library (libdf.so / librnnoise.so), ONNX, Security,
/// Storage, Crash-Journal, Hotkey, Logging, and Unix-Socket IPC self-verification suite (`pipedown --check`).
/// Designed to run 100% headless in Linux CI and on user machines.
/// </summary>
public static class LinuxSelfCheck
{
    public static int Run()
    {
        var log = new StringBuilder();
        void Log(string line)
        {
            Console.WriteLine(line);
            log.AppendLine(line);
        }

        string reportPath = Path.Combine(Path.GetTempPath(), "pipedown_linux_selfcheck.txt");
        try
        {
            var serverInfo = LinuxAudioDeviceManager.GetAudioServerInfo();
            Log($"[PipeDown Linux Check] Version={LinuxUpdater.GetDisplayVersion()} | Distro={LinuxDiagnosticLogger.GetLinuxDistroPrettyName()} | Audio={serverInfo.DisplayLabel}");

            // 1. HTTPS domain pinning, virtual device detection & SHA-256 verification
            if (!LinuxUpdater.IsAllowedGitHubDownloadUrl("https://github.com/houseofbugs/PipeDown/releases/download/v1.3.0-linux-beta.1/pipedown_1.3.0~beta1_amd64.deb") ||
                LinuxUpdater.IsAllowedGitHubDownloadUrl("http://github.com/houseofbugs/PipeDown/releases/download/v1.3.0/pipedown.deb") ||
                LinuxUpdater.IsAllowedGitHubDownloadUrl("https://evil.example.com/pipedown.deb") ||
                !LinuxAudioDeviceManager.IsVirtualDeviceName(LinuxAudioDeviceManager.VirtualMicName) ||
                !LinuxAudioDeviceManager.IsVirtualDeviceName(LinuxAudioDeviceManager.PipeDownMicName))
            {
                Log("[PipeDown Linux Check] FAILED: HTTPS domain pinning or virtual device detection failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 4;
            }
            byte[] shaSample = Encoding.UTF8.GetBytes("PipeDown-Linux-Sha256-Test");
            string expectedHash = Convert.ToHexString(SHA256.HashData(shaSample)).ToLowerInvariant();
            string manifestSample = $"{expectedHash}  pipedown_1.3.0~beta1_amd64.deb\n";
            if (!LinuxUpdater.TryExtractExpectedSha256(manifestSample, "pipedown_1.3.0~beta1_amd64.deb", out string parsedHash) ||
                !LinuxUpdater.VerifySha256Hex(parsedHash, shaSample))
            {
                Log("[PipeDown Linux Check] FAILED: SHA256SUMS parser or digest verification failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 4;
            }
            Log("[PipeDown Linux Check] [1/22] HTTPS domain pinning & SHA-256 verification OK.");

            // 2. LinuxMicCrashJournal atomic write/read/clear roundtrip
            string testJournalPath = Path.Combine(Path.GetTempPath(), $"pd_linux_journal_{Guid.NewGuid():N}.json");
            LinuxMicCrashJournal.WriteJournalAtomic(new LinuxMicStateRecord
            {
                UncleanSwitchActive = true,
                OriginalDefaultSourceId = "alsa_input.usb-HyperX_Cloud_III-00.mono-fallback",
                OriginalPhysicalMicName = "HyperX Cloud III Wireless",
                SwitchedVirtualSourceId = LinuxAudioDeviceManager.VirtualMicName,
                ProcessId = Environment.ProcessId,
                SwitchedAtUtc = DateTime.UtcNow
            }, testJournalPath);
            var readBack = LinuxMicCrashJournal.ReadJournalSafe(testJournalPath);
            LinuxMicCrashJournal.ClearJournal(testJournalPath);
            if (readBack is not { UncleanSwitchActive: true, OriginalPhysicalMicName: "HyperX Cloud III Wireless" } || File.Exists(testJournalPath))
            {
                Log("[PipeDown Linux Check] FAILED: LinuxMicCrashJournal atomic roundtrip failed!");
                File.WriteAllText(reportPath, log.ToString());
                return 5;
            }
            Log("[PipeDown Linux Check] [2/22] LinuxMicCrashJournal atomic roundtrip OK.");

            // 3. Unix Domain Socket IPC roundtrip (single-instance & CLI control)
            string testSock = Path.Combine(Path.GetTempPath(), $"pd_ipc_check_{Guid.NewGuid():N}.sock");
            using (var ipc = new LinuxIpcService(testSock))
            {
                bool started = ipc.TryStartServer(cmd => $"ACK:{cmd}");
                bool pingOk = started && LinuxIpcService.TrySendCommand("PING", out string pong, testSock) && pong == "PONG";
                bool cmdOk = pingOk && LinuxIpcService.TrySendCommand("TOGGLE_MUTE", out string reply, testSock) && reply == "ACK:TOGGLE_MUTE";
                if (!cmdOk)
                {
                    Log($"[PipeDown Linux Check] FAILED: Unix socket IPC test failed (started={started}, ping={pingOk})!");
                    File.WriteAllText(reportPath, log.ToString());
                    return 6;
                }
            }
            Log("[PipeDown Linux Check] [3/22] Unix Domain Socket CLI/IPC roundtrip OK.");

            // 4. Native & ONNX engine initialization (VoxLock v2 INT8, libdf.so, CAM++, librnnoise.so)
            using var proc = new VoiceIsolationProcessor();
            Log($"[PipeDown Linux Check] SIMD:  {SimdDsp.SimdCapabilityLabel} (Avx2+Fma={SimdDsp.IsAvx2FmaSupported})");
            Log($"[PipeDown Linux Check] TSE:   {proc.TseEngine.ModelDiagnostics}");
            Log($"[PipeDown Linux Check] DFN3:  {proc.DeepFilterNet.Diagnostics}");
            Log($"[PipeDown Linux Check] CAM++: {proc.CamEncoder.Diagnostics}");
            Log($"[PipeDown Linux Check] RNNoise Native Loaded: {proc.RnNoise.IsNativeLoaded}");

            if (!proc.TseEngine.IsModelLoaded || !proc.DeepFilterNet.IsNativeLoaded || !proc.CamEncoder.IsLoaded || !proc.RnNoise.IsNativeLoaded)
            {
                Log("[PipeDown Linux Check] FAILED: Neural or native Linux library (libdf.so / librnnoise.so / ONNX) failed to load!");
                File.WriteAllText(reportPath, log.ToString());
                return 2;
            }
            Log("[PipeDown Linux Check] [4/22] All 4 AI engines loaded on Linux x64 OK.");

            // 5. AVX2/FMA SIMD dot-product parity
            var rng = new Random(42);
            float[] simdA = new float[517];
            float[] simdB = new float[517];
            for (int i = 0; i < simdA.Length; i++)
            {
                simdA[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
                simdB[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
            }
            float dotErr = MathF.Abs(SimdDsp.DotProduct(simdA, simdB) - SimdDsp.DotProductScalar(simdA, simdB));
            if (dotErr > 1e-4f)
            {
                Log($"[PipeDown Linux Check] FAILED: SIMD parity error {dotErr:E2} > 1e-4!");
                File.WriteAllText(reportPath, log.ToString());
                return 15;
            }
            Log($"[PipeDown Linux Check] [5/22] SIMD DotProduct parity OK (Err={dotErr:E2}).");

            // 6. 91-tap Kaiser FIR frequency response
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
            if (Math.Abs(db6k) > 0.35 || db8k > -40.0 || db8500 > -68.0 || db12k > -68.0)
            {
                Log($"[PipeDown Linux Check] FAILED: Kaiser FIR bounds failed ({db6k:F2}, {db8k:F2}, {db8500:F2}, {db12k:F2})!");
                File.WriteAllText(reportPath, log.ToString());
                return 16;
            }
            Log($"[PipeDown Linux Check] [6/22] 91-Tap Kaiser FIR OK (6k={db6k:F2}dB, 8.5k={db8500:F2}dB).");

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
            float[] outHop = new float[256];

            // 7. Enrollment + Multi-slot Blocked + Auto-Tune + .pipedown backup roundtrip
            proc.StartVoiceEnrollmentRecording(EnrollmentRole.TargetKeep, 5.0f);
            for (int pos = 0; pos + 256 <= targetSpeech48k.Length; pos += 256)
                proc.Process(targetSpeech48k.AsSpan(pos, 256), outHop, 0.2f, 10f);
            var targetEnr = proc.FinishVoiceEnrollment();
            if (!targetEnr.Success) return 3;

            proc.StartVoiceEnrollmentRecording(EnrollmentRole.BlockedMute, 5.0f);
            for (int pos = 0; pos + 256 <= blockedDesk48k.Length; pos += 256)
                proc.Process(blockedDesk48k.AsSpan(pos, 256), outHop, 0.2f, 10f);
            var blockedEnr = proc.FinishVoiceEnrollment();
            if (!blockedEnr.Success) return 3;

            float[] secondBlocked48k = SynthesizeVoice48k(5.0, baseF0: 138.0, formant1: 520.0, formant2: 1490.0, amp: 0.08f);
            proc.StartVoiceEnrollmentRecording(EnrollmentRole.BlockedMute, 5.0f, appendBlockedSlot: true);
            for (int pos = 0; pos + 256 <= secondBlocked48k.Length; pos += 256)
                proc.Process(secondBlocked48k.AsSpan(pos, 256), outHop, 0.2f, 10f);
            var blockedSlot2 = proc.FinishVoiceEnrollment();
            var autoCal = proc.ComputeRecommendedThresholds();
            if (!blockedSlot2.Success || blockedSlot2.Embedding.VoiceSlotCount != 2 || !autoCal.Calibrated)
                return 3;

            string tempBackupRoot = Path.Combine(Path.GetTempPath(), "pd_linux_bak_" + Guid.NewGuid().ToString("N")[..8]);
            try
            {
                string srcDir = Path.Combine(tempBackupRoot, "src");
                string dstDir = Path.Combine(tempBackupRoot, "dst");
                string archive = Path.Combine(tempBackupRoot, "profile.pipedown");
                Directory.CreateDirectory(srcDir);
                AppStorage.SaveEmbeddingFile(Path.Combine(srcDir, "blocked_embedding.bin"), blockedSlot2.Embedding);
                File.WriteAllText(Path.Combine(srcDir, "settings.json"), "{\"FilterEnabled\":true}");
                var expRes = AppStorage.ExportProfileBackup(archive, srcDir);
                var impRes = AppStorage.ImportProfileBackup(archive, dstDir);
                var reloaded = AppStorage.LoadEmbeddingFile(Path.Combine(dstDir, "blocked_embedding.bin"));
                if (!expRes.Success || !impRes.Success || reloaded.VoiceSlotCount != 2)
                    return 8;
            }
            finally { try { Directory.Delete(tempBackupRoot, recursive: true); } catch { } }
            Log($"[PipeDown Linux Check] [7/22] Target + Multi-Slot Blocked Enrollment, Auto-Tune & .pipedown Backup OK.");

            // 8. Pure VoxLock zero >8 kHz bleed
            {
                using var bleedVox = new VoxLockTseEngine();
                bleedVox.ApplyEnrollment(targetEnr.TargetTse);
                float[] hfTone = new float[48000];
                for (int i = 0; i < hfTone.Length; i++)
                    hfTone[i] = 0.25f * MathF.Sin(2.0f * MathF.PI * 10500.0f * i / 48000.0f);
                float[] hfOut = new float[48000];
                for (int pos = 0; pos + 256 <= hfTone.Length; pos += 256)
                    bleedVox.Process48k(hfTone.AsSpan(pos, 256), hfOut.AsSpan(pos, 256), 1.0f, true, null, ecoIdleEnabled: false);
                float attenHfDb = 20f * MathF.Log10(
                    (MathF.Sqrt(SimdDsp.SumSquares(hfTone.AsSpan(24000, 20000)) / 20000f) + 1e-9f) /
                    (MathF.Sqrt(SimdDsp.SumSquares(hfOut.AsSpan(24000, 20000)) / 20000f) + 1e-9f));
                if (attenHfDb < 55f) return 17;
                Log($"[PipeDown Linux Check] [8/22] Pure VoxLock Zero Air-Bleed OK ({attenHfDb:F1} dB).");
            }

            // 9. DeepFilterNet3 48 kHz broadband noise suppression + 9.6 kHz studio air preservation
            {
                using var dfnTest = new DeepFilterNet3Filter(26.0f);
                float[] noiseIn = new float[48000];
                float[] noiseOut = new float[48000];
                var nRng = new Random(1337);
                for (int i = 0; i < noiseIn.Length; i++)
                    noiseIn[i] = (float)((nRng.NextDouble() * 2.0 - 1.0) * 0.08);
                for (int pos = 0; pos + 256 <= noiseIn.Length; pos += 256)
                    dfnTest.Process(noiseIn.AsSpan(pos, 256), noiseOut.AsSpan(pos, 256), 1.0f, ecoSleeping: false);
                float nAttenDb = 20f * MathF.Log10(
                    (MathF.Sqrt(SimdDsp.SumSquares(noiseIn.AsSpan(24000, 20000)) / 20000f) + 1e-9f) /
                    (MathF.Sqrt(SimdDsp.SumSquares(noiseOut.AsSpan(24000, 20000)) / 20000f) + 1e-9f));

                using var dfnVoice = new DeepFilterNet3Filter(26.0f);
                using var cmpVox = new VoxLockTseEngine();
                cmpVox.ApplyEnrollment(targetEnr.TargetTse);
                float[] airVoice = new float[48000];
                float[] airOut = new float[48000];
                float[] voxAir = new float[48000];
                for (int i = 0; i < airVoice.Length; i++)
                {
                    double t = i / 48000.0;
                    double env = 0.65 + 0.35 * Math.Sin(2.0 * Math.PI * 3.4 * t);
                    airVoice[i] = (float)(targetSpeech48k[i] + env * (0.018 * Math.Sin(2.0 * Math.PI * 9600.0 * t) + 0.014 * Math.Sin(2.0 * Math.PI * 11400.0 * t)));
                }
                for (int pos = 0; pos + 256 <= airVoice.Length; pos += 256)
                {
                    dfnVoice.Process(airVoice.AsSpan(pos, 256), airOut.AsSpan(pos, 256), 1.0f, ecoSleeping: false);
                    cmpVox.Process48k(airVoice.AsSpan(pos, 256), voxAir.AsSpan(pos, 256), 1.0f, true, null, ecoIdleEnabled: false);
                }
                static double MeasureTone(ReadOnlySpan<float> buf, int start, int count, double freqHz)
                {
                    double c = 0, s = 0, w = 2.0 * Math.PI * freqHz / 48000.0;
                    for (int i = 0; i < count; i++)
                    {
                        double x = buf[start + i], ang = w * (start + i);
                        c += x * Math.Cos(ang);
                        s += x * Math.Sin(ang);
                    }
                    return 2.0 * Math.Sqrt(c * c + s * s) / count;
                }
                double dfn9600 = MeasureTone(airOut, 24000, 20000, 9600.0);
                double vox9600 = MeasureTone(voxAir, 24000, 20000, 9600.0);
                if (nAttenDb < 18.0f || dfn9600 < 0.0003 || dfn9600 <= vox9600 * 20.0)
                    return 18;
                Log($"[PipeDown Linux Check] [9/22] libdf.so 48 kHz Noise Suppression ({nAttenDb:F1} dB) & 9.6 kHz Air OK.");
            }

            // 10. Hybrid Crossfade Phase Alignment (<= 2 samples) + Real-time speed benchmark
            int measuredLag = VoiceIsolationProcessor.MeasureDifferentialLagSamples(targetEnr.TargetTse, targetSpeech48k);
            if (Math.Abs(measuredLag) > 2)
            {
                Log($"[PipeDown Linux Check] FAILED: Hybrid phase lag={measuredLag} > 2!");
                return 19;
            }

            var cfg = new FilterSettings { UniversalVoiceMode = false, Hybrid48kStudioMode = true, BlockedVoiceEnabled = true };
            cfg.ApplyPreset(IsolationPreset.SelectiveHearing);
            proc.UpdateSettings(cfg);
            long t0 = Stopwatch.GetTimestamp();
            for (int h = 0; h < 48000 / 256; h++)
                proc.Process(targetSpeech48k.AsSpan((h * 256) % (targetSpeech48k.Length - 256), 256), outHop, 0.3f, 10f);
            double rtf = ((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency) / 1000.0;
            Log($"[PipeDown Linux Check] [10/22] Hybrid Phase Lag={measuredLag} samples | 1s Hybrid RTF={rtf:F4} (AvgStep={proc.TseEngine.AvgStepInferenceMs:F2} ms).");
            if (rtf > 0.95)
            {
                Log($"[PipeDown Linux Check] FAILED: Hybrid RTF={rtf:F4} exceeded 0.95!");
                return 20;
            }

            // 11. DualSpeakerGate exact 0.0f (-inf dB) single-talk clamp + double-talk preservation
            {
                var gate = new DualSpeakerGate();
                float[] buf = new float[256];
                Array.Fill(buf, 0.35f);
                for (int h = 0; h < 10; h++)
                    gate.ProcessHop48k(buf, true, true, 0.05f, 0.75f, 0.32f, 0.36f, -25f, 0.05f);
                if (gate.CurrentStatus != LiveSpeakerStatus.BlockedMuted || buf.Max(MathF.Abs) != 0f)
                    return 9;

                for (int h = 0; h < 20; h++)
                {
                    Array.Fill(buf, 0.25f);
                    gate.ProcessHop48k(buf, true, true, 0.65f, 0.68f, 0.32f, 0.36f, -18f, 0.80f);
                }
                if (gate.CurrentStatus != LiveSpeakerStatus.BothSpeaking || gate.CurrentGainLinear < 0.99f)
                    return 10;
                Log("[PipeDown Linux Check] [11/22] DualSpeakerGate exact -inf dB clamp & double-talk preservation OK.");
            }

            // 12. Click Shaver, Whisper Boost, Scream Tamer, 4-Band Custom EQ
            {
                var shaver = new KeyboardClickShaver();
                float[] clickVoice = new float[2048];
                for (int i = 0; i < clickVoice.Length; i++)
                    clickVoice[i] = 0.16f * MathF.Sin(2.0f * MathF.PI * 220.0f * i / 48000.0f);
                for (int k = 0; k < 24; k++)
                    clickVoice[900 + k] += (k % 2 == 0 ? 0.68f : -0.68f);
                float prePk = clickVoice.Max(MathF.Abs);
                shaver.ProcessInPlace(clickVoice, true);
                float[] drain = new float[KeyboardClickShaver.LookaheadSamples];
                shaver.ProcessInPlace(drain, true);
                if (Math.Max(clickVoice.Max(MathF.Abs), drain.Max(MathF.Abs)) >= prePk * 0.80f)
                    return 11;

                var leveler = new StudioVoiceLeveler();
                float[] whisper = new float[256];
                for (int h = 0; h < 60; h++)
                {
                    for (int i = 0; i < 256; i++) whisper[i] = 0.008f * MathF.Sin(2.0f * MathF.PI * 320.0f * (h * 256 + i) / 48000.0f);
                    leveler.ProcessHop(whisper, true, 0.58f, true, MicrophoneType.Headset, whisperBoost: true, clutchScreamTamer: true);
                }
                float[] scream = new float[256];
                for (int h = 0; h < 20; h++)
                {
                    for (int i = 0; i < 256; i++) scream[i] = 0.98f * MathF.Sin(2.0f * MathF.PI * 3100.0f * (h * 256 + i) / 48000.0f);
                    leveler.ProcessHop(scream, true, 0.58f, true, MicrophoneType.Headset, whisperBoost: false, clutchScreamTamer: true);
                }
                if (whisper.Max(MathF.Abs) < 0.025f || scream.Max(MathF.Abs) > 0.88f)
                    return 12;

                var eqBoost = new StudioVoiceLeveler();
                var eqCut = new StudioVoiceLeveler();
                float[] bBuf = new float[256], cBuf = new float[256];
                for (int h = 0; h < 20; h++)
                {
                    for (int i = 0; i < 256; i++)
                    {
                        float s = 0.06f * MathF.Sin(2.0f * MathF.PI * 135.0f * (h * 256 + i) / 48000.0f);
                        bBuf[i] = s; cBuf[i] = s;
                    }
                    eqBoost.ProcessHop(bBuf, true, 0f, false, MicrophoneType.Headset, false, false, +6.0f, -2.0f, +3.0f, +2.0f, 0.65f);
                    eqCut.ProcessHop(cBuf, true, 0f, false, MicrophoneType.Headset, false, false, -6.0f, 0f, 0f, 0f, 0.45f);
                }
                if (bBuf.Any(float.IsNaN) || bBuf.Max(MathF.Abs) <= cBuf.Max(MathF.Abs) * 2.2f)
                    return 14;

                Log("[PipeDown Linux Check] [12/22] Click Shaver, Whisper Boost, Scream Tamer & 4-Band EQ OK.");
            }

            // 13. Universal Any Voice Mode + Smart Close-Mic Distance Gate + Universal Blocked Voice Clamp
            {
                using var uniProc = new VoiceIsolationProcessor();
                var uSet = new FilterSettings { FilterEnabled = true, UniversalVoiceMode = true, EcoIdleGpuSleep = false, BlockedVoiceEnabled = false };
                uSet.ApplyPreset(IsolationPreset.SelectiveHearing);
                uniProc.UpdateSettings(uSet);

                var nRng = new Random(1337);
                float[] noiseIn = new float[48000];
                for (int i = 0; i < noiseIn.Length; i++) noiseIn[i] = (float)((nRng.NextDouble() * 2.0 - 1.0) * 0.045);
                double outSq = 0; int cnt = 0;
                for (int pos = 0; pos + 256 <= noiseIn.Length; pos += 256)
                {
                    uniProc.Process(noiseIn.AsSpan(pos, 256), outHop, 0.2f, 10f);
                    if (pos >= 16384) { outSq += SimdDsp.SumSquares(outHop); cnt += 256; }
                }
                double atten = 20.0 * Math.Log10((Math.Sqrt(SimdDsp.SumSquares(noiseIn.AsSpan(16384, cnt)) / cnt) + 1e-9) / (Math.Sqrt(outSq / cnt) + 1e-9));
                if (atten < 18.0) return 26;

                float[] closeVoice = SynthesizeVoice48k(1.0, 210.0, 760.0, 2200.0, 0.28f);
                float[] farChatter = SynthesizeVoice48k(1.5, 145.0, 520.0, 1650.0, 0.008f);
                uniProc.UpdateSettings(new FilterSettings
                {
                    FilterEnabled = true, UniversalVoiceMode = true, EcoIdleGpuSleep = false, BlockedVoiceEnabled = false,
                    CloseMicDistanceGate = 0.85f, NeuralVoiceIsolation = 0.88f, VoiceSmoothingAgc = 0f, SilenceCleanup = 0f, OutputGainDb = 0f
                });
                for (int pos = 0; pos + 256 <= closeVoice.Length; pos += 256)
                    uniProc.Process(closeVoice.AsSpan(pos, 256), outHop, 0.2f, 10f);
                float minGain = 1f;
                for (int pos = 0; pos + 256 <= farChatter.Length; pos += 256)
                {
                    uniProc.Process(farChatter.AsSpan(pos, 256), outHop, 0.2f, 10f);
                    if (pos >= 32768) minGain = Math.Min(minGain, uniProc.Telemetry.DistanceGateGainLinear);
                }
                if (-20.0 * Math.Log10(Math.Max(minGain, 1e-4f)) < 10.0) return 27;

                using var blkUni = new VoiceIsolationProcessor();
                blkUni.UpdateSettings(new FilterSettings { FilterEnabled = true, UniversalVoiceMode = true, EcoIdleGpuSleep = false, BlockedVoiceEnabled = true, BlockedVoiceThreshold = 0.36f });
                blkUni.LoadSavedProfiles(new NeuralVoiceEnrollment(), new SpeakerEmbeddingProfile(), blockedEnr.Embedding);
                float minTail = float.MaxValue; bool sawMuted = false;
                for (int pos = 0; pos + 256 <= 192000 && pos + 256 <= blockedDesk48k.Length; pos += 256)
                {
                    blkUni.Process(blockedDesk48k.AsSpan(pos, 256), outHop, 0.2f, 10f);
                    if (pos >= 72000)
                    {
                        minTail = Math.Min(minTail, outHop.Max(MathF.Abs));
                        if (blkUni.Telemetry.SpeakerStatus == LiveSpeakerStatus.BlockedMuted) sawMuted = true;
                    }
                }
                if (!sawMuted || minTail > 1e-6f) return 28;
                Log($"[PipeDown Linux Check] [13/22] Universal Any Voice ({atten:F1} dB), Distance Gate & Blocked Clamp OK.");
            }

            // 14. Universal 10s Eco-Sleep & Instant Pre-Roll Wake
            {
                using var ecoProc = new VoiceIsolationProcessor();
                ecoProc.UpdateSettings(new FilterSettings { FilterEnabled = true, UniversalVoiceMode = true, EcoIdleGpuSleep = true, BlockedVoiceEnabled = false, VoiceSmoothingAgc = 0f });
                float[] quiet = new float[256];
                for (int h = 0; h < 2000; h++) ecoProc.Process(quiet, outHop, 0.2f, 10f);
                bool slept = ecoProc.Telemetry.IsEcoSleeping;
                float wakePk = 0f;
                for (int pos = 0; pos + 256 <= 14400; pos += 256)
                {
                    ecoProc.Process(targetSpeech48k.AsSpan(pos, 256), outHop, 0.2f, 10f);
                    wakePk = Math.Max(wakePk, outHop.Max(MathF.Abs));
                }
                if (!slept || ecoProc.Telemetry.IsEcoSleeping || wakePk <= 0.015f) return 29;
                Log($"[PipeDown Linux Check] [14/22] Universal 10s Eco-Sleep & Pre-Roll Wake OK (WakePeak={wakePk:F3}).");
            }

            // 15. librnnoise.so Dry/Wet Alignment & NaN/Infinity Immunity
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
                float[] wOut = new float[rnLen], dOut = new float[rnLen];
                for (int pos = 0; pos + 256 <= rnLen; pos += 256)
                {
                    rnWet.Process(rnTest.AsSpan(pos, 256), wOut.AsSpan(pos, 256), 1.0f);
                    rnDry.Process(rnTest.AsSpan(pos, 256), dOut.AsSpan(pos, 256), 0.02f);
                }
                int rnStart = (int)(0.42 * 48000), rnCorrLen = (int)(0.46 * 48000), bestLag = 0;
                double bestC = double.NegativeInfinity;
                for (int lag = -720; lag <= 720; lag++)
                {
                    double c = SimdDsp.DotProduct(wOut.AsSpan(rnStart, rnCorrLen), dOut.AsSpan(rnStart + lag, rnCorrLen));
                    if (c > bestC) { bestC = c; bestLag = lag; }
                }

                using var nanProc = new VoiceIsolationProcessor();
                nanProc.UpdateSettings(new FilterSettings { FilterEnabled = true, UniversalVoiceMode = true, EcoIdleGpuSleep = false });
                float[] poison = new float[256];
                poison[10] = float.NaN; poison[50] = float.PositiveInfinity; poison[90] = float.NegativeInfinity;
                nanProc.Process(poison, outHop, 0.2f, 10f);
                bool finite = true;
                for (int i = 0; i < 12; i++)
                {
                    nanProc.Process(targetSpeech48k.AsSpan(i * 256, 256), outHop, 0.2f, 10f);
                    if (outHop.Any(s => !float.IsFinite(s))) finite = false;
                }
                if (Math.Abs(bestLag) > 2 || !finite) return 30;
                Log($"[PipeDown Linux Check] [15/22] librnnoise.so Phase Lag={bestLag} samples & NaN/Inf Immunity OK.");
            }

            // 16. LinuxDiagnosticLogger Rotation, /home/<user> PII Scrubbing & Boot Mic Guard
            {
                string tmpDir = Path.Combine(Path.GetTempPath(), "pd_linux_log_" + Guid.NewGuid().ToString("N")[..8]);
                try
                {
                    string l1 = Path.Combine(tmpDir, "pipedown.log"), l2 = Path.Combine(tmpDir, "pipedown.old.log");
                    LinuxDiagnosticLogger.WriteToPath(l1, l2, 128, "INFO", new string('A', 90));
                    LinuxDiagnosticLogger.WriteToPath(l1, l2, 128, "INFO", new string('B', 90));
                    LinuxDiagnosticLogger.WriteToPath(l1, l2, 128, "INFO", "Final");
                    string scrubbed = LinuxDiagnosticLogger.ScrubPii($"/home/neckbeard/.local/share/PipeDown user={Environment.UserName} host={Environment.MachineName}");
                    if (!File.Exists(l2) || scrubbed.Contains("neckbeard", StringComparison.OrdinalIgnoreCase))
                        return 23;
                }
                finally { try { Directory.Delete(tmpDir, recursive: true); } catch { } }

                var fakeDevs = new List<AudioDeviceInfo>
                {
                    new() { Id = "alsa_input.webcam", Name = "HD Webcam Mic", IsDefault = true }
                };
                var bRes = LinuxAudioDeviceManager.ResolveSavedOrInitialMicrophone(fakeDevs, "alsa_input.old_usb", "HyperX Cloud III", out bool wait1);
                fakeDevs.Add(new AudioDeviceInfo { Id = "alsa_input.new_usb", Name = "HyperX Cloud III" });
                var wRes = LinuxAudioDeviceManager.ResolveSavedOrInitialMicrophone(fakeDevs, "alsa_input.old_usb", "HyperX Cloud III", out bool wait2);
                if (!wait1 || bRes != null || wait2 || wRes?.Id != "alsa_input.new_usb")
                    return 24;
                Log("[PipeDown Linux Check] [16/22] LinuxDiagnosticLogger PII Scrubbing & USB Boot Mic Guard OK.");
            }

            // 17. LinuxHotkeyManager 7-Slot Hold/Release State Machine & Null-Safe Health Check
            {
                using var hk = new LinuxHotkeyManager(enableX11Backend: false);
                var pressed = new List<HotkeyAction>();
                var released = new List<HotkeyAction>();
                hk.HotkeyPressed += a => pressed.Add(a);
                hk.HotkeyReleased += a => released.Add(a);
                hk.ApplyBindings("Ctrl+M", "Prior", "Next", "Ctrl+Shift+P", "Ctrl+Alt+V", "Ctrl+Shift+W", "Ctrl+Shift+U");
                hk.SimulateKeyTransitionForSelfCheck('V', isBreak: false, LinuxHotkeyManager.MOD_CONTROL | LinuxHotkeyManager.MOD_ALT, 1000);
                hk.SimulateKeyTransitionForSelfCheck('V', isBreak: false, LinuxHotkeyManager.MOD_CONTROL | LinuxHotkeyManager.MOD_ALT, 3500);
                hk.SimulateKeyTransitionForSelfCheck('V', isBreak: true, 0, 4000);
                hk.SimulateKeyTransitionForSelfCheck('U', isBreak: false, LinuxHotkeyManager.MOD_CONTROL | LinuxHotkeyManager.MOD_SHIFT, 4200);
                hk.SimulateKeyTransitionForSelfCheck('U', isBreak: true, 0, 4300);

                var nullHealth = LinuxAudioDeviceManager.GetMicEndpointHealth(null, null);
                if (hk.ActiveBindingCount != 7 || pressed.Count != 2 || released.Count != 2 ||
                    pressed[0] != HotkeyAction.ToggleMicMute || pressed[1] != HotkeyAction.ToggleVoiceMode ||
                    nullHealth.IsAvailable)
                    return 31;
                Log("[PipeDown Linux Check] [17/22] Hotkey 7-Slot Hold/Release Lifecycle & Mic Health Null-Safety OK.");
            }

            // 18. Strict CLI argument parser (rejects unknown, missing value, conflicting flags with zero side effects)
            {
                var p1 = Program.ParseCliArgs(["--preset"]);
                var p2 = Program.ParseCliArgs(["--unknown-flag"]);
                var p3 = Program.ParseCliArgs(["--headless", "--toggle-mute"]);
                var p4 = Program.ParseCliArgs(["--preset", "selective"]);
                if (p1.Intent != CliIntent.InvalidArguments ||
                    p2.Intent != CliIntent.InvalidArguments ||
                    p3.Intent != CliIntent.InvalidArguments ||
                    p4.Intent != CliIntent.SendIpcCommand || p4.IpcCommand != "PRESET:selective")
                    return 32;
                Log("[PipeDown Linux Check] [18/22] Strict CLI Argument Parser Validation OK.");
            }

            // 19. Updater numeric sorting (shuffled releases, drafts, beta.2 vs beta.10, stable > beta)
            {
                var shuffled = new[]
                {
                    new LinuxReleaseCandidate { Tag = "v1.3.0-linux-beta.2", IsPrerelease = true, DebDownloadUrl = "https://github.com/houseofbugs/PipeDown/releases/download/v1.3.0-linux-beta.2/p_amd64.deb" },
                    new LinuxReleaseCandidate { Tag = "v1.3.0-linux-beta.10", IsPrerelease = true, DebDownloadUrl = "https://github.com/houseofbugs/PipeDown/releases/download/v1.3.0-linux-beta.10/p_amd64.deb" },
                    new LinuxReleaseCandidate { Tag = "v1.4.0-linux-beta.1", IsDraft = true, IsPrerelease = true, DebDownloadUrl = "https://github.com/houseofbugs/PipeDown/releases/download/v1.4.0-linux-beta.1/p_amd64.deb" },
                    new LinuxReleaseCandidate { Tag = "v2.0.0", IsPrerelease = false, DebDownloadUrl = null, TarballDownloadUrl = null } // Windows-only release
                };
                var resBeta = LinuxUpdater.SelectLatestEligibleRelease(shuffled, "v1.3.0-linux-beta.2", includePrereleases: true);
                if (!resBeta.IsUpdateAvailable || resBeta.LatestTag != "v1.3.0-linux-beta.10")
                    return 33;
                var withStable = shuffled.Append(new LinuxReleaseCandidate { Tag = "v1.3.0", IsPrerelease = false, DebDownloadUrl = "https://github.com/houseofbugs/PipeDown/releases/download/v1.3.0/p_amd64.deb" });
                var resStable = LinuxUpdater.SelectLatestEligibleRelease(withStable, "v1.3.0-linux-beta.10", includePrereleases: true);
                if (!resStable.IsUpdateAvailable || resStable.LatestTag != "v1.3.0")
                    return 33;
                Log("[PipeDown Linux Check] [19/22] Updater Channel Filtering & Numeric Ordering (beta.2 < beta.10 < stable) OK.");
            }

            // 20. Deterministic mic resolver (no fuzzy substring, no duplicate name ambiguity) & exact module row parser
            {
                var wrongList = new[] { new AudioDeviceInfo { Id = "wrong", Name = "USB Mic Pro" } };
                var fuzzyRes = LinuxAudioDeviceManager.ResolveSavedOrInitialMicrophone(wrongList, "gone", "USB Mic", out bool fuzzyWait);
                var dupList = new[]
                {
                    new AudioDeviceInfo { Id = "dup1", Name = "USB Mic" },
                    new AudioDeviceInfo { Id = "dup2", Name = "USB Mic" }
                };
                var dupRes = LinuxAudioDeviceManager.ResolveSavedOrInitialMicrophone(dupList, "gone", "USB Mic", out bool dupWait);
                var hwList = new[]
                {
                    new AudioDeviceInfo { Id = "alsa_new", Name = "USB Mic Renamed", StableHardwareId = "serial:HX-999" }
                };
                var hwRes = LinuxAudioDeviceManager.ResolveSavedOrInitialMicrophone(hwList, "alsa_old", "USB Mic", out bool hwWait, savedHardwareId: "serial:HX-999");

                string modSample =
                    "44\tmodule-loopback\tsource=pipedown_virtual_mic sink=other\n" +
                    "45\tmodule-null-sink\tsink_name=pipedown_virtual_sink_secondary\n" +
                    "46\tmodule-null-sink\tsink_name=pipedown_virtual_sink rate=48000\n" +
                    "47\tmodule-remap-source\tmaster=pipedown_virtual_sink.monitor source_name=pipedown_virtual_mic\n";
                var parsedMods = LinuxAudioDeviceManager.ParseShortModuleRows(modSample);
                bool mod44Bad = parsedMods.Any(m => m.Id == 44 && m.ModuleName == "module-remap-source");
                bool mod45Bad = parsedMods.Any(m => m.Id == 45 && m.Args.TryGetValue("sink_name", out var s) && s == LinuxAudioDeviceManager.VirtualSinkName);
                bool mod46Good = parsedMods.Any(m => m.Id == 46 && m.ModuleName == "module-null-sink" && m.Args.GetValueOrDefault("sink_name") == LinuxAudioDeviceManager.VirtualSinkName);
                bool mod47Good = parsedMods.Any(m => m.Id == 47 && m.ModuleName == "module-remap-source" && m.Args.GetValueOrDefault("source_name") == LinuxAudioDeviceManager.VirtualMicName);

                if (fuzzyRes != null || !fuzzyWait || dupRes != null || !dupWait || hwRes?.Id != "alsa_new" || hwWait ||
                    mod44Bad || mod45Bad || !mod46Good || !mod47Good)
                    return 34;
                Log("[PipeDown Linux Check] [20/22] Deterministic Hardware Mic Resolver & Exact Module Parser OK.");
            }

            // 21. IPC exclusive lock ownership + byte-by-byte fragmented stream framing
            {
                string ipcTestSock = Path.Combine(Path.GetTempPath(), $"pd_ipc_frag_{Guid.NewGuid():N}.sock");
                using var primary = new LinuxIpcService(ipcTestSock);
                var st1 = primary.TryStartServerDetailed(cmd => $"OK:{cmd}");
                using (var secondary = new LinuxIpcService(ipcTestSock))
                {
                    var st2 = secondary.TryStartServerDetailed(_ => "NOPE");
                    if (st1 != IpcStartStatus.Started || st2 != IpcStartStatus.AlreadyOwnedByPrimary)
                        return 35;
                }
                // Secondary disposal MUST NOT delete primary's socket!
                if (!File.Exists(ipcTestSock))
                    return 35;

                // Send "PRESET:SELECTIVE\n" 1 byte at a time across Unix socket stream
                using var client = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
                client.Connect(new System.Net.Sockets.UnixDomainSocketEndPoint(ipcTestSock));
                byte[] cmdBytes = Encoding.UTF8.GetBytes("PRESET:SELECTIVE\n");
                for (int i = 0; i < cmdBytes.Length; i++)
                    client.Send(cmdBytes, i, 1, System.Net.Sockets.SocketFlags.None);
                byte[] rBuf = new byte[256];
                int rn = client.Receive(rBuf);
                string fragReply = Encoding.UTF8.GetString(rBuf, 0, rn).Trim();
                if (fragReply != "OK:PRESET:SELECTIVE")
                    return 35;
                Log("[PipeDown Linux Check] [21/22] IPC Exclusive Lock Ownership & Byte-Fragmented Framing OK.");
            }

            // 22. Non-owner PipeDownController disposal safety & My Voice enrollment guard
            {
                string tmpRt = Path.Combine(Path.GetTempPath(), "pd_nonowner_chk_" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(tmpRt);
                try
                {
                    using var c = new PipeDownController();
                    var modeAttempt = c.TrySetUniversalMode(false);
                    if (modeAttempt.Success)
                        return 36;
                }
                finally { try { Directory.Delete(tmpRt, recursive: true); } catch { } }
                Log("[PipeDown Linux Check] [22/22] Unenrolled My Voice Guard & Non-Owner Disposal Safety OK.");
            }

            Log("[PipeDown Linux Check] ALL 22 CHECKS PASSED!");
            File.WriteAllText(reportPath, log.ToString());
            return 0;
        }
        catch (Exception ex)
        {
            Log($"[PipeDown Linux Check EXCEPTION] {ex}");
            try { File.WriteAllText(reportPath, log.ToString()); } catch { }
            return 1;
        }
    }
}
