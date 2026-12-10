# Security Policy

## Supported Versions

| Version | Supported |
| :--- | :--- |
| `1.0.x` | Yes |

## Security Architecture & Boundaries

PipeDown is designed as an offline-first local audio processing appliance:

- **Zero Telemetry or Audio Upload:** All audio buffers, ONNX speaker inference (`VoxLock v2` & `WeSpeaker CAM++`), and locally enrolled embeddings stay exclusively on the user's Windows PC.
- **No Auto-Updater:** PipeDown never polls remote endpoints on startup or in the background.
- **Verified Optional Virtual Driver Install:** PipeDown does not redistribute proprietary third-party driver binaries in its public repository or releases. Only upon explicit user click in Setup, `VbCableInstaller` downloads the virtual driver archive strictly over HTTPS from `https://download.vb-audio.com/`, verifies Authenticode signatures via Windows `WinVerifyTrust`, and checks VB-Audio's publisher certificate subject before requesting UAC elevation.
- **CoreAudio Restore Journal:** Physical microphone state is persisted atomically in `%LOCALAPPDATA%\PipeDown\last_mic_state.json` prior to routing changes so crashes never strand Windows on a silent virtual endpoint.

## Reporting a Vulnerability

Please do **not** open a public GitHub issue for suspected security vulnerabilities.

Instead, report privately via **GitHub Security Advisories**:
- https://github.com/houseofbugs/PipeDown/security/advisories/new

Include reproduction steps, affected component/file paths, and any relevant Windows / PipeDown version details.
