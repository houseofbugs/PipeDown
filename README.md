<p align="center">
  <img src="https://raw.githubusercontent.com/houseofbugs/PipeDown/main/Assets/PipeDown_Logo.png?v=1.1.5" width="160" alt="PipeDown Logo" />
</p>

<h1 align="center">PipeDown</h1>

<p align="center">
  <strong>AI Target Speaker Extraction &amp; Room-Voice Blocker for Windows</strong><br />
  Keep your own voice crystal-clear on Discord and in-game VoIP while blocking nearby human speech.
</p>

<p align="center">
  <a href="https://github.com/houseofbugs/PipeDown/releases/latest">
    <img src="https://img.shields.io/badge/Release-v1.1.5-0A84FF?style=for-the-badge&logo=github" alt="Release v1.1.5" />
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/badge/License-MIT-30D158?style=for-the-badge" alt="MIT License" />
  </a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-1C1C1E?style=for-the-badge&logo=windows" alt="Windows 10/11 x64" />
  <a href="https://github.com/houseofbugs/PipeDown/actions/workflows/build.yml">
    <img src="https://img.shields.io/badge/Build-CI-0A84FF?style=for-the-badge&logo=githubactions" alt="Build CI" />
  </a>
</p>

---

## Download PipeDown v1.1.5

