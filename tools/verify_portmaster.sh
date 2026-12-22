#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
OUT_DIR="${1:-$ROOT_DIR/dist}"
PORT_DIR="$OUT_DIR/yuppie-psycho"
GAMEDATA="$PORT_DIR/gamedata"

fail() { echo "FAIL: $*" >&2; exit 1; }

[ -x "$OUT_DIR/Yuppie Psycho.sh" ] || fail "Missing executable Yuppie Psycho.sh"
[ -f "$PORT_DIR/port.env" ] || fail "Missing port.env"
[ -f "$PORT_DIR/libs.aarch64/libtheorafile.so" ] || fail "Missing libs.aarch64/libtheorafile.so"
file "$PORT_DIR/libs.aarch64/libtheorafile.so" | grep -q "ARM aarch64" || fail "libtheorafile.so is not ARM64"

for req in game.dll MonoGame.Framework.dll YuppieAudio.dll NLog.dll NLog.config NVorbis.dll game.runtimeconfig.json; do
  [ -f "$GAMEDATA/$req" ] || fail "Missing $GAMEDATA/$req"
done

# Ensure no Windows native binaries or CoreCLR leaked into gamedata
for bad in coreclr.dll fmod.dll SDL2.dll openal.dll libtheorafile.dll steam_api.dll game.exe game.deps.json; do
  [ ! -e "$GAMEDATA/$bad" ] || fail "Unexpected Windows file in gamedata: $bad"
done

# Verify content
[ -d "$GAMEDATA/content/atlas" ] || fail "Missing content/atlas"
[ -d "$GAMEDATA/content/effect-gl" ] || fail "Missing content/effect-gl"
[ -d "$GAMEDATA/content/media/music" ] || fail "Missing content/media/music"
ogv_count=$(find "$GAMEDATA/content/media/video" -maxdepth 1 -name '*.ogv' | wc -l)
[ "$ogv_count" -ge 20 ] || fail "Expected >=20 .ogv videos, found $ogv_count"

# Verify every video .xnb descriptor matches its .ogv dimensions
python3 - "$GAMEDATA/content/media/video" <<'PY'
import os, struct, subprocess, sys
vid_dir = sys.argv[1]
for name in sorted(os.listdir(vid_dir)):
    if not name.endswith(".ogv"): continue
    xnb = os.path.join(vid_dir, name[:-4] + ".xnb")
    if not os.path.isfile(xnb): continue
    d = open(xnb, "rb").read()
    if d[5] == 0x00:
        _, _, _, xw, _, xh, _, _, _, _ = struct.unpack_from("<BiBiBiBfBi", d, len(d) - 25)
        w, h = map(int, subprocess.check_output(["ffprobe","-v","error","-select_streams","v:0","-show_entries","stream=width,height","-of","csv=p=0", os.path.join(vid_dir, name)], text=True).strip().split(","))
        if (xw, xh) != (w, h):
            sys.exit(f"FAIL: Video XNB/OGV mismatch for {name}: XNB={xw}x{xh} vs OGV={w}x{h}")
PY

# Verify all managed DLLs are AnyCPU (not x86-64 PE32+)
for dll in "$GAMEDATA"/*.dll; do
  if file -b "$dll" | grep -q "x86-64"; then
    fail "DLL still targets x86-64 (not AnyCPU): $(basename "$dll")"
  fi
done

# Verify patches are applied (idempotency check prints "already")
DOTNET="${DOTNET:-dotnet}"
[ ! -x "$DOTNET" ] && [ -x "$HOME/.dotnet/dotnet" ] && DOTNET="$HOME/.dotnet/dotnet"
PATCHER_DLL="$ROOT_DIR/tools/YuppiePatcher/bin/Release/net8.0/YuppiePatcher.dll"
out=$("$DOTNET" "$PATCHER_DLL" --monogame "$GAMEDATA/MonoGame.Framework.dll" --game "$GAMEDATA/game.dll" --audio "$GAMEDATA/YuppieAudio.dll")
echo "$out" | grep -q "MonoGame.Framework.dll already patched" || fail "MonoGame.Framework.dll not patched"
echo "$out" | grep -q "game.dll already uses OpenALSoundPlayer" || fail "game.dll not patched for OpenALSoundPlayer"

# Verify git repo has no copyrighted assets tracked
if [ -d "$ROOT_DIR/.git" ]; then
  bad_tracked=$(git -C "$ROOT_DIR" ls-files | grep -iE '\.(dll|exe|xnb|ogv|ogg|dat|pdb|so)$' || true)
  [ -z "$bad_tracked" ] || fail "Copyrighted or binary files tracked in git: $bad_tracked"
fi

echo "ALL CHECKS PASSED ($ogv_count videos, $(du -sh "$OUT_DIR" | cut -f1) total)"
