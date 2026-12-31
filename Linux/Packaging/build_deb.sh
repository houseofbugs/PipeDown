#!/usr/bin/env bash
# Builds the self-contained PipeDown Linux x64 release, runs the 17-check automated
# verification suite, and packages:
#   - dist/pipedown_<deb_ver>_amd64.deb   (xz-compressed for max Debian/Ubuntu compatibility)
#   - dist/PipeDown-Portable-linux-x64.tar.gz
#   - dist/SHA256SUMS.txt

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LINUX_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
REPO_ROOT="$(cd "${LINUX_DIR}/.." && pwd)"
CSPROJ="${LINUX_DIR}/PipeDown.Linux.csproj"
OUT_DIST="${LINUX_DIR}/dist"
STAGE_ROOT="${PIPEDOWN_STAGE_DIR:-/tmp/pipedown_deb_stage}"

# Extract version from PipeDown.Linux.csproj unless overridden
RAW_VERSION="${PIPEDOWN_VERSION:-$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "${CSPROJ}" | head -n 1 | tr -d '\r ')}"
if [[ -z "${RAW_VERSION}" ]]; then
    RAW_VERSION="1.3.0-linux-beta.1"
fi

# Convert SemVer prerelease (e.g. 1.3.0-linux-beta.1) into Debian-sortable version (1.3.0~beta1)
# so Debian/Ubuntu APT upgrades cleanly from beta to final 1.3.0+!
DEB_VERSION="${RAW_VERSION}"
if [[ "${RAW_VERSION}" =~ ^([0-9]+\.[0-9]+\.[0-9]+)-.*beta\.?([0-9]+)$ ]]; then
    DEB_VERSION="${BASH_REMATCH[1]}~beta${BASH_REMATCH[2]}"
elif [[ "${RAW_VERSION}" =~ ^([0-9]+\.[0-9]+\.[0-9]+)-(.+)$ ]]; then
    DEB_VERSION="${BASH_REMATCH[1]}~${BASH_REMATCH[2]//-/}"
fi

echo "=== Packaging PipeDown Linux (raw=${RAW_VERSION}, deb=${DEB_VERSION}) ==="

# 1. Ensure native Linux libraries exist
if [[ ! -f "${LINUX_DIR}/Native/libdf.so" || ! -f "${LINUX_DIR}/Native/librnnoise.so" ]]; then
    echo "Native libraries missing — running build_native_libs.sh..."
    bash "${SCRIPT_DIR}/build_native_libs.sh"
fi

# 2. Clean staging & publish self-contained linux-x64 payload
rm -rf "${STAGE_ROOT}" "${OUT_DIST}"
PUBLISH_DIR="${STAGE_ROOT}/publish"
DEB_ROOT="${STAGE_ROOT}/deb"
PORTABLE_DIR="${STAGE_ROOT}/portable/PipeDown"
mkdir -p "${PUBLISH_DIR}" "${OUT_DIST}" "${PORTABLE_DIR}"

echo "=== Publishing self-contained linux-x64 binary ==="
dotnet restore "${CSPROJ}" -r linux-x64 -p:SelfContained=true
dotnet build "${CSPROJ}" -c Release -r linux-x64 --no-restore -warnaserror \
    -p:Version="${RAW_VERSION}" \
    -p:InformationalVersion="${RAW_VERSION}"
dotnet publish "${CSPROJ}" \
    -c Release \
    -r linux-x64 \
    --self-contained true \
    -p:Version="${RAW_VERSION}" \
    -p:InformationalVersion="${RAW_VERSION}" \
    -p:DebugType=None \
    -p:DebugSymbols=false \
    -p:PublishSingleFile=false \
    -o "${PUBLISH_DIR}"

chmod +x "${PUBLISH_DIR}/PipeDown"

# Verify required native libraries & AI models are present in publish output
for req in PipeDown libdf.so librnnoise.so Models/enroll.onnx Models/chunk_int8.onnx Models/DeepFilterNet3_onnx.tar.gz Models/wespeaker_campp.onnx THIRD_PARTY_NOTICES.txt; do
    if [[ ! -f "${PUBLISH_DIR}/${req}" ]]; then
        echo "ERROR: Missing required file in publish output: ${req}" >&2
        exit 1
    fi
