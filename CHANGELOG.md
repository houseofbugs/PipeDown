# Changelog

## v1.3.0 — Universal "Any Voice" Mode (Zero Training), Mini Bar, Push-to-Mute/Talk, Mic Health Auto-Fix, Dark README & Deep QA

- **Universal `"Any Voice · Shared PC"` Mode (Zero Training Required):**
  - Added a 2-way Home switcher between **`Any Voice · Shared PC`** (default on fresh installs — full 48 kHz `DeepFilterNet3` AI noise suppression + `3 ms` click shaver + adaptive **Smart Close-Mic Distance Gate** that fades out quieter distant room chatter/TV) and **`My Voice · Voice Lock`** (existing 6–15s voiceprint isolation). Existing `v1.2.x` users with a recorded voice are migrated automatically to keep `My Voice` active.
  - Added an adaptive middle Home card displaying instant 1-click **Voice Tone** pills (`Natural`, `Warm`, `Crisp`, `Deep`) in `Any Voice` mode while keeping optional **Blocked Voice** (`-∞ dB`) active in both modes.
  - Updated **Onboarding Step 3** (`Who Uses This PC?`) to offer **`Use Any Voice Mode (Shared PC)`** right alongside strict voiceprint recording.
  - Added dynamic `DeepFilterNet3` attenuation & post-filter tuning (`Polite Nod`, `Selective Hearing`, `Full Muzzle`) plus a dedicated **`Close-Mic Distance Gate`** slider in **Settings → Fine-Tune**.
- **Always-On-Top `"Mini Bar"` Mode:**
  - Added a compact `62px`-tall always-on-top bar (title bar toggle + System Tray) featuring a live status pill, 9-bar visualizer, **`Any Voice` / `My Voice`** toggle, **`Mute`**, and **`Whisper`** buttons for second-monitor use.
- **Hold-to-Mute / Hold-to-Talk & Mode Switch Hotkey (`Services/GlobalHotkeyManager.cs`):**
  - Added **`Toggle Mute`**, **`Hold to Mute`**, and **`Hold to Talk`** behaviors in **Settings → Shortcuts** with Raw Input `HotkeyReleased` handling (even if modifiers release first) and a stuck-key watchdog.
  - Added a **`Switch Any Voice ↔ My Voice`** global shortcut and matching System Tray menu entries.
- **Windows Mic Volume & Mute Health Check (`Audio/AudioDeviceManager.cs`, `Audio/WasapiInterop.cs`):**
  - Monitors both your physical mic and `PipeDown Microphone` via `IAudioEndpointVolume`, alerting on muted or low-volume endpoints (`< 45%`) with a 1-click **`Unmute & Fix`** banner on Home and inside **Settings → Devices**.
- **Deep QA Bug Fixes & 17-Check Automated Verification Suite (`App.xaml.cs`):**
  - Fixed a `20 ms` (`960`-sample, 2-frame analysis+synthesis) dry/wet comb-filter alignment bug in `RnNoiseAiFilter` (verified down to `1` sample lag in automated QA).
  - Fixed a bug where `Blocked Voice` could be masked by bypass `presenceRatio = 1.0` in unenrolled / Universal mode.
  - Added `NaN` / `±Infinity` sanitization & subnormal flushing across `SimdDsp.BiquadState` and `VoiceIsolationProcessor`.
  - Added 10s `0% CPU` Eco-Sleep in `Any Voice` mode with instant pre-roll wake, and triggered startup update checks after completing first-run onboarding.
  - Expanded `PipeDown.exe --check` to **17 automated checks** verifying Universal Mode, Close-Mic Distance Gate, unenrolled Blocked Voice `-∞ dB` clamping, Universal Eco-Sleep, `RNNoise` 0-sample dry/wet alignment + NaN immunity, `HotkeyReleased` hold lifecycle, and `GetMicEndpointHealth` interop safety.
- **App-Themed Dark Graphite `README.md`:**
  - Redesigned `README.md` with custom dark-graphite vector artwork (`Assets/readme_hero.svg`, `Assets/readme_pipeline.svg`) matching PipeDown's macOS Sequoia dark UI.

