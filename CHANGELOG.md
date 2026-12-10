# Changelog

## v1.0.0 — Initial `PipeDown` Release

- **5-Step Apple Onboarding Wizard & 15s Read-Aloud Enrollment:**
  - First-run guided setup wizard (re-runnable anytime from **Settings → System**) walks through virtual mic setup, microphone live level test, 6–15s read-aloud **My Voice** enrollment (with `"Different Prompt"` shuffle & early finish), optional **Blocked Voice** room-distance enrollment (`Skip for Now`), and Discord quick tips.
  - `build_installer.ps1` bundles the Authenticode-verified VB-Audio Virtual Cable package cleanly inside release installers while keeping Git free of proprietary driver binaries; single-UAC setup installs silently and renames endpoints via CoreAudio to **`PipeDown Microphone`** and **`PipeDown Internal Audio (Do Not Select)`**.
- **Apple-Inspired Dark Graphite Appliance (`520×690`):**
  - Built around macOS Sequoia Dark Graphite surfaces (`#111113` canvas, `#1C1C1E` inset grouped cards, hairline dividers), monochrome vector icons, iOS pill switches, and restrained `#30D158` / `#0A84FF` / `#FF453A` / `#FF9F0A` accents.
  - Minimal Home view featuring a **17-bar Live Voice Visualizer**, 3-way segmented presets (**Polite Nod** | **Selective Hearing** | **Full Muzzle**), **Voice Profiles** inset card (**My Voice** & **Blocked Voice**), compact Mic + Monitor + **Test Voice** footer bar, and a sleek **10-Second Voice Check** sheet.
  - Organized in-window 5-tab **Settings** (`Calibration`, `Sound`, `Routing`, `Hotkeys`, `System`).
- **NVIDIA RTX DirectML `FP16` + Dual-Speaker Gate:**
  - Full 27M-parameter **VoxLock v2 `FP16`** streaming target speaker extraction (`enroll_fp16.onnx` + `chunk_fp16.onnx`, `128×6` BSRNN, `HOP=128`) running on DX12 DirectML Tensor Cores (with AVX2 CPU fallback).
  - Dedicated Apache-2.0 **WeSpeaker `CAM++` (`512-dim`)** speaker verification engine with distance-invariant gain normalization for enrolling nearby speakers through your own mic.
  - `16 ms`-lookahead **Dual-Speaker Cosine Similarity Gate** (`5.0 ms` attack -> exact `0.0f` / `-∞ dB` silence clamp, `80.0 ms` release, double-talk preservation + `>7.5 kHz` air ducking) and optional Stage 2 locally compiled **Xiph RNNoise v0.2** denoiser (`Native/rnnoise.dll`).
- **Fail-Safe CoreAudio Routing, Hotkeys & Security:**
  - Atomic `%LOCALAPPDATA%\PipeDown\last_mic_state.json` crash-recovery journal, unhandled-exception/exit hooks, startup recovery, and `IMMNotificationClient` USB/wireless headset hot-plug silence hold + auto-reconnect.
  - Strict single-instance OS mutex (`Local\PipeDown_SingleInstance_Mutex_v1`) with system-tray foreground wakeup.
  - Lazy Win32 Raw Input global hotkeys + bottom Apple Graphite HUD toast, strict `https://download.vb-audio.com/` domain pinning, and fixed `WinVerifyTrust` + `CN=BUREL VINCENT Entrepreneur individuel` Authenticode verification for VB-Cable setup.