done

# 3. Run the 17-part automated DSP, Native Lib, ONNX, Security & IPC Self-Check!
echo "=== Running PipeDown Linux 17-check verification suite (--check) ==="
LD_LIBRARY_PATH="${PUBLISH_DIR}${LD_LIBRARY_PATH:+:${LD_LIBRARY_PATH}}" "${PUBLISH_DIR}/PipeDown" --check

# 4. Assemble Debian package directory structure
echo "=== Staging Debian package tree ==="
mkdir -p \
    "${DEB_ROOT}/DEBIAN" \
    "${DEB_ROOT}/opt/pipedown" \
    "${DEB_ROOT}/usr/bin" \
    "${DEB_ROOT}/usr/share/applications" \
    "${DEB_ROOT}/usr/lib/systemd/user" \
    "${DEB_ROOT}/usr/share/doc/pipedown" \
    "${DEB_ROOT}/usr/share/icons/hicolor/256x256/apps" \
    "${DEB_ROOT}/usr/share/icons/hicolor/128x128/apps" \
    "${DEB_ROOT}/usr/share/icons/hicolor/64x64/apps" \
    "${DEB_ROOT}/usr/share/icons/hicolor/48x48/apps"

cp -a "${PUBLISH_DIR}/." "${DEB_ROOT}/opt/pipedown/"
chmod 755 "${DEB_ROOT}/opt/pipedown/PipeDown"

# Launcher wrapper in /usr/bin/pipedown ensuring /opt/pipedown native libs resolve cleanly
cat > "${DEB_ROOT}/usr/bin/pipedown" <<'EOF'
#!/usr/bin/env bash
export LD_LIBRARY_PATH="/opt/pipedown${LD_LIBRARY_PATH:+:${LD_LIBRARY_PATH}}"
exec /opt/pipedown/PipeDown "$@"
EOF
chmod 755 "${DEB_ROOT}/usr/bin/pipedown"

install -m 644 "${SCRIPT_DIR}/pipedown.desktop" "${DEB_ROOT}/usr/share/applications/pipedown.desktop"
install -m 644 "${SCRIPT_DIR}/pipedown.service" "${DEB_ROOT}/usr/lib/systemd/user/pipedown.service"
install -m 644 "${REPO_ROOT}/LICENSE" "${DEB_ROOT}/usr/share/doc/pipedown/copyright"
install -m 644 "${REPO_ROOT}/THIRD_PARTY_NOTICES.txt" "${DEB_ROOT}/usr/share/doc/pipedown/THIRD_PARTY_NOTICES.txt"

# Generate multi-resolution Freedesktop hicolor icons from Assets/PipeDown_Logo.png
LOGO_PNG="${REPO_ROOT}/Assets/PipeDown_Logo.png"
if command -v python3 >/dev/null 2>&1 && python3 -c "import PIL" >/dev/null 2>&1; then
    python3 - "${LOGO_PNG}" "${DEB_ROOT}/usr/share/icons/hicolor" <<'PY'
import sys
from PIL import Image
src, out_root = sys.argv[1], sys.argv[2]
im = Image.open(src).convert("RGBA")
lanczos = getattr(Image, "Resampling", Image).LANCZOS
for sz in (256, 128, 64, 48):
    im.resize((sz, sz), lanczos).save(f"{out_root}/{sz}x{sz}/apps/pipedown.png")
PY
elif command -v convert >/dev/null 2>&1; then
    for sz in 256 128 64 48; do
        convert "${LOGO_PNG}" -resize "${sz}x${sz}" "${DEB_ROOT}/usr/share/icons/hicolor/${sz}x${sz}/apps/pipedown.png"
    done
else
    cp -f "${LOGO_PNG}" "${DEB_ROOT}/usr/share/icons/hicolor/256x256/apps/pipedown.png"
fi

INSTALLED_KB="$(du -sk "${DEB_ROOT}/opt" "${DEB_ROOT}/usr" | awk '{s+=$1} END {print s}')"

