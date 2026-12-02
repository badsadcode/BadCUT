# Third-party notices

## FFmpeg (bundled in release builds, `ffmpeg/` folder)

Release zips include an unmodified **GPL** build of FFmpeg from <https://github.com/BtbN/FFmpeg-Builds>
(the exact download URL is in `ffmpeg/FFMPEG-SOURCE.txt`, the licence text in `ffmpeg/FFMPEG-LICENSE.txt`).

* BadCUT runs FFmpeg as **separate executables** (`ffmpeg.exe`, `ffprobe.exe`) for probing and export, **and** (since
  Milestone 2) loads FFmpeg's **shared libraries** (`avcodec-63.dll` etc.) into its own process for real-time decoding
  (`BadCut.Decode`, via FFmpeg.AutoGen). Loading a **GPL** FFmpeg build in-process means a distributed BadCUT is a
  combined work for GPL purposes. That makes the licensing decision below more pressing: either release BadCUT under a
  GPL-compatible licence, or load an **LGPL** FFmpeg build for in-process decoding (decoding needs no GPL parts).
* FFmpeg source code is available from <https://ffmpeg.org> and the build scripts from the BtbN repository above.
* The GPL build includes x264/x265 (GPL). Shipping it is fine alongside BadCUT, but **before any public/commercial
  distribution** decide between (a) keeping the GPL build and honouring the GPL source-offer obligations for it, or
  (b) switching to an LGPL build (loses the x264/x265 software encoders; hardware encoders and others remain).
  This is tracked in docs/ROADMAP.md.
* Codec patents (H.264/HEVC/AAC) are a separate question from copyright licences; get advice before commercial distribution.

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
