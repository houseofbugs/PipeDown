# PipeDown for Linux (Beta)

Native Linux x64 port of **PipeDown v1.3.0** sharing 100% of the 48 kHz hybrid AI DSP engine (`DeepFilterNet3` + `VoxLock v2 INT8` + `WeSpeaker CAM++` + `Xiph RNNoise` + 91-tap Kaiser AVX2 SIMD) with PipeWire & PulseAudio user-space virtual microphone support.

## Install from `.deb` (Ubuntu 22.04/24.04+, Debian 12+, Mint, Pop!_OS)

```bash
sha256sum -c SHA256SUMS.txt --ignore-missing
sudo apt install ./pipedown_1.3.0~beta1_amd64.deb
pipedown
```

No `.NET` runtime installation is required.

## Portable Linux x64 (Arch, Fedora, NixOS, etc.)

```bash
tar -xzf PipeDown-Portable-linux-x64.tar.gz
cd PipeDown
./pipedown.sh
```

Requires standard runtime libs: `libpulse0` / `libpulse`, `pactl` (`pulseaudio-utils` / `libpulse`), `fontconfig`, and `libX11` (for GUI).

## Virtual Microphone & Discord Setup

- PipeDown automatically creates a user-space **`PipeDown Microphone`** (`pipedown_virtual_mic`) via `pipewire-pulse` / `pulseaudio` — zero kernel modules or `sudo` needed.
- On clean exit, `SIGTERM`, `SIGINT`, or crash recovery on next launch, PipeDown restores your real default microphone and cleans up its virtual nodes automatically.
- In **Discord → Voice & Video**, pick **`PipeDown Microphone`** (or Default) and turn **OFF** Krisp noise suppression.

## CLI Remote Control (Wayland / GNOME / KDE / Hyprland / Sway / i3)

Bind these instant Unix-socket commands in your compositor/desktop shortcut settings:

```bash
pipedown --toggle-mute
pipedown --toggle-mode        # Switch Any Voice <-> My Voice
pipedown --toggle-filter
pipedown --toggle-whisper
pipedown --preset polite      # polite | selective | muzzle
pipedown --status             # Live JSON status
pipedown --show               # Restore GUI window
pipedown --quit               # Clean exit & restore real mic
```

## Headless / `systemd --user` Daemon Mode

```bash
# Run directly in terminal / SSH
pipedown --headless

# Or enable as a user systemd service (installed with the .deb)
systemctl --user enable --now pipedown
```

## Self-Check & Building from Source on Linux

```bash
# Run the 17-part automated DSP, native library, ONNX, security & IPC verification suite
pipedown --check

# Build libdf.so + librnnoise.so, publish linux-x64, run --check, and build .deb + .tar.gz
bash Linux/Packaging/build_native_libs.sh
bash Linux/Packaging/build_deb.sh
```