**[Download Latest Release (`v1.1.5`)](https://github.com/houseofbugs/PipeDown/releases/latest)**

| Package | Description |
| :--- | :--- |
| **`PipeDown_Setup.exe`** *(Recommended)* | Self-contained Windows x64 installer with Start Menu / Desktop shortcuts and uninstaller. No `.NET 9` install required. |
| **`PipeDown-Portable-win-x64.zip`** | Portable x64 build — extract anywhere and run `PipeDown.exe`. |
| **`SHA256SUMS.txt`** | SHA-256 verification checksums for both release artifacts. |

---

## Why PipeDown?

Standard noise suppression tools (Discord Krisp, NVIDIA Broadcast, RTX Voice) are trained to separate **speech from non-speech noise** like keyboards, fans, and street traffic. If you share a gaming room, desk, or streaming space with roommates, partners, or family, standard filters treat nearby conversation as valid speech and transmit it straight into your call.

**PipeDown** solves this with a two-stage neural pipeline running locally in real time:
1. **Locks onto your voice (`VoxLock v2 FP16`):** Extracts only your vocal timbre while attenuating other speakers and background room noise.
2. **Optional Blocked-Voice Gate (`WeSpeaker CAM++`):** Enroll a specific person in the room so PipeDown clamps output to digital silence (`-∞ dB`) when only that person is talking, while preserving double-talk when both of you speak at once.

---

## 60-Second Setup

PipeDown launches a **5-step Onboarding Guide** automatically on first run (and can be re-opened anytime from **Settings → System → Start Guide**):

1. **1-Click Virtual Microphone Setup:** Downloads the free Microsoft WHQL-signed **VB-Audio Virtual Cable** directly from `vb-audio.com`, verifies its digital Authenticode signature via Windows `WinVerifyTrust`, installs it silently under a single UAC prompt, and names the devices cleanly (**`PipeDown Microphone`** & **`PipeDown Internal Audio (Do Not Select)`**).
2. **Pick Your Real Microphone:** Select your headset or desktop mic with a live decibel meter.
3. **Read-Aloud My Voice Sample (6–15s):** Read a short prompt aloud (or shuffle prompts anytime) so `VoxLock v2` + `WeSpeaker CAM++` lock onto your voiceprint.
4. **Optional Blocked Voice Sample:** Have someone else in the room speak loudly from their desk so PipeDown can hard-mute their single-talk transients, or click **Skip for Now**.
5. **Ready for Discord & Games:** Windows automatically routes calls through **`PipeDown Microphone`** while PipeDown is running and restores your physical microphone on exit. Turn **OFF** Krisp inside Discord so your voice is not double-processed.

---

## Key Capabilities

- **27M-Parameter `VoxLock v2 FP16` + Gaming Anti-Stutter & Zero-Watt Eco Idle:**
  - Runs on a dedicated **High-Priority DX12 Async Compute DirectML queue** so 100%-load 3D games don't starve voice processing, with WASAPI I/O decoupled onto a Windows MMCSS **`Pro Audio`** thread.
  - **Zero-Watt Power Saver (10s):** Pauses GPU dispatches after 10 seconds of room silence (displaying **`Sleeping · Power Saver`** on the Home status pill) so your GPU drops to deep `P8` idle power (`0%` load) when running 24/7 in the tray, waking instantaneously via a `32 ms` pre-roll buffer with zero clipped first syllables.
  - Includes a toggleable **Smart Gaming Buffer** (`~85 ms` shock-absorber vs `~55 ms` Low-Latency), **Automatic GPU→CPU (AVX2) Failover** on extreme shader spikes, and **automatic idle return to GPU** once game load clears.
- **Gamer Voice Guard & Quick In-Game Controls:**
  - **Quick `Mute Mic` (Cough / Privacy):** Clickless 1-click **`Mute Mic`** button on Home, System Tray, and global in-game shortcut silences your outbound microphone across Discord and every game at once (distinct from **Pause Filtering**).
  - **Late-Night Whisper Boost:** 1-click **`Whisper`** button on the Home footer, System Tray, and global shortcut smoothly lifts quiet `-42 dBFS` late-night whispers up to clear Discord volume (`+20.5 dB` speech-gated lift + `2.65 kHz` articulation boost) without pumping room noise.
  - **Loud Shout Tamer:** Fast `1.4 ms` shout limiter + dynamic `3 kHz` harshness ducking keeps hype callouts clear without blowing out teammates' ears or clipping `0 dBFS`.
  - **Keyboard & Mouse Click Remover:** `3 ms`-lookahead transient de-clicker shaves sharp mechanical switch clacks riding inside your own active speech.
- **Multi-Voice / Multi-Tone Blocklist & Smart Auto-Calibration:**
  - **My Voice (Keep):** Ensembles a dynamic vocal-range mosaic (quiet, normal, and loud callouts) into `VoxLock v2` + `WeSpeaker CAM++` (`512-dim`) with live mic-mute & level coaching during the 6–15s read-aloud recording.
  - **Blocked Voice (Mute — up to 4 slots):** Use **`+ Add`** to arm multiple vocal tones (casual speech + loud yelling) or up to 4 nearby speakers, clamping single-talk interference via a `16 ms`-lookahead half-cosine envelope (`5 ms` attack, `80 ms` release) to pure IEEE `0.0f` silence.
  - **Auto-Tune Calibration & `.pipedown` Backup:** Automatically calculates optimal sensitivity and rejection thresholds from your enrolled profiles (with a 1-click **Auto-Tune** button in **Settings → Calibration**) and exports/imports portable `.pipedown` profile backups in **Settings → System**.
  - **Double-Talk Preservation + `>7.5 kHz` Air Ducking:** Opens seamlessly when both people speak simultaneously while attenuating raw high-frequency room sibilants.
- **SHA-256-Verified GitHub Auto-Updater & System Tray Power Controls:** Checks `api.github.com/repos/houseofbugs/PipeDown/releases/latest` (toggleable in **Settings → System**) and validates `SHA256SUMS.txt` before applying 1-click silent updates, plus full preset/mic/clamp switching right from the dark system tray menu.
- **Plain-English Apple-Inspired Dark Interface, Smooth VU Meters & 4-Band Custom Vocal EQ:**
  - Compact Home window (`520×690`) written in everyday non-technical language with a **17-bar Live Voice Visualizer**, smooth VU-style meter ballistics, ~250 ms crossfading status pill, 3-way segmented presets, **Voices** card, echo-safe **`Listen`** auto-shutoff, and a 10-second **Compare Your Voice** sheet.
  - **Voice Tone Presets & Custom EQ (`Settings → Sound`):** 1-click vocal styles (**`Natural`**, **`Warm Podcast`**, **`Crisp Callouts`**, **`Smooth & Deep`**) plus a collapsible **`Custom EQ (Advanced)`** 4-band vocal equalizer (**Warmth**, **Body / Mud**, **Clarity**, **Air & Sparkle**) + adjustable **De-Esser** and inline **`Listen`** toggle.
  - In-window **Settings** (`Fine-Tune`, `Sound`, `Devices`, `Shortcuts`, `System`, `About`) with live voice-matching bars, microphone style presets (`Headset`, `Desk / USB`, `Podcast`, `Laptop`), global Raw Input pass-through shortcuts, and 1-click Windows Microphone Privacy fix detection.
- **CoreAudio Crash-Recovery Journal & Hot-Plug Resilience:**
  - Atomically journals your real microphone in `%LOCALAPPDATA%\PipeDown\last_mic_state.json` before switching defaults to `PipeDown Microphone`, restoring automatically on clean exit, unhandled faults, or next launch.
  - `IMMNotificationClient` hot-plug supervisor holds pure silence if a USB or wireless headset disconnects/sleeps and reconnects automatically.
- **On-Demand Verified Virtual Driver:** No proprietary third-party virtual driver binaries are bundled in the repository or public releases. When missing, Step 1 downloads the official package strictly over HTTPS from `https://download.vb-audio.com/` only on explicit click and verifies both `WinVerifyTrust` and VB-Audio's publisher certificate before UAC elevation.

---

## Isolation Presets

| Preset | Engine Pipeline | Use Case |
| :--- | :--- | :--- |
| **Polite Nod** | `68%` `VoxLock v2 FP16` + Dual-Speaker Blocked Clamp | Light suppression, warm natural vocal tone |
| **Selective Hearing** *(Default)* | `88%` `VoxLock v2 FP16` + Dual-Speaker Blocked Clamp | Balanced vocal clarity and crisp nearby voice rejection |
| **Full Muzzle** | `100%` `VoxLock v2 FP16` + `Xiph RNNoise v0.2` + Hard Clamp | Maximum isolation and aggressive background silence clamping |

---

## System Requirements

- **OS:** Windows 10 or Windows 11 (64-bit / `x64`)
- **GPU (Recommended):** DirectX 12 GPU (NVIDIA RTX / AMD Radeon / Intel Arc) for DirectML `FP16` Tensor Core acceleration; automatic AVX2 CPU fallback if unavailable
- **Runtime:** None required for release binaries (`PipeDown_Setup.exe` and `PipeDown-Portable-win-x64.zip` are self-contained); `.NET 9 SDK` only if building from source

---

## Windows SmartScreen Notice

`PipeDown_Setup.exe` and `PipeDown.exe` are currently **unsigned** open-source builds, so Windows Defender SmartScreen may display *"Windows protected your PC"* on first launch.

To verify and run safely:
1. Verify your download against **`SHA256SUMS.txt`** from the release page:
   ```powershell
   Get-FileHash .\PipeDown_Setup.exe -Algorithm SHA256
   ```
2. On the SmartScreen prompt, click **More info** → **Run anyway**, or compile directly from source below.

---

## Privacy & Security

- **100% Local Processing:** All audio capture, speaker embeddings, and `VoxLock v2` neural inference run strictly on your PC. Zero microphone audio or voiceprints ever leave your machine.
- **Zero Telemetry:** No analytics, telemetry, or crash uploads. You can disable automatic GitHub Releases update checks anytime under **Settings → System → Check for Updates Automatically**.
- **SHA-256 & Authenticode Verified Downloads:** In-app updates strictly pin GitHub HTTPS hosts and validate `SHA256SUMS.txt` digests before running. Virtual cable installation only runs on explicit user click, enforces HTTPS pinning to `download.vb-audio.com`, and checks `WinVerifyTrust` Authenticode + VB-Audio publisher identity prior to elevation. See [SECURITY.md](SECURITY.md) for details.

---

## FAQ

- **What should I change in Discord or OBS?**
  Select **`PipeDown Microphone`** (or `Default` while PipeDown is active) as your Input Device, and turn **OFF** Discord's built-in **Krisp** noise suppression and Automatic Gain Control so your voice isn't double-filtered.
- **Is the virtual microphone safe with kernel anti-cheats (Vanguard, EAC, BattlEye)?**
  Yes. PipeDown uses the Microsoft WHQL-signed **VB-Audio Virtual Cable** driver rather than unsigned open-source test-signing drivers, so Secure Boot stays enabled and anti-cheats remain happy.
- **What happens if my headset unplugs or goes to sleep?**
  PipeDown detects device state changes via `IMMNotificationClient`, outputs pure silence while waiting, and automatically rebinds when your mic wakes up — while preserving your CoreAudio restore journal in `%LOCALAPPDATA%\PipeDown\last_mic_state.json`.
- **Do I need an NVIDIA GPU?**
  No, though an NVIDIA RTX (or DX12) GPU keeps `VoxLock v2 FP16` under ~0.5% GPU load. PipeDown includes an automatic AVX2 CPU fallback selectable in **Settings → System**.

---

## Building from Source

Requires **.NET 9 SDK** on Windows x64:

```powershell
# Restore & build Release x64 with warnings as errors
dotnet build .\PipeDown.csproj -c Release -warnaserror

# Run built-in DirectML + Dual-Speaker Gate self-check
Start-Process -FilePath .\bin\Release\net9.0-windows\win-x64\PipeDown.exe -ArgumentList "--check" -Wait -PassThru

# Build public Portable ZIP, PipeDown_Setup.exe, and SHA256SUMS.txt into dist/
powershell -ExecutionPolicy Bypass -File .\Installer\build_installer.ps1
```

Outputs in `dist/`:
- `dist/PipeDown_Setup.exe` — Single-file self-contained Windows x64 installer
- `dist/PipeDown-Portable-win-x64.zip` — Self-contained portable release archive
- `dist/SHA256SUMS.txt` — SHA-256 verification checksums

---

## License & Credits

Created by **[Timothy Hoogland](https://timothyhoogland.com)** and released under the [MIT License](LICENSE). Powered by [VoxLock](https://github.com/arbazsiddiqui/voxlock), [WeSpeaker](https://github.com/wenet-e2e/wespeaker), [Xiph RNNoise](https://github.com/xiph/rnnoise), [ONNX Runtime DirectML](https://github.com/microsoft/onnxruntime), and [VB-Audio Virtual Cable](https://vb-audio.com/Cable/). See [CREDITS.md](CREDITS.md) and [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt).
