<p align="center">
  <img src="https://raw.githubusercontent.com/houseofbugs/PipeDown/v1.2.3/Assets/PipeDown_Logo.png" width="160" alt="PipeDown Logo" />
</p>

<h1 align="center">PipeDown</h1>

<p align="center">
  <strong>AI Target Speaker Extraction &amp; Room-Voice Blocker for Windows</strong><br />
  Keep your own voice crystal-clear on Discord and in-game VoIP while blocking nearby human speech.
</p>

<p align="center">
  <a href="https://github.com/houseofbugs/PipeDown/releases/latest">
    <img src="https://img.shields.io/badge/Release-v1.2.3-0A84FF?style=for-the-badge&logo=github" alt="Release v1.2.3" />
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

## Download PipeDown v1.2.3

**[Download Latest Release (`v1.2.3`)](https://github.com/houseofbugs/PipeDown/releases/latest)**

| Package | Description |
| :--- | :--- |
| **`PipeDown_Setup.exe`** *(Recommended)* | Self-contained Windows x64 installer with Start Menu / Desktop shortcuts and uninstaller. No `.NET 9` install required. |
| **`PipeDown-Portable-win-x64.zip`** | Portable x64 build — extract anywhere and run `PipeDown.exe`. |
| **`SHA256SUMS.txt`** | SHA-256 verification checksums for both release artifacts. |

---

## Why PipeDown?

Standard noise suppression tools (Discord Krisp, NVIDIA Broadcast, RTX Voice) are trained to separate **speech from non-speech noise** like keyboards, fans, and street traffic. If you share a gaming room, desk, or streaming space with roommates, partners, or family, standard filters treat nearby conversation as valid speech and transmit it straight into your call.

**PipeDown** solves this with a hybrid 48 kHz neural pipeline running 100% locally on your CPU (zero GPU contention in games):
1. **48 kHz Studio Single-Talk (`DeepFilterNet3`):** When you speak alone, native 48 kHz DeepFilterNet3 preserves full 24 kHz Nyquist studio mic clarity while stripping fans, AC, hiss, and desk noise.
2. **Sample-Aligned Double-Talk Voice Lock (`VoxLock v2 INT8` + 91-Tap AVX2 Kaiser):** The instant another human voice speaks nearby, PipeDown crossfades seamlessly (`<= 1` sample phase alignment) into `VoxLock v2 INT8` (`MLAS` AVX2/VNNI) through a 91-tap AVX2/FMA Kaiser polyphase resampler (`>70 dB` stopband rejection, zero high-band room bleed).
3. **Optional Blocked-Voice Gate (`WeSpeaker CAM++`):** Enroll a specific person in the room so PipeDown clamps output to digital silence (`-∞ dB`) when only that person is talking, while preserving double-talk when both of you speak at once.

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

- **Zero-GPU Pure CPU Architecture (`VoxLock v2 INT8` + `48 kHz DeepFilterNet3` Hybrid + Real `AVX2/FMA`):**
  - Runs 100% on your CPU using upstream **`VoxLock v2 INT8`** (`chunk_int8.onnx`, mixed INT8 LSTMs + FP32 STFT mask ops on ONNX Runtime `MLAS` AVX2/VNNI) paired with native **48 kHz `DeepFilterNet3`** (`df.dll`), eliminating all DirectML GPU contention, WDDM scheduling jitter, and ~80 MB of DirectML bloat.
  - Real C# **`Avx2` + `Fma`** hardware intrinsics accelerate the double-mirrored circular-buffer **91-tap Kaiser polyphase resampler** (`>70 dB` stopband at 8 kHz), WOLA overlap-add, RMS energy, and `CAM++` 512-pt FFT / Mel / cosine similarity loops.
  - **Power Saver When Quiet (10s):** Pauses neural inference after 10 seconds of room silence (`0%` CPU load, zero busy-spin threads), waking instantaneously via a `48 ms` pre-roll buffer with zero clipped first syllables.
  - Includes toggleable **Smooth Audio in Heavy Games** (`60 ms` anti-stutter cushion vs `32 ms` low-latency) and **48 kHz Studio Voice Clarity (Hybrid)** modes in **Settings → System**.
- **Gamer Voice Guard & Quick In-Game Controls:**
  - **Quick `Mute Mic` (Cough / Privacy):** Clickless 1-click **`Mute Mic`** button on Home, System Tray, and global in-game shortcut silences your outbound microphone across Discord and every game at once (distinct from **Pause Filtering**).
  - **Late-Night Whisper Boost:** 1-click **`Whisper`** button on the Home footer, System Tray, and global shortcut smoothly lifts quiet `-42 dBFS` late-night whispers up to clear Discord volume (`+20.5 dB` speech-gated lift + `2.65 kHz` articulation boost) without pumping room noise.
  - **Loud Shout Tamer:** Fast `1.4 ms` shout limiter + dynamic `3 kHz` harshness ducking keeps hype callouts clear without blowing out teammates' ears or clipping `0 dBFS`.
  - **Keyboard & Mouse Click Remover:** `3 ms`-lookahead transient de-clicker shaves sharp mechanical switch clacks riding inside your own active speech.
- **Multi-Voice / Multi-Tone Blocklist & Smart Auto-Calibration:**
  - **My Voice (Keep):** Ensembles a dynamic vocal-range mosaic (quiet, normal, and loud callouts) into `VoxLock v2` + `WeSpeaker CAM++` (`512-dim`) with live mic-mute & level coaching during the 6–15s read-aloud recording.
  - **Blocked Voice (Mute — up to 4 slots):** Use **`+ Add`** to arm multiple vocal tones (casual speech + loud yelling) or up to 4 nearby speakers, clamping single-talk interference via a `16 ms`-lookahead half-cosine envelope (`5 ms` attack, `80 ms` release) to pure IEEE `0.0f` silence.
  - **Auto-Tune Calibration & `.pipedown` Backup:** Automatically calculates optimal sensitivity and rejection thresholds from your enrolled profiles (with a 1-click **Auto-Tune** button in **Settings → Fine-Tune**) and exports/imports portable `.pipedown` profile backups in **Settings → System**.
  - **Double-Talk Preservation & Sample-Aligned Crossfade:** Keeps full 48 kHz `DeepFilterNet3` clarity during single-talk and smoothly crossfades (`<= 1` sample aligned) to `VoxLock v2 INT8` during double-talk with zero unfiltered high-band room bleed.
- **SHA-256-Verified GitHub Auto-Updater & System Tray Power Controls:** Checks `api.github.com/repos/houseofbugs/PipeDown/releases/latest` (toggleable in **Settings → System**) and validates `SHA256SUMS.txt` before applying 1-click silent updates, plus full preset/mic/clamp switching right from the dark system tray menu.
- **Plain-English Apple-Inspired Dark Interface, Smooth VU Meters & 4-Band Custom Vocal EQ:**
  - Compact Home window (`520×690`) written in everyday non-technical language with a **17-bar Live Voice Visualizer**, smooth VU-style meter ballistics, ~250 ms crossfading status pill, 3-way segmented presets, **Voices** card, echo-safe **`Listen`** auto-shutoff, and a 10-second **Compare Your Voice** (`Test`) sheet.
  - **Voice Tone Presets & Custom EQ (`Settings → Sound`):** 1-click vocal styles (**`Natural`**, **`Warm Podcast`**, **`Crisp Callouts`**, **`Smooth & Deep`**) plus a collapsible **`Custom EQ (Advanced)`** 4-band vocal equalizer (**Warmth**, **Body / Mud**, **Clarity**, **Air & Sparkle**) + adjustable **De-Esser** and inline **`Listen`** toggle.
  - In-window **Settings** (`Fine-Tune`, `Sound`, `Devices`, `Shortcuts`, `System`, `About`) with live voice-matching bars, microphone style presets (`Headset`, `Desk / USB`, `Podcast`, `Laptop`), global Raw Input pass-through shortcuts, and 1-click Windows Microphone Privacy fix detection.
- **CoreAudio Crash-Recovery Journal, Boot Resilience & Local Diagnostic Logs:**
  - Atomically journals your real microphone in `%LOCALAPPDATA%\PipeDown\last_mic_state.json` before switching defaults to `PipeDown Microphone`, restoring automatically on clean exit, unhandled faults, or next launch.
  - Boot-resilient startup waits silently for your saved headset/USB mic and late-loading virtual cable without hijacking unrelated mics, retries transient WASAPI startup errors automatically, and re-asserts `PipeDown Microphone` during the 45-second boot settle window when enabled.
  - Writes a 100% local, zero-audio rolling diagnostic log (`%LOCALAPPDATA%\PipeDown\pipedown.log`, 512 KB cap) with **View Log**, **Copy Report**, and pre-filled **Send ↗** GitHub Issue actions in **Settings → System** (automatically scrubbing Windows usernames and PC names).
- **On-Demand Verified Virtual Driver:** No proprietary third-party virtual driver binaries are bundled in the repository or public releases. When missing, Step 1 downloads the official package strictly over HTTPS from `https://download.vb-audio.com/` only on explicit click and verifies both `WinVerifyTrust` and VB-Audio's publisher certificate before UAC elevation.

---

## Isolation Presets

| Preset | Engine Pipeline | Use Case |
| :--- | :--- | :--- |
| **Polite Nod** | 48 kHz `DeepFilterNet3` Hybrid + `68%` `VoxLock v2 INT8` + Dual-Speaker Clamp | Full 48 kHz vocal tone with light crosstalk isolation |
| **Selective Hearing** *(Default)* | 48 kHz `DeepFilterNet3` Hybrid + `88%` `VoxLock v2 INT8` + Dual-Speaker Clamp | Full 48 kHz studio voice solo + crisp nearby voice rejection |
| **Full Muzzle** | `100%` `VoxLock v2 INT8` + `Xiph RNNoise v0.2` + Hard Clamp | Maximum strict target-only isolation and aggressive silence clamping |

---

## System Requirements

- **OS:** Windows 10 or Windows 11 (64-bit / `x64`)
- **CPU:** Modern x64 processor with AVX2 + FMA (zero GPU required — leaves 100% of your GPU free for games)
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

- **100% Local Processing:** All audio capture, speaker embeddings, and local neural inference (`DeepFilterNet3`, `VoxLock v2 INT8`, `WeSpeaker CAM++`, and `Xiph RNNoise`) run strictly on your PC. Zero microphone audio or voiceprints ever leave your machine.
- **Zero Telemetry:** No analytics, telemetry, or automatic background uploads. Local rolling diagnostics (`%LOCALAPPDATA%\PipeDown\pipedown.log`, 512 KB cap, zero audio data) stay strictly on disk unless you explicitly click **Copy Report** or **Send ↗** (which scrubs Windows usernames and PC names). You can disable automatic GitHub Releases update checks anytime under **Settings → System → Check for Updates Automatically**.
- **SHA-256 & Authenticode Verified Downloads:** In-app updates strictly pin GitHub HTTPS hosts and validate `SHA256SUMS.txt` digests before running. Virtual cable installation only runs on explicit user click, enforces HTTPS pinning to `download.vb-audio.com`, and checks `WinVerifyTrust` Authenticode + VB-Audio publisher identity prior to elevation. See [SECURITY.md](SECURITY.md) for details.

---

## FAQ

- **What should I change in Discord or OBS?**
  Select **`PipeDown Microphone`** (or `Default` while PipeDown is active) as your Input Device, and turn **OFF** Discord's built-in **Krisp** noise suppression and Automatic Gain Control so your voice isn't double-filtered.
- **Is the virtual microphone safe with kernel anti-cheats (Vanguard, EAC, BattlEye)?**
  Yes. PipeDown uses the Microsoft WHQL-signed **VB-Audio Virtual Cable** driver rather than unsigned open-source test-signing drivers, so Secure Boot stays enabled and anti-cheats remain happy.
- **What happens if my headset unplugs or goes to sleep?**
  PipeDown detects device state changes via `IMMNotificationClient`, outputs pure silence while waiting, and automatically rebinds when your mic wakes up — while preserving your CoreAudio restore journal in `%LOCALAPPDATA%\PipeDown\last_mic_state.json`.
- **Do I need a dedicated GPU?**
  No! PipeDown runs 100% on your CPU using ONNX Runtime `MLAS` AVX2/VNNI (`VoxLock v2 INT8`) + native 48 kHz `DeepFilterNet3` + C# `Avx2`/`Fma` DSP — leaving 100% of your graphics card free for games with zero GPU power wakeups.

---

## Building from Source

Requires **.NET 9 SDK** on Windows x64:

```powershell
# Restore & build Release x64 with warnings as errors
dotnet build .\PipeDown.csproj -c Release -warnaserror

# Run built-in AVX2/FMA + DeepFilterNet3 + VoxLock INT8 + Dual-Speaker Gate self-check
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

Created by **[Timothy Hoogland](https://timothyhoogland.com)** and released under the [MIT License](LICENSE). Powered by [VoxLock](https://github.com/arbazsiddiqui/voxlock), [DeepFilterNet3](https://github.com/Rikorose/DeepFilterNet), [WeSpeaker](https://github.com/wenet-e2e/wespeaker), [Xiph RNNoise](https://github.com/xiph/rnnoise), [ONNX Runtime](https://github.com/microsoft/onnxruntime), and [VB-Audio Virtual Cable](https://vb-audio.com/Cable/). See [CREDITS.md](CREDITS.md) and [THIRD_PARTY_NOTICES.txt](THIRD_PARTY_NOTICES.txt).