## v1.2.4 — Atomic Clipboard Copy Fix, Troubleshooting Logs UI Polish & Deep Audit Fixes

- **Fixed `OpenClipboard Failed (0x800401D0 / CLIPBRD_E_CANT_OPEN)` (`Services/ClipboardHelper.cs`, `MainWindow.xaml.cs`, `Services/DiagnosticLogger.cs`):**
  - Replaced WPF's two-step `OleSetClipboard` + `OleFlushClipboard` call with an atomic Win32 `OpenClipboard` → `EmptyClipboard` → `SetClipboardData(CF_UNICODETEXT)` retry loop (25 × 25 ms) plus WinForms STA retry fallback so copying diagnostic reports succeeds cleanly even with RDP (`rdpclip.exe`), clipboard history, remote-desktop tools, or clipboard monitors active.
  - Added an automatic fallback that saves the scrubbed report to `%TEMP%\PipeDown_Diagnostic_Report.txt` and opens it in Notepad if another app keeps the Windows clipboard locked, and updated `Send to GitHub ↗` to reflect whether the full report was copied.
- **Redesigned Troubleshooting Logs Card (`MainWindow.xaml`):**
  - Stacked **Settings → System → Troubleshooting Logs** into two clean rows so the description spans full width without squeezing at `480px`–`520px`, with three evenly sized buttons (**`View Log`**, **`Copy Report`**, and **`Send to GitHub ↗`**).
- **Boot-Wait, Routing & Split-Role Playback Safety (`MainWindow.xaml.cs`, `Audio/CoreAudioCrashJournal.cs`, `Services/VbCableInstaller.cs`):**
  - Prevented PipeDown from switching Windows default mic or journaling an unselected webcam into `last_mic_state.json` (and stopped 3.5 s log spam) while waiting for a saved USB/wireless headset to power on at boot.
  - Preserved manual **`Test in App Only (Not Sent to Discord)`** output selection across topology refreshes and the 45 s boot settle window.
  - Preserved split gamer playback roles (e.g., Speakers for games + Headset for chat) during VB-Cable installation by only restoring playback roles actually hijacked by a virtual sink.
- **Recording Guards, Update Concurrency & Portable Path Hardening (`MainWindow.xaml.cs`, `Dsp/VoiceIsolationProcessor.cs`, `Services/GitHubUpdater.cs`):**
  - Added mic-ready checks before voice enrollment and 10-second A/B voice tests, auto-cancelled active recordings if the mic disconnects or is blocked by Windows Privacy, cleared A/B playback highlights when clips finish, and synced the hero status caption with unplugged/error states.
  - Prevented startup and manual update checks from racing, and switched portable updater PowerShell commands to `-LiteralPath` with `[System.IO.Directory]::CreateDirectory` so paths containing `[` or `]` update reliably.
  - Synced header/footer/about version labels dynamically from the assembly version and added an automated `ClipboardHelper` roundtrip test to `PipeDown.exe --check`.

## v1.2.3 — Windows Boot / Autostart Resilience & Local Rolling Diagnostic Log

- **Boot-Resilient Audio Binding & Late-Device Recovery (`MainWindow.xaml.cs`, `Audio/AudioEngine.cs`, `Audio/AudioDeviceManager.cs`):**
  - Persists `PreferredInputDeviceName` alongside `PreferredInputDeviceId` and waits silently for your saved headset/USB microphone during Windows boot instead of falling back to a webcam or motherboard mic and overwriting your preferences.
  - Replaced the old drop-throttle on Windows audio endpoint events with a trailing-edge `250 ms` coalescer plus a `45 s` boot settle supervisor that auto-attaches late-enumerating virtual cables (`PipeDown Internal Audio`), wakes the saved mic on arrival, and re-asserts `PipeDown Microphone` if a USB dongle temporarily steals the default mic during login.
  - Updated `AudioEngine` to retry transient WASAPI startup errors with exponential backoff (logging exact HRESULTs) instead of exiting the audio thread, and enabled startup update checks even when launched hidden via `--autostart`.
