# Third-party notices

## FFmpeg (bundled in release builds, `ffmpeg/` folder)

Release zips include an unmodified **GPL** build of FFmpeg from <https://github.com/BtbN/FFmpeg-Builds>
(the exact download URL is in `ffmpeg/FFMPEG-SOURCE.txt`, the licence text in `ffmpeg/FFMPEG-LICENSE.txt`).

* NoorCut runs FFmpeg as **separate executables** (`ffmpeg.exe`, `ffprobe.exe`); it does not link FFmpeg into its own code.
* FFmpeg source code is available from <https://ffmpeg.org> and the build scripts from the BtbN repository above.
* The GPL build includes x264/x265 (GPL). Shipping it is fine alongside NoorCut, but **before any public/commercial
  distribution** decide between (a) keeping the GPL build and honouring the GPL source-offer obligations for it, or
  (b) switching to an LGPL build (loses the x264/x265 software encoders; hardware encoders and others remain).
  This is tracked in docs/ROADMAP.md.
* Codec patents (H.264/HEVC/AAC) are a separate question from copyright licences; get advice before commercial distribution.

## .NET runtime

Release builds are self-contained and include the .NET 8 runtime and WPF — MIT licence, © .NET Foundation and Contributors.

## Test & sample media

All sample and test media are generated procedurally by FFmpeg filters (mandelbrot, gradients, life, cellauto,
aevalsrc, anoisesrc) at build time. They contain no third-party content and are dedicated to the public domain (CC0).

## NuGet packages

Tests only: xUnit (Apache-2.0), Microsoft.NET.Test.Sdk (MIT). The application itself has no NuGet dependencies.
