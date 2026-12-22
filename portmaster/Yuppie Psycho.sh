#!/bin/bash
# PORTMASTER: yuppie-psycho.zip, Yuppie Psycho.sh

XDG_DATA_HOME=${XDG_DATA_HOME:-$HOME/.local/share}

if [ -d "/opt/system/Tools/PortMaster/" ]; then
  controlfolder="/opt/system/Tools/PortMaster"
elif [ -d "/opt/tools/PortMaster/" ]; then
  controlfolder="/opt/tools/PortMaster"
elif [ -d "$HOME/.config/PortMaster/" ]; then
  controlfolder="$HOME/.config/PortMaster"
elif [ -d "$XDG_DATA_HOME/PortMaster/" ]; then
  controlfolder="$XDG_DATA_HOME/PortMaster"
else
  controlfolder="/roms/ports/PortMaster"
fi

[ -f "$controlfolder/control.txt" ] && source "$controlfolder/control.txt"
[ -f "${controlfolder}/mod_${CFW_NAME}.txt" ] && source "${controlfolder}/mod_${CFW_NAME}.txt"
type get_controls >/dev/null 2>&1 && get_controls

SCRIPT_DIR="$(cd "$(dirname "$(readlink -f "$0")")" && pwd)"
if [ -d "$SCRIPT_DIR/yuppie-psycho" ]; then
  GAMEDIR="$SCRIPT_DIR/yuppie-psycho"
else
  GAMEDIR="/${directory:-roms}/ports/yuppie-psycho"
fi
GAMEDATA="$GAMEDIR/gamedata"

cd "$GAMEDIR" || exit 1
mv -f "$GAMEDIR/log.txt" "$GAMEDIR/log.prev.txt" 2>/dev/null || true
> "$GAMEDIR/log.txt" && exec > >(tee "$GAMEDIR/log.txt") 2>&1
echo "Yuppie Psycho: ${CFW_NAME:-linux} on ${DEVICE_NAME:-$(uname -n)} (${DEVICE_ARCH:-$(uname -m)}), ${DISPLAY_WIDTH:-?}x${DISPLAY_HEIGHT:-?}, RAM $(awk '/MemTotal/{print int($2/1024)" MB"}' /proc/meminfo)"

if [ "$(uname -m)" != "aarch64" ]; then
  type pm_message >/dev/null 2>&1 && pm_message "Yuppie Psycho requires a 64-bit ARM (aarch64) system (this one: $(uname -m))."
  sleep 6
  type pm_finish >/dev/null 2>&1 && pm_finish
  exit 1
fi

if [ ! -f "$GAMEDATA/game.dll" ] || [ ! -f "$GAMEDATA/MonoGame.Framework.dll" ] || [ ! -f "$GAMEDATA/YuppieAudio.dll" ]; then
  type pm_message >/dev/null 2>&1 && pm_message "Yuppie Psycho game files are missing in $GAMEDATA."
  sleep 6
  type pm_finish >/dev/null 2>&1 && pm_finish
  exit 1
fi

# Locate and mount PortMaster .NET 8+ runtime squashfs (or use system dotnet if installed)
DOTNET_MOUNT=""
DOTNET_BIN=""
cleanup() {
  if [ -n "$DOTNET_MOUNT" ] && mountpoint -q "$DOTNET_MOUNT" 2>/dev/null; then
    $ESUDO umount "$DOTNET_MOUNT" 2>/dev/null || true
  fi
  [ -n "$DOTNET_MOUNT" ] && rmdir "$DOTNET_MOUNT" 2>/dev/null || true
}
trap cleanup EXIT

if [ -n "${DOTNET_ROOT:-}" ] && [ -x "$DOTNET_ROOT/dotnet" ]; then
  DOTNET_BIN="$DOTNET_ROOT/dotnet"
else
  dotnet_squashfs=""
  for cand in \
    "$controlfolder/libs"/dotnet-8.0.*.squashfs \
    "$controlfolder/libs"/dotnet-9.0.*.squashfs; do
    if [ -f "$cand" ]; then
      dotnet_squashfs="$cand"
      break
    fi
  done

  if [ -n "$dotnet_squashfs" ]; then
    DOTNET_MOUNT="/tmp/pm_dotnet_yuppie"
    mkdir -p "$DOTNET_MOUNT"
    $ESUDO umount "$DOTNET_MOUNT" 2>/dev/null || true
    if $ESUDO mount "$dotnet_squashfs" "$DOTNET_MOUNT"; then
      export DOTNET_ROOT="$DOTNET_MOUNT"
      DOTNET_BIN="$DOTNET_MOUNT/dotnet"
      echo "Mounted .NET runtime: $(basename "$dotnet_squashfs")"
    else
      echo "ERROR: Failed to mount $dotnet_squashfs"
    fi
  elif command -v dotnet >/dev/null 2>&1; then
    DOTNET_BIN="$(command -v dotnet)"
  fi
