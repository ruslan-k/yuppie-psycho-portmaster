# Yuppie Psycho: Executive Edition — Native ARM64 PortMaster Port

A 100% open-source, native Linux ARM64 PortMaster build setup for **Yuppie Psycho: Executive Edition (`v3.0.32+`)** — running directly on `.NET 8.0` ARM64 + native OpenGL ES 3.0 + OpenAL Soft (no Box64/Wine emulation, no proprietary FMOD binaries).

> **Legal notice:** This repository contains **zero** copyrighted game assets, levels, music, videos, or proprietary binaries. You must supply your own legitimately purchased copy of **Yuppie Psycho: Executive Edition v3.0.32+** (Windows GOG or Steam `.NET 8 / MonoGame` build, released December 2025+). Earlier v1/v2 libGDX/AOT builds are not supported.

---

## How It Works

Unlike older v1/v2 releases of *Yuppie Psycho* (which used AOT-compiled Java/libGDX), **v3.0.32+** is built on managed **.NET 8.0** + **MonoGame 3.8.3 (DesktopGL)** with GLSL ES-ready shaders (`#ifdef GL_ES`) in `content/effect-gl/*.xnb`.

This port makes the game run natively on ARM64 Linux handhelds with four clean, open-source components:

1. **Native OpenGL ES 3.0/2.0 MonoGame Patch (`tools/YuppiePatcher`)**
   - Uses `Mono.Cecil` to add an opt-in `MONOGAME_GLES=1` mode to the user's `MonoGame.Framework.dll` (auto-enabled by the launcher on `libmali` / GLES-only GPUs, while leaving standard DesktopGL intact on Mesa Panfrost).
   - Requests an SDL2 OpenGL ES 3.0 context (`SDL_GL_CONTEXT_PROFILE_ES`), sets `GL.BoundApi = RenderApi.ES`, loads `glClearDepthf`, fixes `"OpenGL ES X.Y"` version parsing, enables FBO capability detection, and guards desktop-only calls (`glPolygonMode`, `glDrawBuffer`, `GL_TEXTURE_LOD_BIAS`, `GL_TEXTURE_BORDER_COLOR`).
   - Converts `game.dll` and `Steamworks.NET.dll` PE headers from `win-x64` (`PE32+ AMD64`) to `AnyCPU (ILOnly)` so `.NET 8` CoreCLR loads them natively on `aarch64`.

2. **Open-Source OpenAL + NVorbis Audio Backend (`tools/YuppieAudio`)**
   - Clean C# implementation of `game.sound.ISoundPlayer` replacing proprietary FMOD Core (`fmod.dll`).
   - Uses the system `libopenal.so.1` (OpenAL Soft) and `NVorbis` (already shipped with the game) to stream music (`.dat` Ogg Vorbis with transparent 4-byte `"OggS"` header restoration, seamless intro -> main transitions, looping, chaining, and fades), ambients (with radial distance rolloff), and cached 2D/3D SFX.

