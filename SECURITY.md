# Security Policy

## Supported Versions

| Version | Supported |
| :--- | :--- |
| `1.2.x` | Yes |
| `1.1.x` | Security fixes via `1.2.x` |
| `1.0.x` | Security fixes via `1.2.x` |

## Security Architecture & Boundaries

PipeDown is designed as an offline-first local audio processing appliance:

- **Zero Telemetry or Audio Upload:** All audio buffers, local neural inference (`VoxLock v2 INT8`, `DeepFilterNet3` `df.dll`, `WeSpeaker CAM++`, and `Xiph RNNoise` `rnnoise.dll`), locally enrolled embeddings, and rolling diagnostic logs (`%LOCALAPPDATA%\PipeDown\pipedown.log`, 512 KB cap, zero audio data) stay exclusively on the user's Windows PC. **Copy Report** and **Send ↗** scrub Windows usernames and PC names before copying or opening a pre-filled GitHub Issue.
- **SHA-256-Verified GitHub Releases Auto-Updater:** Toggleable under **Settings → System → Check for Updates Automatically**. Only queries `https://api.github.com/repos/houseofbugs/PipeDown/releases/latest`, restricts asset/redirect URLs to official GitHub HTTPS hosts, and validates downloads against `SHA256SUMS.txt` before applying an update.
- **Verified Optional Virtual Driver Install:** PipeDown does not redistribute proprietary third-party driver binaries in its public repository or releases. Only upon explicit user click in Setup, `VbCableInstaller` downloads the virtual driver archive strictly over HTTPS from `https://download.vb-audio.com/`, verifies Authenticode signatures via Windows `WinVerifyTrust`, and checks VB-Audio's publisher certificate subject before requesting UAC elevation.
- **CoreAudio Restore Journal:** Physical microphone state is persisted atomically in `%LOCALAPPDATA%\PipeDown\last_mic_state.json` prior to routing changes so crashes never strand Windows on a silent virtual endpoint.

## Reporting a Vulnerability

Please do **not** open a public GitHub issue for suspected security vulnerabilities.

Instead, report privately via **GitHub Security Advisories**:
- https://github.com/houseofbugs/PipeDown/security/advisories/new

Include reproduction steps, affected component/file paths, and any relevant Windows / PipeDown version details.
