#!/usr/bin/env bash
# Reproducible PortMaster ARM64 build script for Yuppie Psycho: Executive Edition (v3.0.32+ .NET 8 / MonoGame).
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
DOTNET="${DOTNET:-dotnet}"
if ! command -v "$DOTNET" >/dev/null 2>&1 && [ -x "$HOME/.dotnet/dotnet" ]; then
  DOTNET="$HOME/.dotnet/dotnet"
fi

GAME_DIR="$ROOT_DIR/src_win"
INSTALLER=""
OUT_DIR="$ROOT_DIR/dist"
PREBUILT_DIR="$ROOT_DIR/prebuilt/arm64"
VIDEO_SCALE="640:-2"
VIDEO_QUALITY="6"
JOBS="$(nproc 2>/dev/null || echo 4)"

usage() {
  cat <<EOF
Usage: $0 [options]
  --game-dir <dir>        Extracted Windows GOG/Steam v3.0.32+ game directory (default: ./src_win)
  --installer <file.exe>  GOG Inno Setup installer .exe (extracted into --game-dir via innoextract)
  --out <dir>             Output PortMaster directory (default: ./dist)
  --prebuilt <dir>        Directory containing prebuilt ARM64 libtheorafile.so (default: ./prebuilt/arm64)
  --video-scale <W:H>     FFmpeg scale filter for .ogv cutscenes (default: 640:-2 for 640x360)
  --keep-videos           Do not downscale .ogv cutscenes (keep original 1080p)
  --video-quality <1-10>  Theora quality level for downscaled cutscenes (default: 6)
  -j, --jobs <N>          Parallel video transcode workers (default: $JOBS)
EOF
}

while [ $# -gt 0 ]; do
  case "$1" in
    --game-dir) GAME_DIR="$2"; shift 2 ;;
    --installer) INSTALLER="$2"; shift 2 ;;
    --out) OUT_DIR="$2"; shift 2 ;;
    --prebuilt) PREBUILT_DIR="$2"; shift 2 ;;
    --video-scale) VIDEO_SCALE="$2"; shift 2 ;;
    --keep-videos) VIDEO_SCALE="none"; shift ;;
    --video-quality) VIDEO_QUALITY="$2"; shift 2 ;;
    -j|--jobs) JOBS="$2"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage; exit 1 ;;
  esac
done

if [ -n "$INSTALLER" ]; then
  command -v innoextract >/dev/null 2>&1 || { echo "ERROR: innoextract is required for --installer" >&2; exit 1; }
  echo "[1/6] Extracting GOG installer -> $GAME_DIR"
  mkdir -p "$GAME_DIR"
  innoextract --silent -d "$GAME_DIR" "$INSTALLER"
fi

if [ ! -f "$GAME_DIR/game.dll" ] || [ ! -f "$GAME_DIR/MonoGame.Framework.dll" ] || [ ! -d "$GAME_DIR/content" ]; then
  echo "ERROR: Valid Yuppie Psycho v3.x (.NET 8 / MonoGame) files not found in: $GAME_DIR" >&2
  echo "       Expected game.dll, MonoGame.Framework.dll, and content/" >&2
  exit 1
fi

command -v "$DOTNET" >/dev/null 2>&1 || { echo "ERROR: .NET 8 SDK (dotnet) not found. Set DOTNET=/path/to/dotnet" >&2; exit 1; }

echo "[2/6] Ensuring native ARM64 libtheorafile.so..."
THEORA_SO="$PREBUILT_DIR/libtheorafile.so"
if [ ! -f "$THEORA_SO" ]; then
  "$ROOT_DIR/tools/theorafile/build_theorafile.sh" "$THEORA_SO"
fi

echo "[3/6] Building YuppiePatcher and YuppieAudio (OpenAL + NVorbis)..."
"$DOTNET" build "$ROOT_DIR/tools/YuppiePatcher/YuppiePatcher.csproj" -c Release --no-incremental --verbosity minimal
"$DOTNET" build "$ROOT_DIR/tools/YuppieAudio/YuppieAudio.csproj" -c Release --no-incremental -p:GameDir="$(cd "$GAME_DIR" && pwd -P)" --verbosity minimal

PATCHER_DLL="$ROOT_DIR/tools/YuppiePatcher/bin/Release/net8.0/YuppiePatcher.dll"
AUDIO_DLL="$ROOT_DIR/tools/YuppieAudio/bin/Release/net8.0/YuppieAudio.dll"

echo "[4/6] Staging PortMaster layout -> $OUT_DIR"
PORT_DIR="$OUT_DIR/yuppie-psycho"
GAMEDATA="$PORT_DIR/gamedata"
mkdir -p "$GAMEDATA" "$PORT_DIR/libs.aarch64"