cat > "${DEB_ROOT}/DEBIAN/control" <<EOF
Package: pipedown
Version: ${DEB_VERSION}
Section: sound
Priority: optional
Architecture: amd64
Installed-Size: ${INSTALLED_KB}
Maintainer: Timothy Hoogland <me@timothyhoogland.com>
Homepage: https://github.com/houseofbugs/PipeDown
Depends: libc6 (>= 2.35), libstdc++6, libgcc-s1, libpulse0, pulseaudio-utils, libfontconfig1, libx11-6, libice6, libsm6
Recommends: pipewire-pulse | pulseaudio, libnotify-bin, wl-clipboard | xclip
Description: Local 48 kHz AI Voice Isolator and Room-Voice Blocker
 PipeDown keeps your voice crystal clear in Discord, Steam, OBS, and games
 while blocking other people talking in the same room — running 100% locally
 on your CPU (AVX2/VNNI) with zero GPU load and zero telemetry.
 .
 Features native PipeWire / PulseAudio user-space virtual microphone creation
 ("PipeDown Microphone"), Any Voice (Shared PC) and My Voice (Voice Lock)
 modes, 4-band studio vocal EQ, Mini Bar mode, X11 global hotkeys, Wayland
 CLI/IPC shortcuts, and an optional headless systemd user daemon.
EOF

cat > "${DEB_ROOT}/DEBIAN/postinst" <<'EOF'
#!/usr/bin/env bash
set -e
if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database -q /usr/share/applications || true
fi
if command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -q -t -f /usr/share/icons/hicolor || true
fi
exit 0
EOF
chmod 755 "${DEB_ROOT}/DEBIAN/postinst"

cat > "${DEB_ROOT}/DEBIAN/prerm" <<'EOF'
#!/usr/bin/env bash
set -e
# Best-effort clean shutdown if running as current user (restores real default mic)
if [[ -n "${SUDO_USER:-}" ]]; then
    su - "${SUDO_USER}" -c "/usr/bin/pipedown --quit" >/dev/null 2>&1 || true
else
    /usr/bin/pipedown --quit >/dev/null 2>&1 || true
fi
exit 0
EOF
chmod 755 "${DEB_ROOT}/DEBIAN/prerm"

# Use GitHub-safe filename (no '~' which GitHub rewrites to '.' on release upload)
# while keeping proper Debian-sortable '~' inside DEBIAN/control Version!
DEB_FILE_VER="${DEB_VERSION//\~/.}"
DEB_NAME="pipedown_${DEB_FILE_VER}_amd64.deb"
echo "=== Building ${DEB_NAME} (DEBIAN/control Version=${DEB_VERSION}, xz compression) ==="
dpkg-deb -Zxz --root-owner-group --build "${DEB_ROOT}" "${OUT_DIST}/${DEB_NAME}"

# 5. Also build portable Linux x64 tarball (for Arch, Fedora, NixOS, etc.)
TAR_NAME="PipeDown-Portable-linux-x64.tar.gz"
echo "=== Building ${TAR_NAME} ==="
cp -a "${PUBLISH_DIR}/." "${PORTABLE_DIR}/"
cat > "${PORTABLE_DIR}/pipedown.sh" <<'EOF'
#!/usr/bin/env bash
DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
export LD_LIBRARY_PATH="${DIR}${LD_LIBRARY_PATH:+:${LD_LIBRARY_PATH}}"
exec "${DIR}/PipeDown" "$@"
EOF
chmod 755 "${PORTABLE_DIR}/pipedown.sh" "${PORTABLE_DIR}/PipeDown"
tar -C "${STAGE_ROOT}/portable" -czf "${OUT_DIST}/${TAR_NAME}" PipeDown

# 6. Generate SHA256SUMS.txt
pushd "${OUT_DIST}" >/dev/null
sha256sum "${DEB_NAME}" "${TAR_NAME}" > SHA256SUMS.txt
echo "=== Release artifacts & SHA-256 checksums ==="
ls -lh
cat SHA256SUMS.txt
popd >/dev/null
