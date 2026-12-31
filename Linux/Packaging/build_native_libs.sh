#!/usr/bin/env bash
# Compiles the pinned native Linux x64 DSP libraries required by PipeDown:
#   1) libdf.so      — Rikorose/DeepFilterNet v0.5.6 Rust C-API (48 kHz DeepFilterNet3)
#   2) librnnoise.so — Xiph.Org RNNoise v0.2 C library (x86 RTCD AVX2/SSE4.1)
#
# Run on Ubuntu 22.04 (glibc 2.35) for maximum downstream Debian/Ubuntu/Mint/Pop!_OS compatibility.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LINUX_DIR="$(cd "${SCRIPT_DIR}/.." && pwd)"
OUT_DIR="${LINUX_DIR}/Native"
WORK_DIR="${PIPEDOWN_NATIVE_WORK_DIR:-/tmp/pipedown_native_build}"

mkdir -p "${OUT_DIR}" "${WORK_DIR}"

if ! command -v cargo >/dev/null 2>&1; then
    echo "Installing Rust toolchain via rustup..."
    curl --proto '=https' --tlsv1.2 -sSf https://sh.rustup.rs | sh -s -- -y --profile minimal
    export PATH="${HOME}/.cargo/bin:${PATH}"
fi
rustc --version
cargo --version

echo "=== [1/2] Building DeepFilterNet3 v0.5.6 (libdf.so) ==="
if [[ ! -f "${OUT_DIR}/libdf.so" || "${FORCE_REBUILD:-0}" == "1" ]]; then
    DF_SRC="${WORK_DIR}/DeepFilterNet"
    if [[ ! -d "${DF_SRC}/.git" ]]; then
        rm -rf "${DF_SRC}"
        git clone --depth 1 --branch v0.5.6 https://github.com/Rikorose/DeepFilterNet.git "${DF_SRC}"
    fi

    pushd "${DF_SRC}" >/dev/null
    # Ensure `time` crate compiles cleanly on modern Rust toolchains (Rust >= 1.80)
    cargo update -p time >/dev/null 2>&1 || true

    # Enable cdylib crate-type in libDF/Cargo.toml so Cargo builds all dependencies for dynamic linking
    if ! grep -q 'crate-type' libDF/Cargo.toml; then
        sed -i '/^\[lib\]$/a crate-type = ["cdylib"]' libDF/Cargo.toml
    fi

    # Build libDF as a C-ABI shared library (.so) exposing df_create / df_process_frame / df_free
    cargo build --release -p deep_filter --lib --no-default-features --features "capi"

    DF_SO="target/release/libdf.so"
    if [[ ! -f "${DF_SO}" ]]; then
        echo "ERROR: Expected ${DF_SO} was not produced!" >&2
        exit 1
    fi

    # Verify required C-API symbols are exported
    for sym in df_create df_get_frame_length df_set_atten_lim df_set_post_filter_beta df_process_frame df_free; do
        if ! nm -D "${DF_SO}" | grep -q " T ${sym}$"; then
            echo "ERROR: Required symbol '${sym}' missing from ${DF_SO}!" >&2
            exit 1
        fi
    done

    strip --strip-unneeded "${DF_SO}" || true
    cp -f "${DF_SO}" "${OUT_DIR}/libdf.so"
    popd >/dev/null
    echo "Built ${OUT_DIR}/libdf.so ($(du -h "${OUT_DIR}/libdf.so" | cut -f1))"
else
    echo "Using existing ${OUT_DIR}/libdf.so"
fi

echo "=== [2/2] Building Xiph RNNoise v0.2 (librnnoise.so) ==="
if [[ ! -f "${OUT_DIR}/librnnoise.so" || "${FORCE_REBUILD:-0}" == "1" ]]; then
    RN_SRC="${WORK_DIR}/rnnoise"
    if [[ ! -d "${RN_SRC}/.git" ]]; then
        rm -rf "${RN_SRC}"
        git clone --depth 1 --branch v0.2 https://github.com/xiph/rnnoise.git "${RN_SRC}"
    fi

    pushd "${RN_SRC}" >/dev/null
    ./autogen.sh
    ./configure --enable-x86-rtcd --disable-examples --disable-doc
    make -j"$(nproc)"

    RN_SO="$(find .libs -maxdepth 1 -name 'librnnoise.so.*' -type f | head -n 1)"
    if [[ -z "${RN_SO}" || ! -f "${RN_SO}" ]]; then
        RN_SO=".libs/librnnoise.so"
    fi
    if [[ ! -f "${RN_SO}" ]]; then
        echo "ERROR: Expected librnnoise.so was not produced!" >&2
        exit 1
    fi

    for sym in rnnoise_create rnnoise_destroy rnnoise_process_frame; do
        if ! nm -D "${RN_SO}" | grep -q " T ${sym}$"; then
            echo "ERROR: Required symbol '${sym}' missing from ${RN_SO}!" >&2
            exit 1
        fi
    done

    strip --strip-unneeded "${RN_SO}" || true
    cp -f "${RN_SO}" "${OUT_DIR}/librnnoise.so"
    popd >/dev/null
    echo "Built ${OUT_DIR}/librnnoise.so ($(du -h "${OUT_DIR}/librnnoise.so" | cut -f1))"
else
    echo "Using existing ${OUT_DIR}/librnnoise.so"
fi

echo "=== Native Linux DSP libraries ready ==="
ls -lh "${OUT_DIR}/libdf.so" "${OUT_DIR}/librnnoise.so"
ldd "${OUT_DIR}/libdf.so" "${OUT_DIR}/librnnoise.so"