- **100% Local Rolling Diagnostic Log & Scrubbed Issue Export (`Services/DiagnosticLogger.cs`, `MainWindow.xaml`, `SECURITY.md`):**
  - Added a lightweight, zero-audio rolling log (`%LOCALAPPDATA%\PipeDown\pipedown.log`, `512 KB` cap + `.old.log` backup) recording startup args, device enumeration, `WASAPI` HRESULTs, hot-plug arrivals, and CoreAudio default-mic switches.
  - Added **Troubleshooting Logs** in **Settings → System** (**`View Log`**, **`Copy Report`**, and **`Send ↗`** to open a pre-filled GitHub Issue) plus **`View Diagnostic Log`** in the system tray menu. Exported reports automatically scrub Windows usernames (`C:\Users\<User>`) and PC names.

## v1.2.2 — Hybrid Crossfade Phase-Lock, 10 ms Power-Saver Pre-Roll, CoreAudio Role Preservation & Win64 Interop Fix

- **48 kHz Hybrid Crossfade Phase-Lock & `Full Muzzle` Strict Lock (`Dsp/VoiceIsolationProcessor.cs`, `Dsp/VoxLockTseEngine.cs`):**
  - Synchronized `VoxLockTseEngine`, `DeepFilterNet3Filter`, and `_dfnAlignRing` framing rings across voice enrollment, filter pause/resume, and preset switches, and isolated bypass `CAM++` decimation so single-talk ↔ double-talk crossfades maintain exact `0`-sample phase alignment with zero comb-filtering.
  - Kept **Full Muzzle** strictly locked onto full-time `100% VoxLock v2 INT8 + RNNoise` even when volume or tone sliders are customized, and updated **Settings → System** to display `INT8 VoxLock + RNNoise` when active.
- **Instant `10 ms` Pre-Roll Wake on `DeepFilterNet3` (`Dsp/DeepFilterNet3Filter.cs`):**
  - Added per-frame `10 ms` energy wake detection and a rolling `10 ms` STFT pre-roll buffer inside `DeepFilterNet3Filter` so the first consonant after 10 seconds of Power Saver silence is never clipped while `VoxLock` collects its `48 ms` chunk.
- **CoreAudio Split-Role Playback Preservation, Headphone Hot-Plug & Windows Startup Sync (`Audio/`, `MainWindow.xaml.cs`):**
  - Preserved split gamer audio setups (e.g., Speakers for games + Headset for Discord chat) by never touching Windows playback defaults unless a playback role is stuck on `PipeDown Internal Audio`, and leaving Windows microphone defaults untouched on exit when **Use PipeDown as Windows Default Mic** is turned off.
  - Updated live headphone monitoring (`Listen` and **Compare Your Voice**) automatically when USB/wireless headphones hot-plug, and synced **Settings → System → Start When Windows Turns On** with the Windows `Run` registry set by the installer.
- **Win64 `PROPVARIANT` Stack Safety & UI / Release Notes Polish (`Audio/WasapiInterop.cs`, `MainWindow.xaml`, `.github/workflows/release.yml`):**
  - Fixed `PropVariant` struct size to the full 24-byte Win64 `PROPVARIANT` layout during CoreAudio property reads, updated Onboarding Step 5 when virtual mic installation is skipped, clarified the bottom-screen shortcut badge description, and preserved inline code backticks in automated GitHub Release notes.

## v1.2.1 — About Page Layout Polish, Documentation & Open-Source License Notices Update

- **About Page Responsive Layout Fix (`MainWindow.xaml`):**
  - Updated the **Settings → About** `PRIVACY & CREDITS` card rows (`Voice Privacy`, `Open-Source Voice AI`, `Virtual Mic Driver`) to two-column responsive grids with right-aligned wrapping so credits never overlap at narrow window widths (`480px`).
- **Third-Party Open-Source Notices & Metadata (`THIRD_PARTY_NOTICES.txt`, `LICENSE`, `PipeDown.csproj`):**
  - Added a dedicated Section `2` in `THIRD_PARTY_NOTICES.txt` for **DeepFilterNet3 v0.5.6** (`Native/df.dll`, `Models/DeepFilterNet3_onnx.tar.gz`) with full MIT License notice and Apache-2.0 cross-reference so sections `1`–`5` match the top summary table 1:1.
  - Aligned assembly `<Authors>` / `<Company>` metadata and copyright headers to `Timothy Hoogland`.