fi

if [ -z "$DOTNET_BIN" ] || [ ! -x "$DOTNET_BIN" ]; then
  echo "ERROR: .NET 8 runtime not found. Install dotnet-8.0.12.squashfs via PortMaster."
  type pm_message >/dev/null 2>&1 && pm_message "Missing .NET 8 runtime (dotnet-8.0.*.squashfs in PortMaster/libs)."
  sleep 8
  type pm_finish >/dev/null 2>&1 && pm_finish
  exit 1
fi

export PATH="$(dirname "$DOTNET_BIN"):$PATH"
export DOTNET_EnableWriteXorExecute=0
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
export DOTNET_GCHeapHardLimitPercent="${DOTNET_GCHeapHardLimitPercent:-65}"

# Wayland / Sway defaults (e.g. ArchR / ROCKNIX)
if [ -S "/var/run/0-runtime-dir/wayland-1" ]; then
  export XDG_RUNTIME_DIR="${XDG_RUNTIME_DIR:-/var/run/0-runtime-dir}"
  export WAYLAND_DISPLAY="${WAYLAND_DISPLAY:-wayland-1}"
  export SDL_VIDEODRIVER="${SDL_VIDEODRIVER:-wayland}"
  export SDL_AUDIODRIVER="${SDL_AUDIODRIVER:-pulseaudio}"
  export SDL_VIDEO_WAYLAND_WMCLASS="${SDL_VIDEO_WAYLAND_WMCLASS:-dotnet}"
  export SDL_APP_ID="${SDL_APP_ID:-dotnet}"
  export MALI_WAYLAND_AFBC="${MALI_WAYLAND_AFBC:-0}"
fi

# Auto-enable native OpenGL ES on libmali / GLES-only GPUs (leave DesktopGL on Mesa Panfrost)
if [ -z "${MONOGAME_GLES:-}" ]; then
  if [ -d /sys/module/mali_kbase ] || [ -c /usr/lib/libGL.so.1.7.0 ] || [ ! -f /usr/lib/libGL.so.1 ]; then
    export MONOGAME_GLES=1
  fi
fi

[ -n "${sdl_controllerconfig:-}" ] && export SDL_GAMECONTROLLERCONFIG="${SDL_GAMECONTROLLERCONFIG:-$sdl_controllerconfig}"
if [ -z "${SDL_GAMECONTROLLERCONFIG_FILE:-}" ] && [ -f "$controlfolder/gamecontrollerdb.txt" ]; then
  export SDL_GAMECONTROLLERCONFIG_FILE="$controlfolder/gamecontrollerdb.txt"
fi

export LD_LIBRARY_PATH="$GAMEDIR/libs.aarch64:$GAMEDATA${LD_LIBRARY_PATH:+:$LD_LIBRARY_PATH}"
export XDG_DATA_HOME="$GAMEDIR/savedata"
export XDG_CONFIG_HOME="$GAMEDIR/savedata"
mkdir -p "$GAMEDIR/savedata" "$GAMEDATA/saves"

[ -f "$GAMEDIR/port.env" ] && source "$GAMEDIR/port.env"

GAME_ARGS=(-nosteam -noepic -nomigration)
if [ -n "${DISPLAY_WIDTH:-}" ] && [ -n "${DISPLAY_HEIGHT:-}" ]; then
  GAME_ARGS+=(-width "$DISPLAY_WIDTH" -height "$DISPLAY_HEIGHT")
fi
if [ -n "${YUPPIE_EXTRA_ARGS:-}" ]; then
  # shellcheck disable=SC2206
  GAME_ARGS+=($YUPPIE_EXTRA_ARGS)
fi

if [ -n "${GPTOKEYB2:-}" ] && [ -f "$GAMEDIR/yuppie.ini" ]; then
  $GPTOKEYB2 "dotnet" -c "$GAMEDIR/yuppie.ini" &
fi
type pm_platform_helper >/dev/null 2>&1 && pm_platform_helper "$DOTNET_BIN"

cd "$GAMEDATA" || exit 1
echo "Launching: $DOTNET_BIN game.dll ${GAME_ARGS[*]} (MONOGAME_GLES=${MONOGAME_GLES:-0})"
"$DOTNET_BIN" "$GAMEDATA/game.dll" "${GAME_ARGS[@]}"
rc=$?
echo "Yuppie Psycho exited ($rc)"

type pm_finish >/dev/null 2>&1 && pm_finish
exit $rc
