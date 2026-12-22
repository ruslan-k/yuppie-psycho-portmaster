# Third-Party Licenses

This repository contains only original build scripts, IL patchers, and the OpenAL audio bridge (`MIT License`).
Building a complete port uses or compiles the following open-source components:

- **FNA Theorafile** (`libtheorafile.so`) — zlib License
  https://github.com/FNA-XNA/Theorafile
  Includes vendored `libogg`, `libvorbis`, and `libtheora` (BSD-3-Clause, Xiph.Org Foundation).
- **Mono.Cecil** (build-time IL patcher dependency) — MIT License
  https://github.com/jbevain/cecil
- **OpenAL Soft** (system library on PortMaster CFWs) — LGPL-2.0-or-later
  https://openal-soft.org/
- **NVorbis** (shipped with the user's game files) — MIT License
  https://github.com/NVorbis/NVorbis
- **MonoGame Framework** (shipped with the user's game files, patched locally during build for GLES) — MS-PL
  https://github.com/MonoGame/MonoGame
- **.NET 8 Runtime** (`dotnet-8.0.*.squashfs` via PortMaster) — MIT License
  https://github.com/dotnet/runtime

**Yuppie Psycho** and all its game assets, levels, audio, videos, and game code are © Baroque Decay / Neon Doctrine. No copyrighted game files are included in this repository.