- **Documentation, Templates & Release Notes Cleanup (`README.md`, `SECURITY.md`, `.github/`):**
  - Updated `README.md`, `SECURITY.md`, bug report templates, source diagnostics, and `release.yml` markdown code-fence escaping to match the pure-CPU `48 kHz DeepFilterNet3 + VoxLock v2 INT8 + WeSpeaker CAM++` (`AVX2/FMA`) architecture.

## v1.2.0 — Pure CPU AVX2/VNNI (`VoxLock v2 INT8`), 48 kHz `DeepFilterNet3` Hybrid Engine & Real `Avx2`/`Fma` Multirate DSP

- **Dropped DirectML & Switched to Official Upstream `VoxLock v2 INT8` (`Models/enroll.onnx`, `Models/chunk_int8.onnx`):**
  - Replaced `Microsoft.ML.OnnxRuntime.DirectML` and browser-demo `FP16` weights with plain `Microsoft.ML.OnnxRuntime` + upstream **VoxLock v2 mixed INT8** (INT8 LSTMs + FP32 STFT mask ops, 99.8% FP32 quality) executing on native `MLAS` AVX2 / AVX-VNNI CPU kernels.
  - Eliminates ~80 MB of DirectML bloat, GPU clock wakeups, and DX12/WDDM game contention while keeping 10s Eco Idle CPU Sleep (`0%` CPU when silent).
- **Native 48 kHz `DeepFilterNet3` + `VoxLock INT8` Sample-Aligned Hybrid Engine (`Dsp/DeepFilterNet3Filter.cs`, `Native/df.dll`):**
  - Integrated official MIT/Apache-2.0 **DeepFilterNet3 v0.5.6** (`libDF` static-CRT C-API) for full-bandwidth 48 kHz (24 kHz Nyquist) studio voice clarity during single-talk, with sample-accurate (`<= 1` sample lag) crossfading into `VoxLock v2 INT8` during double-talk or nearby human speech.
  - Added a **48 kHz Studio Voice Clarity (Hybrid)** toggle in **Settings → System** (enabled by default in **Selective Hearing** and **Polite Nod**).
- **Real C# `Avx2` + `Fma` SIMD & Corrected Multirate / Biquad DSP (`Dsp/SimdDsp.cs`, `Dsp/VoxLockTseEngine.cs`):**
  - Removed the broken phase-lagged `_airLpState` high-band bypass completely (zero raw high-band room bleed) and fixed `alignOffset16k = 0`.
  - Replaced the leaky 31-tap per-sample array-shift decimator with a **double-mirrored circular-ring 91-tap Kaiser polyphase FIR** (`fc = 6,850 Hz`, `beta = 6.5`, `>70 dB` stopband attenuation above 8 kHz Nyquist) vectorized with `System.Runtime.Intrinsics.X86.Avx2` + `Fma`.
  - Vectorized WOLA overlap-add, RMS energy, `CAM++` 512-pt radix-2 FFT (`len >= 16`), Mel filterbank, and 512-dim cosine similarity with `Avx2` + `Fma`.
  - Replaced phase-lagged `x - EMA` crossovers in `KeyboardClickShaver` and `StudioVoiceLeveler` with true 2nd-order Butterworth high-pass and constant-peak band-pass RBJ biquads.

## v1.1.6 — Official Inno Setup Installer, Fixed Multi-Res Icon & Seamless Auto-Updater

- **Official Inno Setup 6 Windows Installer (`Installer/PipeDown.iss`):**
  - Replaced the legacy custom `.NET 4` single-file stub and `Uninstall.exe` with a standard **Inno Setup 6** per-user installer (`PipeDown_Setup.exe`) to eliminate Windows Defender custom-dropper false positives, fix disabled checkbox contrast, and render crisp branded welcome/header artwork (`wizard_banner.bmp`, `wizard_small.bmp`).
  - Preserves zero-admin per-user installation (`%LOCALAPPDATA%\Programs\PipeDown`), automatic upgrade migration from v1.1.0–v1.1.5 (removes legacy `Uninstall.exe` and duplicate uninstall entry), optional Desktop shortcut and Windows startup tasks, and built-in standard uninstaller with optional saved-profile cleanup.
