<div align="center">
  <img src="Assets/readme_hero.svg" width="920" alt="PipeDown v1.3.0 — 48 kHz AI Voice Filter & Room-Voice Blocker" />

  <br />

  <a href="https://github.com/houseofbugs/PipeDown/releases/latest">
    <img src="https://img.shields.io/badge/Download-v1.3.0-0A84FF?style=for-the-badge&labelColor=1C1C1E&logo=windows11&logoColor=white" alt="Download v1.3.0" />
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/badge/License-MIT-30D158?style=for-the-badge&labelColor=1C1C1E" alt="MIT License" />
  </a>
  <img src="https://img.shields.io/badge/Audio-48%20kHz%20Hybrid-64D2FF?style=for-the-badge&labelColor=1C1C1E" alt="48 kHz Hybrid Audio" />
  <img src="https://img.shields.io/badge/GPU%20Load-0%25%20(CPU%20AVX2)-30D158?style=for-the-badge&labelColor=1C1C1E" alt="Zero GPU Load" />
  <a href="https://github.com/houseofbugs/PipeDown/actions/workflows/build.yml">
    <img src="https://img.shields.io/badge/CI-Windows%20x64-0A84FF?style=for-the-badge&labelColor=1C1C1E&logo=githubactions&logoColor=white" alt="Build CI" />
  </a>

  <p>
    <strong>Shared-PC ready out of the box · Zero GPU stutter · 100% local &amp; private</strong><br />
    <a href="https://github.com/houseofbugs/PipeDown/releases/latest">Download Latest</a> ·
    <a href="#two-modes-one-switch">Two Modes</a> ·
    <a href="#60-second-setup">Setup</a> ·
    <a href="#everything-inside">Features</a> ·
    <a href="#building-from-source">Build</a>
  </p>
</div>

---

## Download `v1.3.0`