3. **Native ARM64 NEON Video Decoder (`tools/theorafile` + `tools/patch_video_xnb.py`)**
   - Cross-compiles upstream open-source [FNA Theorafile](https://github.com/FNA-XNA/Theorafile) (`libtheorafile.so`, zlib license) with ARM64 NEON intrinsics (`glibc 2.31` compatible).
   - `build.sh` downscales the 29 `1920×1080` `.ogv` cutscenes to `640×360` by default (configurable via `--video-scale` / `--keep-videos`) and updates each companion `content/media/video/*.xnb` descriptor to match, reducing port size from ~1.38 GB to ~566 MB and enabling smooth 30 FPS software Theora playback (~15% total CPU on RK3326 Cortex-A35).

4. **Universal PortMaster Launcher (`portmaster/Yuppie Psycho.sh`)**
   - Mounts PortMaster's `dotnet-8.0.*.squashfs` (or `dotnet-9.0.*.squashfs`) runtime automatically.
   - Works across ArchR (Sway/Wayland + `libmali` with `MALI_WAYLAND_AFBC=0`), ROCKNIX, ArkOS, and other 64-bit PortMaster CFWs.
   - Passes `-nosteam -noepic -nomigration` and native display resolution (`-width`, `-height`).

---

## Tested Performance

Verified live on **R36S (2 GB RAM, RK3326 / Mali-G31, ArchR, 640×480 4:3)**:
- **Gameplay & Menus:** Smooth 60 FPS (zero `LOW FPS` warnings), ~14% total CPU, full 4:3 integer `2×` scaling with no UI or dialogue clipping.
- **Video Cutscenes (`640×360` Theora + subtitles):** Smooth 30 FPS playback (~15% total CPU) via ARM64 NEON `libtheorafile.so`.
- **Audio:** Active stereo PipeWire/OpenAL playback; all 591 game audio files (89 `.dat` music tracks + 502 `.ogg` ambient/SFX) verified with `NVorbis`.
- **Memory:** ~215 MiB PSS (~740–760 MiB RAM available after loading all 54 sprite atlases).
- **Package Size:** ~566 MB (down from 1.38 GB original Windows install).

---

## Requirements

### On the Handheld (Target Device)
- 64-bit ARM (`aarch64`) PortMaster-compatible CFW (tested on **R36S 2 GB / ArchR**; compatible with ROCKNIX and other 64-bit CFWs)
- Recommended **2 GB RAM** (or 1 GB RAM + swap/zram — the game loads 54 sprite atlases at startup; ~215 MiB PSS + GPU texture allocations)
- PortMaster **.NET 8 Runtime** (`dotnet-8.0.12.squashfs` or `dotnet-9.0.*.squashfs` installed via PortMaster Runtime Manager)
- System `libSDL2-2.0.so.0` and `libopenal.so.1` (included in standard PortMaster CFWs)

### On Your Build Machine (Linux x86_64/ARM64)
- `.NET 8.0 SDK` (`dotnet`)
- `ffmpeg` (with `libtheora`, unless using `--keep-videos`)
- `innoextract` (only if building directly from a GOG `.exe` installer)
- `zig` (or `aarch64-linux-gnu-gcc`) to cross-compile `libtheorafile.so`, **or** download the prebuilt open-source `libtheorafile.so` from GitHub Releases into `prebuilt/arm64/`

---

## Building the Port

### Option A: From a GOG Windows Installer (`.exe`)
```bash
./build.sh --installer /path/to/setup_yuppie_psycho_executive_edition_v3.0.32_\(64bit\)_\(87631\).exe
```

### Option B: From an Already-Extracted Game Directory (GOG or Steam v3.0.32+)
```bash
./build.sh --game-dir /path/to/YuppiePsycho
```

### Build Options
| Flag | Default | Description |
|---|---|---|
| `--game-dir <dir>` | `./src_win` | Path to extracted Windows v3.0.32+ game files (`game.dll`, `MonoGame.Framework.dll`, `content/`) |
| `--installer <file.exe>` | — | GOG Inno Setup installer to extract automatically via `innoextract` |
| `--out <dir>` | `./dist` | Output directory containing `Yuppie Psycho.sh` and `yuppie-psycho/` |
| `--prebuilt <dir>` | `./prebuilt/arm64` | Directory containing prebuilt `libtheorafile.so` (skips compilation if present) |
| `--video-scale <W:H>` | `640:-2` | FFmpeg scale filter for `.ogv` cutscenes (`640:-2` -> `640×360`) |
| `--keep-videos` | off | Keep original `1920×1080` `.ogv` cutscenes (recommended only on faster SoCs) |
| `--video-quality <1-10>` | `6` | Theora visual quality for transcoded cutscenes |
| `-j, --jobs <N>` | `nproc` | Parallel FFmpeg workers |

Transcoded videos are cached in `build_cache/` so subsequent rebuilds complete in ~3 seconds.

Verify the build before copying to your handheld:
```bash
./tools/verify_portmaster.sh
```

---

## Installing on Your Handheld

1. Make sure `.NET 8` runtime (`dotnet-8.0.*.squashfs`) is installed in PortMaster (`PortMaster -> Options -> Runtime Manager -> dotnet-8.0.12.squashfs`).
2. Copy the contents of `dist/` into your device's `ports/` folder:
   - `Yuppie Psycho.sh` -> `<ports>/Yuppie Psycho.sh`
   - `yuppie-psycho/` -> `<ports>/yuppie-psycho/`
3. Launch **Yuppie Psycho** from your Ports menu.
4. Saves are stored locally in `<ports>/yuppie-psycho/gamedata/saves/`, and logs in `<ports>/yuppie-psycho/log.txt` and `<ports>/yuppie-psycho/gamedata/log_game.txt`.

---

## Configuration Overrides (`port.env`)

Edit `<ports>/yuppie-psycho/port.env` to override runtime options:
- `MONOGAME_GLES=1` — Native OpenGL ES 3.0 (auto-enabled on `libmali` GPUs)
- `MONOGAME_GLES=2` — Native OpenGL ES 2.0
- `MONOGAME_GLES=0` — Desktop OpenGL 2.1 (auto-selected on Mesa Panfrost)
- `YUPPIE_EXTRA_ARGS="-novideo"` — Disable video cutscenes if desired

---

## License

Original build scripts, `YuppiePatcher`, and `YuppieAudio` are licensed under the **MIT License** (see [LICENSE](LICENSE)). Third-party open-source dependencies are listed in [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md).