- **Seamless Backwards-Compatible Auto-Updater (`Services/GitHubUpdater.cs`):**
  - Translates legacy `--silent-update --target ... --pid ...` calls from existing v1.1.0–v1.1.5 installations into native Inno Setup `/VERYSILENT` updates so existing users update automatically with zero prompts, and updates v1.1.6+ to pass native Inno Setup silent flags directly.
- **Fixed Multi-Resolution Windows Icon (`PipeDown.ico`, `Assets/PipeDown.ico`):**
  - Rebuilt `PipeDown.ico` with uncompressed 32-bit ARGB DIB frames for `16×16`, `32×32`, `48×48`, and `64×64` plus a `256×256` PNG frame, fixing GDI+ / legacy icon corruption.

## v1.1.5 — New Cyber Mute-Drop Gaming Brand Icon

- **Cyber Mute-Drop Waveform Brand Identity ([Assets/PipeDown_Logo.png](Assets/PipeDown_Logo.png), [PipeDown.ico](PipeDown.ico), [Assets/PipeDown.ico](Assets/PipeDown.ico)):**
  - Updated **PipeDown** everywhere with a sharp neon violet-to-cyan gaming equalizer-and-drop badge (`512×512` transparent RGBA PNG + multi-resolution `16×16` / `32×32` / `48×48` / `256×256` Windows `.ico`).
  - Applied consistently across the main title bar, About page, Onboarding Welcome card, Windows taskbar/Alt-Tab icon, Active/Muted System Tray icons, Desktop & Start Menu shortcuts, single-file `PipeDown_Setup.exe` / `Uninstall.exe`, and `README.md`.

## v1.1.4 — Buttery VU Meters, Dynamic-Island Pill Crossfade, Voice Tone Presets & 4-Band Custom EQ

- **Smooth VU Meter Ballistics & Dynamic-Island Status Pill:**
  - Added smooth VU-style attack/release ballistics and syllable micro-hold across **Your Mic**, **Clean Voice**, the 17-bar voice visualizer, and **Settings → Fine-Tune** meters so bars glide smoothly instead of snapping on every syllable.
  - Replaced twitchy per-syllable Home meter text updates with calm ~1-second held states (**`Quiet` / `Picking Up`** on **Your Mic**, and **`Silent` / `Sending` / `Muted`** on **Clean Voice**).
  - Added a ~1.2-second conversation hold and zero-GC ~250 ms color/opacity crossfade on the top-left status pill so active speech states (**`My Voice`**, **`Keeping Only My Voice`**, **`Other Voice Muted`**) stay steady across natural breath pauses and transition smoothly.
- **Voice Tone Presets & Collapsible 4-Band Custom EQ (`Settings → Sound`):**
  - Added 4 one-click **Voice Tone** styles (**`Natural`**, **`Warm Podcast`**, **`Crisp Callouts`**, **`Smooth & Deep`**) plus an inline **`Listen`** headphone toggle right inside **Settings → Sound**.
  - Added a collapsible **`Custom EQ (Advanced)`** drawer with 4 musical vocal bands (`-6 dB` to `+6 dB`: **Warmth** @ `135 Hz`, **Body / Mud** @ `360 Hz`, **Clarity** @ `3.1 kHz`, **Air & Sparkle** @ `8.2 kHz` high-shelf), an adjustable **Soften Sharp 'S' Sounds** De-Esser (`0–100%`), and a 1-click **`Reset Flat`** action (automatically persisted in `settings.json` and `.pipedown` backups).

## v1.1.3 — Plain-English UI Overhaul, Quick Mic Mute, Power Saver Status Pill & About Page

