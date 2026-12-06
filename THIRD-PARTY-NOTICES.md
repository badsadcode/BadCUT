# Third-party notices

BadCUT itself is licensed under the **GNU GPL, version 3 or later** (see `LICENSE` and `COPYRIGHT.md`). Everything
below keeps its own licence; all of them are compatible with distributing BadCUT under the GPL.

## FFmpeg (bundled in release builds, `ffmpeg/` folder)

Release zips include an unmodified **GPL** build of FFmpeg from <https://github.com/BtbN/FFmpeg-Builds>
(the exact download URL is in `ffmpeg/FFMPEG-SOURCE.txt`, the licence text in `ffmpeg/FFMPEG-LICENSE.txt`).

* BadCUT runs FFmpeg as **separate executables** (`ffmpeg.exe`, `ffprobe.exe`) for probing and export, **and** (since
  Milestone 2) loads FFmpeg's **shared libraries** (`avcodec-63.dll` etc.) into its own process for real-time decoding
  (`BadCut.Decode`, via FFmpeg.AutoGen). Loading a **GPL** FFmpeg build in-process means a distributed BadCUT is a
  combined work for GPL purposes. **Settled (2026-12-03): BadCUT is GPL-3.0-or-later**, so shipping the GPL build
  (FFmpeg's GPL build is GPLv3-compatible) is fine.
* FFmpeg source code is available from <https://ffmpeg.org> and the build scripts from the BtbN repository above.
* The GPL build includes x264/x265 (GPL). We keep it. Obligations when distributing a build: include the licence texts
  (`LICENSE`, `ffmpeg/FFMPEG-LICENSE.txt`) and make the corresponding source available: BadCUT's is this repository at the
  matching commit; FFmpeg's is the exact upstream release named in `ffmpeg/FFMPEG-SOURCE.txt` plus BtbN's build scripts.
* Codec patents (H.264/HEVC/AAC) are a separate question from copyright licences; get advice before commercial distribution.

## FFmpeg audio filter algorithms (ported code, `src/BadCut.Timeline/AudioEffects.cs`)

The live mixer runs BadCUT's audio effects with algorithms ported from FFmpeg's `libavfilter/af_biquads.c` (EQ),
`af_sidechaincompress.c` (compressor) and `af_agate.c` (noise gate), plus `hermite.h`, so live playback matches the
export sample for sample. LGPL-2.1-or-later, © the FFmpeg developers (<https://ffmpeg.org>); combined here under
BadCUT's GPL-3.0-or-later, which the LGPL permits.

## whisper.cpp and Whisper models (auto-captions, optional `whisper/` folder)

- whisper.cpp (ggml-org/whisper.cpp), MIT licence, © The ggml authors. Used as a separate program (`whisper-cli.exe`),
  not linked. Development builds use release b5907 (`whisper-bin-x64.zip`, SHA-256 ecca07b2…db582b).
- Speech model `ggml-large-v3-turbo-q5_0.bin` (huggingface.co/ggerganov/whisper.cpp, SHA-256 39422170…ffa7e2):
  converted from OpenAI's Whisper weights, MIT licence, © OpenAI.
- Neither is in the repository; nothing is uploaded anywhere: recognition runs on the user's PC.
- One-click install (Tools › Auto-captions, first time): BadCUT downloads exactly these two files, only after the user
  says yes, from github.com/ggml-org/whisper.cpp (release b5907) and huggingface.co/ggerganov/whisper.cpp, into
  a folder the user picks (suggested: `%LOCALAPPDATA%\BadCUT\whisper`), and refuses any file whose SHA-256 differs from the one pinned in
  `src/BadCut.Playback/WhisperInstaller.cs`.

## .NET runtime

Release builds are self-contained and include the .NET 10 runtime and WPF — MIT licence, © .NET Foundation and Contributors.

## Test & sample media

All sample and test media are generated procedurally by FFmpeg filters (mandelbrot, gradients, life, cellauto,
aevalsrc, anoisesrc) at build time. They contain no third-party content and are dedicated to the public domain (CC0).

## NuGet packages

* **FFmpeg.AutoGen** 9.0.1.1 (MIT, © Ruslan Balanukhin): generated C# bindings to the FFmpeg libraries, used by
  `BadCut.Decode`. Its major version must match the FFmpeg DLLs' (FFmpeg 9 → avcodec-63).
* **Vortice.Direct3D11 / Vortice.DXGI / Vortice.D3DCompiler** 3.8.3 (MIT, © Amer Koleci and contributors) and their
  dependency **SharpGen.Runtime** (MIT): C# bindings to Direct3D 11 and Windows' HLSL compiler, used by `BadCut.Gpu`.
* **NAudio.Wasapi / NAudio.Core** 2.4.0 (MIT, © Mark Heath and contributors): WASAPI audio output for live
  playback (`BadCut.Playback`). (3.x replaces WasapiOut with a new player API; not adopted yet.)
* Tests only: xUnit (Apache-2.0), Microsoft.NET.Test.Sdk (MIT).
