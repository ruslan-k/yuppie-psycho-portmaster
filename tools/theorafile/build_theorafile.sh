#!/usr/bin/env bash
# Build native Linux ARM64 libtheorafile.so from FNA-XNA/Theorafile (zlib license).
# Uses zig cc by default, or any CC passed in the environment (e.g. aarch64-linux-gnu-gcc).
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/../.." && pwd)"
OUT_PATH="${1:-$ROOT_DIR/prebuilt/arm64/libtheorafile.so}"
WORK_DIR="$(mktemp -d)"
trap 'rm -rf "$WORK_DIR"' EXIT

CC_CMD="${CC:-zig cc -target aarch64-linux-gnu.2.31}"

echo "[theorafile] Cloning FNA-XNA/Theorafile..."
git clone --depth 1 https://github.com/FNA-XNA/Theorafile.git "$WORK_DIR/Theorafile"

echo "[theorafile] Building libtheorafile.so with: $CC_CMD"
make -C "$WORK_DIR/Theorafile" lib CC="$CC_CMD" LDFLAGS="-Wl,-s"

mkdir -p "$(dirname "$OUT_PATH")"
cp "$WORK_DIR/Theorafile/libtheorafile.so" "$OUT_PATH"
chmod 755 "$OUT_PATH"
ls -lh "$OUT_PATH"