# Launcher & configs
cp "$ROOT_DIR/portmaster/Yuppie Psycho.sh" "$OUT_DIR/Yuppie Psycho.sh"
chmod 755 "$OUT_DIR/Yuppie Psycho.sh"
cp "$ROOT_DIR/portmaster/port.env" "$PORT_DIR/port.env"
cp "$ROOT_DIR/portmaster/game.runtimeconfig.json" "$GAMEDATA/game.runtimeconfig.json"

# Native ARM64 libtheorafile
cp "$THEORA_SO" "$PORT_DIR/libs.aarch64/libtheorafile.so"
chmod 755 "$PORT_DIR/libs.aarch64/libtheorafile.so"

# Platform-independent managed assemblies + metadata (excluding Windows CoreCLR/native DLLs)
for f in game.dll MonoGame.Framework.dll NLog.dll NLog.config NVorbis.dll Steamworks.NET.dll build version; do
  if [ -f "$GAME_DIR/$f" ]; then
    cp "$GAME_DIR/$f" "$GAMEDATA/$f"
  fi
done
cp "$AUDIO_DLL" "$GAMEDATA/YuppieAudio.dll"

# Remove stale Windows deps/native files if rebuilding into existing out dir
rm -f "$GAMEDATA/game.deps.json" "$GAMEDATA/fmod.dll" "$GAMEDATA/SDL2.dll" "$GAMEDATA/openal.dll" "$GAMEDATA/libtheorafile.dll" "$GAMEDATA/steam_api.dll"

# Copy game content (excluding raw videos if we are downscaling)
if [ "$VIDEO_SCALE" != "none" ]; then
  rsync -a --delete --exclude 'media/video/*.ogv' "$GAME_DIR/content/" "$GAMEDATA/content/"
else
  rsync -a --delete "$GAME_DIR/content/" "$GAMEDATA/content/"
fi

echo "[5/6] Applying MonoGame GLES + OpenAL audio + AnyCPU IL patches..."
PATCHER_ARGS=(
  --monogame "$GAMEDATA/MonoGame.Framework.dll"
  --game "$GAMEDATA/game.dll"
  --audio "$GAMEDATA/YuppieAudio.dll"
)
if [ -f "$GAMEDATA/Steamworks.NET.dll" ]; then
  PATCHER_ARGS+=(--anycpu "$GAMEDATA/Steamworks.NET.dll")
fi
"$DOTNET" "$PATCHER_DLL" "${PATCHER_ARGS[@]}"

if [ "$VIDEO_SCALE" != "none" ]; then
  command -v ffmpeg >/dev/null 2>&1 || { echo "ERROR: ffmpeg is required to downscale .ogv videos (or pass --keep-videos)" >&2; exit 1; }
  CACHE_TAG="${VIDEO_SCALE//:/x}_q${VIDEO_QUALITY}"
  VID_CACHE="$ROOT_DIR/build_cache/videos_${CACHE_TAG}"
  mkdir -p "$VID_CACHE" "$GAMEDATA/content/media/video"

  echo "[6/6] Transcoding .ogv cutscenes (scale=$VIDEO_SCALE, q=$VIDEO_QUALITY, jobs=$JOBS)..."
  export VIDEO_SCALE VIDEO_QUALITY VID_CACHE
  transcode_one() {
    src="$1"
    base="$(basename "$src")"
    dst="$VID_CACHE/$base"
    if [ -f "$dst" ] && [ "$dst" -nt "$src" ] && [ -s "$dst" ]; then
      return 0
    fi
    tmp="$dst.tmp.ogv"
    ffmpeg -y -v error -i "$src" -vf "scale=${VIDEO_SCALE}:flags=lanczos" -c:v libtheora -q:v "$VIDEO_QUALITY" -an "$tmp"
    mv -f "$tmp" "$dst"
    echo "  [video] $base -> $(du -h "$dst" | cut -f1)"
  }
  export -f transcode_one

  find "$GAME_DIR/content/media/video" -maxdepth 1 -name '*.ogv' -print0 | \
    xargs -0 -n 1 -P "$JOBS" bash -c 'transcode_one "$1"' _

  rsync -a "$VID_CACHE/" "$GAMEDATA/content/media/video/"
  python3 "$ROOT_DIR/tools/patch_video_xnb.py" "$GAMEDATA/content/media/video"
else
  echo "[6/6] Keeping original 1080p .ogv cutscenes."
fi

echo ""
echo "Build complete: $OUT_DIR"
du -sh "$OUT_DIR" "$GAMEDATA/content/media/video"