- **Human-First Plain-English Interface:**
  - Rewrote tooltips, button labels, meter readouts, onboarding prompts, settings, and popups across the entire app and installer into clear everyday language without audio-engineering or ML jargon.
  - Simplified Home status badges and level meters (**`Quiet`**, **`Sleeping · Power Saver`**, **`My Voice`**, **`Keeping Only My Voice`**, **`Other Voice Muted`**, **`Mic Muted`**, **`Paused`**) while keeping detailed `%` and `dB` readouts inside **Settings → Fine-Tune**.
  - Updated Settings tabs (**`Fine-Tune` · `Sound` · `Devices` · `Shortcuts` · `System` · `About`**), microphone style options (**`Headset` · `Desk / USB` · `Podcast` · `Laptop`**), and hardware options (**`Graphics Card (Recommended — Fastest)`** vs **`Processor Only (CPU)`**).
- **Quick `Mute Mic` Button & In-Game Shortcuts (Cough / Privacy):**
  - Added a clickless **`Mute Mic`** button on the Home card, System Tray menu, and **Settings → Shortcuts** (clearly distinct from **Pause Filtering**, which passes your normal mic) to silence your outbound mic across Discord and all games at once.
  - Added a **`Toggle Whisper Mode`** shortcut in **Settings → Shortcuts** for late-night fullscreen gaming.
- **Echo-Safe `Listen` Auto-Shutoff & Windows Mic Privacy Guard:**
  - Automatically turns **`Listen`** (headphone self-monitoring) off when hiding/minimizing PipeDown to the tray or after 2 minutes so users never hear unexpected voice echo in-game.
  - Detects when Windows Privacy blocks desktop microphone access (`E_ACCESSDENIED`) and surfaces a 1-click **`Open Privacy`** fix banner (`ms-settings:privacy-microphone`).
- **Live Power Saver Status Pill & Reliability Fix:**
  - Shows **`Sleeping · Power Saver`** directly on the Home status pill when Zero-Watt Eco Idle GPU Sleep engages after 10 seconds of silence, and preserves the silence sleep counter across automatic GPU↔CPU switches during heavy games.