| Package | What You Get |
| :--- | :--- |
| **[`PipeDown_Setup.exe`](https://github.com/houseofbugs/PipeDown/releases/latest)** *(Recommended)* | Self-contained Windows 10/11 x64 installer with shortcuts, silent auto-updater, and uninstaller. No `.NET 9` install needed. |
| **[`PipeDown-Portable-win-x64.zip`](https://github.com/houseofbugs/PipeDown/releases/latest)** | Extract anywhere and run `PipeDown.exe` — great for portable setups or USB drives. |
| **[`SHA256SUMS.txt`](https://github.com/houseofbugs/PipeDown/releases/latest)** | SHA-256 verification checksums for both release downloads. |

---

## Two Modes, One Switch

<div align="center">
  <img src="Assets/readme_pipeline.svg" width="920" alt="PipeDown Dual Mode Architecture" />
</div>

<br />

| | **`Any Voice · Shared PC`** *(Default)* | **`My Voice · Voice Lock`** |
| :--- | :--- | :--- |
| **Voice Training** | **None** — works the second you open the app | Quick **6–15s** read-aloud sample |
| **Best For** | Shared PCs, guests, fans, keyboards, TV in the room | Shared gaming rooms where someone talks right next to you |
| **AI Engine** | Native **48 kHz `DeepFilterNet3`** + `3 ms` Click Shaver + **Smart Close-Mic Distance Gate** | Sample-aligned **48 kHz `DeepFilterNet3`** ⇄ **91-tap AVX2 Kaiser + `VoxLock v2 INT8`** |
| **Home Card** | Instant **1-click Voice Tone** pills (`Natural`, `Warm`, `Crisp`, `Deep`) | **`My Voice`** enrollment card + live voice match tuning |
| **Blocked Voice Gate** | Optional — still clamps an enrolled room speaker to **`-∞ dB`** | Optional — up to **4 blocked voice slots** with double-talk preservation |
| **10s Power Saver** | Yes — drops idle CPU to **`~0%`** when quiet | Yes — wakes seamlessly via `48 ms` pre-roll buffer |

Flip between modes anytime from the **Home switch**, **Mini Bar**, **System Tray**, or a **global in-game shortcut** (`Settings → Shortcuts`).

---

## Everything Inside

<table>
  <tr>
    <td width="50%" valign="top">
      <h3>Always-On-Top Mini Bar</h3>
      <p>Click the compact bar button in the title bar (or tray menu) to shrink PipeDown into a sleek <code>62px</code> always-on-top status bar with a live 9-bar visualizer, <strong>Mode</strong>, <strong>Mute</strong>, and <strong>Whisper</strong> buttons — perfect for a second monitor.</p>
    </td>
    <td width="50%" valign="top">
      <h3>Push-to-Mute &amp; Push-to-Talk</h3>
      <p>Choose <strong>Toggle Mute</strong>, <strong>Hold to Mute</strong> (cough/privacy hold), or <strong>Hold to Talk</strong> in <code>Settings → Shortcuts</code>. Powered by non-blocking Win32 Raw Input with a stuck-key watchdog and bottom-screen HUD toast.</p>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <h3>Windows Mic Health Auto-Fix</h3>
      <p>Detects when Windows quietly mutes your real microphone or <code>PipeDown Microphone</code> — or drops input volume below 45% — and displays a 1-click <strong>Unmute &amp; Fix</strong> banner right on Home and in <code>Settings → Devices</code>.</p>
    </td>
    <td width="50%" valign="top">
      <h3>Gamer Voice Guards</h3>
      <p>Includes <strong>Late-Night Whisper Boost</strong> (<code>+20.5 dB</code> lift), <strong>Loud Shout Tamer</strong> (<code>1.4 ms</code> limiter + <code>3.35 kHz</code> harshness ducking), and a <strong>3 ms Mechanical Keyboard &amp; Mouse Click Remover</strong>.</p>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <h3>Voice Tone &amp; 4-Band Studio EQ</h3>
      <p>Pick <strong>Natural</strong>, <strong>Warm</strong>, <strong>Crisp</strong>, or <strong>Deep</strong> straight from Home in <em>Any Voice</em> mode, or open <code>Custom EQ (Advanced)</code> in <code>Settings → Sound</code> for <strong>Warmth</strong>, <strong>Body/Mud</strong>, <strong>Clarity</strong>, <strong>Air</strong>, and an adjustable <strong>De-Esser</strong>.</p>
    </td>
    <td width="50%" valign="top">
      <h3>Crash-Safe CoreAudio &amp; Logs</h3>
      <p>Atomically journals your real microphone before switching Windows defaults, preserves split Speakers + Headset playback roles, waits silently for USB headsets on boot, and keeps a 100% local zero-audio rolling log with PII-scrubbed report export.</p>
    </td>
  </tr>
</table>

---

## Presets

| Preset | `Any Voice` Mode | `My Voice` Mode |
| :--- | :--- | :--- |
| **Polite Nod** | Gentle 48 kHz filtering + light Close-Mic Distance Gate (`25%`) | 48 kHz `DeepFilterNet3` Hybrid + `68%` `VoxLock v2 INT8` |
| **Selective Hearing** *(Default)* | Balanced 48 kHz filtering + Close-Mic Distance Gate (`55%`) | 48 kHz `DeepFilterNet3` Hybrid + `88%` `VoxLock v2 INT8` |
| **Full Muzzle** | Strong 48 kHz `DeepFilterNet3` (`65 dB` cap) + **`RNNoise`** + tight Distance Gate (`85%`) | Strict `100%` `VoxLock v2 INT8` + phase-aligned **`RNNoise`** + Hard Clamp |

---

## 60-Second Setup

1. **Install PipeDown Microphone:** Step 1 downloads the free WHQL-signed **VB-Audio Virtual Cable** strictly over HTTPS from `download.vb-audio.com`, verifies its Authenticode signature via Windows `WinVerifyTrust`, installs silently under one UAC prompt, and labels it cleanly as **`PipeDown Microphone`**.
2. **Pick Your Real Mic:** Select your headset or desk mic with a live level check.
3. **Choose Your Mode:** Click **`Use Any Voice Mode`** for zero-training shared-PC filtering, or record a **6–15s** sample for strict **`My Voice`** lock.
4. **Optional Blocked Voice:** Record a nearby speaker so PipeDown clamps them to **`-∞ dB`** when you aren't talking — or skip for now.
5. **Discord Tip:** Select **`PipeDown Microphone`** (or Default) in Discord and turn **OFF** Krisp noise suppression so your voice isn't filtered twice.

---

## Privacy, Security & SmartScreen

- **100% Local Processing:** Audio buffers, neural inference (`DeepFilterNet3`, `VoxLock v2 INT8`, `WeSpeaker CAM++`, `Xiph RNNoise`), and enrolled profiles never leave your PC.
- **Zero Telemetry:** No analytics or background uploads. Rolling logs (`%LOCALAPPDATA%\PipeDown\pipedown.log`, 512 KB cap, zero audio) stay on disk unless you click **Copy Report** or **Send to GitHub ↗** (which scrubs Windows usernames and PC names, with atomic Win32 clipboard copy + Notepad fallback).
- **Verified Auto-Updater:** Checks `https://api.github.com/repos/houseofbugs/PipeDown/releases/latest` (toggleable in `Settings → System`) and verifies `SHA256SUMS.txt` before applying updates.
- **SmartScreen Notice:** Builds are unsigned open-source binaries. If Windows shows *"Windows protected your PC"*, verify your download hash and click **More info** → **Run anyway**:
  ```powershell
  Get-FileHash .\PipeDown_Setup.exe -Algorithm SHA256
  ```
See [SECURITY.md](SECURITY.md) for full details.

---

## FAQ

<details>
  <summary><strong>Does PipeDown require a dedicated GPU?</strong></summary>
  <p>No. Everything runs 100% on your CPU using ONNX Runtime <code>MLAS</code> AVX2/VNNI (<code>VoxLock v2 INT8</code>), native 48 kHz <code>DeepFilterNet3</code>, and C# <code>Avx2</code>/<code>Fma</code> intrinsics — leaving 100% of your GPU free for games.</p>
</details>

<details>
  <summary><strong>Do I have to train a voice on a shared or guest PC?</strong></summary>
  <p>No! New installs default straight to <strong>Any Voice · Shared PC</strong> mode, which strips fans, keyboards, clicks, and quieter room chatter immediately with zero recording.</p>
</details>

<details>
  <summary><strong>What happens when PipeDown upgrades from v1.2.x?</strong></summary>
  <p>If you already recorded <strong>My Voice</strong> on v1.2.x, PipeDown preserves your strict <strong>My Voice · Voice Lock</strong> mode automatically on first launch of v1.3.0. Unenrolled users land straight in <strong>Any Voice</strong> mode.</p>
</details>

<details>
  <summary><strong>Is VB-Audio Virtual Cable safe with anti-cheats (Vanguard, EAC, BattlEye)?</strong></summary>
  <p>Yes. PipeDown uses the Microsoft WHQL-signed VB-Audio Virtual Cable driver rather than unsigned test-signing drivers, keeping Secure Boot enabled and anti-cheats happy.</p>
</details>

---

## Building from Source

Requires **.NET 9 SDK** on Windows x64:

```powershell
# Build Release x64 with warnings as errors
dotnet build .\PipeDown.csproj -c Release -warnaserror

# Run the 17-check automated DSP, Audio, Security, Hotkey & QA self-check suite
Start-Process -FilePath .\bin\Release\net9.0-windows\win-x64\PipeDown.exe -ArgumentList "--check" -Wait -PassThru

# Package Portable ZIP, Inno Setup PipeDown_Setup.exe, and SHA256SUMS.txt into dist/
powershell -ExecutionPolicy Bypass -File .\Installer\build_installer.ps1
```

---

<div align="center">
  <sub>Created by <a href="https://timothyhoogland.com"><strong>Timothy Hoogland</strong></a> · <a href="LICENSE">MIT License</a> · Powered by <a href="https://github.com/Rikorose/DeepFilterNet">DeepFilterNet3</a>, <a href="https://github.com/arbazsiddiqui/voxlock">VoxLock</a>, <a href="https://github.com/wenet-e2e/wespeaker">WeSpeaker CAM++</a>, <a href="https://github.com/xiph/rnnoise">Xiph RNNoise</a> &amp; <a href="https://vb-audio.com/Cable/">VB-Audio Virtual Cable</a></sub><br />
  <sub>See <a href="CREDITS.md">CREDITS.md</a> and <a href="THIRD_PARTY_NOTICES.txt">THIRD_PARTY_NOTICES.txt</a> for open-source notices.</sub>
</div>