- **About Page:**
  - Added an **About** page accessible via the top-right **`(i)`** button, **Settings → About**, and the System Tray menu with creator link (**[timothyhoogland.com](https://timothyhoogland.com)**), GitHub repository, and open-source credits.

## v1.1.2 — Zero-Watt Eco Idle GPU Sleep, Late-Night Whisper Boost, Clutch Scream Ear-Saver & Click Shaver

- **Zero-Watt "Eco Idle" GPU Sleep (10s):**
  - Automatically pauses DirectML GPU ONNX dispatches after **10 seconds** of continuous room silence (`< -53 dBFS`, or `< -58.5 dBFS` when Whisper Boost is active) so GPUs can drop into their lowest `P8` idle power state (`0W` extra draw) when PipeDown runs 24/7 in the system tray.
  - Maintains a rolling `32 ms` pre-roll buffer that re-primes the STFT overlap window and 6-layer BSRNN LSTM instantaneously on the first syllable with zero clipped consonants (toggleable in **Settings → System**).
- **Late-Night Whisper Boost (1-Click Home & Tray Pill):**
  - Quick **`Whisper`** toggle on the Home footer bar, System Tray menu, and **Settings → Sound** lowers speech detection floors, adds a `+2.8 dB @ 2.65 kHz` whisper articulation presence bell, and smoothly lifts quiet `-42 dBFS` whispers up by up to `+20.5 dB` without pumping background hiss.
- **Clutch Scream Ear-Saver (Dynamic Shout Limiter):**
  - Fast `1.4 ms`-attack / `85 ms`-release `4.5:1` shout rider above `-9.5 dBFS` combined with dynamic `2.4–4.5 kHz` harshness ducking and a `-1.15 dBFS` true-peak soft ceiling so excited callouts never clip or blast teammates' ears (ON by default in **Settings → Sound**).
- **Mechanical Keyboard & Mouse Click Shaver:**
  - Zero-allocation `3.0 ms`-lookahead 2nd-difference transient de-clicker (`KeyboardClickShaver`) surgically shaves sub-4 ms mechanical switch impulses (`> 2.4 kHz`) riding inside active speech while leaving underlying vocal formants untouched (ON by default in **Settings → Sound**).

## v1.1.1 — Multi-Voice Blocklist, Vocal-Range Ensemble, Auto-Calibration, Live Mic Coach & Profile Backup

- **Dynamic Vocal-Range Enrollment Ensemble (`VoxLock v2`):**
  - Fixed multi-phrase enrollment to ensemble `enroll_n` spectral normalization templates across voiced windows and build a 3-second **Dynamic Vocal-Range Mosaic** combining quiet conversational speech, normal talking, and louder projected gaming callouts.
- **Multi-Voice / Multi-Tone Blocklist (`+ Add` up to 4 Slots):**
  - Added multi-slot blocked voice profiles (`ver=2` backward-compatible `blocked_embedding.bin`) evaluated via real-time `max`-cosine matching so **Blocked Voice** can hard-mute both casual talk and loud yelling — or up to 4 different people in the room — without diluting a single centroid vector.
- **Smart Auto-Calibration & Live Mic-Mute Coach:**
  - Automatically computes optimal **My Voice Sensitivity** and **Blocked Voice Threshold** right after enrollment from measured cross-voice similarity margins, plus a 1-click **Auto-Tune** button in **Settings → Calibration**.
  - Live voice level & hardware-mute coaching during the 6–15s enrollment recording immediately alerts if your headset mute switch is on or input is clipping.
- **Idle Automatic Return to DirectML GPU & Instant `CAM++` Startup:**
  - Automatically probes and switches back from `CPU (Auto-Fallback)` to `DirectML GPU (High-Priority Compute)` during quiet mic idle periods once game GPU load clears, and pins `CAM++` directly to `CPU (Async Worker)` for instant startup.
- **System Tray Power Menu, `.pipedown` Backup & Leaner Packages:**
  - Upgraded dark system tray right-click menu with 1-click **Preset modes**, **Blocked Voice Clamp** toggle, dynamic **Microphone** switcher, and **Check for Updates**.
  - Added 1-click **Export / Import Voice Profile Backup (`.pipedown`)** in **Settings → System**, fixed `PreferredInputDeviceId` persistence, froze all 30 FPS UI brushes for zero GC allocations, stripped unused non-English `.NET` satellite folders and `DirectML.Debug.dll`, and added automated tag-triggered GitHub Release CI (`.github/workflows/release.yml`).

## v1.1.0 — Gaming Anti-Stutter Audio Engine & Verified GitHub Auto-Updater

- **Gaming Anti-Stutter Audio Engine (Zero-Chop Under 100% GPU Load):**
  - **Decoupled MMCSS `Pro Audio` WASAPI Thread:** Separated real-time WASAPI I/O (`100 ms` capture buffer, `150 ms` render buffer) from neural DSP inference onto a dedicated worker thread connected by lock-guarded circular float rings with smooth drift trimming and clickless underrun fade recovery. Removed per-10 ms COM endpoint polling in favor of event-driven topology flags.
  - **High-Priority DX12 Async Compute DirectML Queue:** Runs `VoxLock v2 FP16` on a dedicated `D3D12_COMMAND_LIST_TYPE_COMPUTE` (`D3D12_COMMAND_QUEUE_PRIORITY_HIGH`) queue via `OrtSessionOptionsAppendExecutionProviderEx_DML` so heavy 3D game rendering does not starve audio frames, with zero-alloc tensor reuse and `Buffer.Span` state copies.
  - **Smart Gaming Buffer & Automatic GPU→CPU Failover:** Configurable **Gaming Buffer (Anti-Stutter)** toggle (`~85 ms` default vs `~55 ms` Low Latency) plus automatic failover to `CPU (AVX2)` if a game saturates the GPU past real-time budget for ~1.5s, with a one-click **Return to GPU** button in **Settings → System**.
- **SHA-256-Verified GitHub Auto-Updater:**
  - Startup & on-demand update checks strictly pinned to `https://api.github.com/repos/houseofbugs/PipeDown/releases/latest` (toggleable in **Settings → System**).
  - Enforces GitHub HTTPS domain pinning and validates downloads against **`SHA256SUMS.txt`** before restoring the physical mic, running `--silent-update` (or portable ZIP replacement), preserving all voice profiles in `%LOCALAPPDATA%\PipeDown`, and relaunching automatically.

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
