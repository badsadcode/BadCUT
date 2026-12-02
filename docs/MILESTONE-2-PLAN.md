# Milestone 2 plan — the real-time engine (to do on Tom's PC)

Goal: press Space and watch the edit play **in real time, at full quality, with sound**, scrub smoothly, and see
live meters. No "Preparing playback…" prerender. Export keeps working throughout.

Why on the PC: this needs a real GPU (D3D11, hardware decode), a real sound card (WASAPI) and real footage
(OBS recordings, phone VFR clips, 4K). None of that exists in the Linux sandbox.

## What already exists and gets reused

* `TimelineEvaluator` — for any time *t*: which clips are visible/audible, their source time (loops included),
  opacity incl. fades/crossfades, transform and colour values. **This is the engine's contract.**
* `ClipTiming`, `AnimatedValue` (keyframes), flick time maths, `EditHistory.Revision` (cache invalidation).
* `LoudnessMeter` (streaming BS.1770) → feed it live samples for real meters.
* The FFmpeg-CLI exporter stays as the export path and as the reference renderer for tests
  ("does the GPU frame match the export frame?").

## Decisions to confirm on the day (check versions/licences then, not from memory)

| Topic | Leaning | Check |
|---|---|---|
| FFmpeg in-process bindings | **Decided 2026-12-02:** `FFmpeg.AutoGen` **9.0.1.1** (now **MIT**, not LGPL) + BtbN **n9.1 shared** (avcodec-63, avformat-63, avutil-61, swscale-10). `build/get-ffmpeg.ps1 -Major 9` pins the DLL major. | Bump both together, never one alone. |
| D3D11 from C# | `Vortice.Windows` (MIT) | Current version; BadCUT targets .NET 10 since 2026-12-02 (.NET 8 support ended Nov 2026) |
| Showing D3D11 in WPF | Start with `D3DImage` + D3D11→D3D9Ex shared surface (no airspace problems, overlays keep working). Fallback: `HwndHost` swap chain (faster, but WPF can't draw over it) | Measure frame time at 1080p60 and 4K on Tom's GPU |
| Audio out | WASAPI shared mode via `NAudio` (MIT) | Latency + reported device position for the clock |
| Shaders | HLSL compiled at build time (fxc/dxc), loaded as bytecode | — |

## Build order (each step ends with something visible and a test)

1. ✅ **Done 2026-12-02 (`BadCut.Decode.VideoDecoder`).** Pixel-identical to the CLI on all fixtures and Tom's OBS
   MP4/MKV + Nerah clips; random access == sequential; 1080p60 CPU decode+BGRA 75–84 fps; random seek median 30–55 ms
   (worst ~100 ms, a 43-min MKV included). Rule: the frame at t is the last with pts ≤ t, t from the container start.
   **Native decode, CPU, one clip.** Open a file with libavformat, decode with libavcodec, accurate seek
   (keyframe → decode forward → exact frame), PTS → flicks. *Test:* frame N via native decode == frame N via the CLI
   exporter (pixel diff), on OBS MKV, phone VFR MP4, 29.97 fps, ProRes alpha.
2. ✅ **Done 2026-12-02 (`FrameCache`, `FrameServer`).** One worker thread + decoder per file, newest request first,
   generation bump cancels stale work, look-ahead window per file (protected from eviction, fair share of the budget).
   Tom's PC: 1080p60 playback 100 % on time at 0.14–0.5 CPU cores; two 1080p60 streams at once 100 % at 0.5 cores
   (first version thrashed: plain LRU evicted the upcoming frames, 9 cores); scrub of a 43-min MKV cancels ~2/3 of the
   requests and lands the exact frame 40–90 ms after release. Forward look-ahead only (reverse later).
   **Frame cache + decode workers.** Bounded queues, one decoder per active clip, generation IDs so a scrub cancels
   stale work, look-ahead in play direction. *Test:* scrub storm doesn't leak or deadlock; memory stays bounded.
3. ✅ **Done 2026-12-02 (`BadCut.Gpu`: `GpuDevice`, `Compositor`, `Placement`).** Vortice 3.8.3 (MIT); HLSL compiled at
   startup by Windows' d3dcompiler_47 (no build step); WARP fallback, so CI (no GPU) runs the same tests. Uploads
   BGRA from the decoder for now (NV12 in-shader conversion comes with hardware decode, step 6). Matches the exporter
   within 0.15–1.6 levels per test case, ≈1.1 on the Nerah projects; 6.5–7.5 ms per 1080p frame incl. upload and
   readback. Making them match found three exporter bugs: Blur blurred colour twice as wide (gblur on 4:2:0), FFmpeg's
   eq uses an integer formula (mirrored exactly in the shader), and swscale's fast RGB→YUV path darkened the channel
   mixer by 3–5 levels (precise flags now where RGB is involved; exports ended up slightly faster). Titles: not yet
   on the GPU (reported, so the preview can fall back).
   **D3D11 compositor.** Upload frames to textures (NV12/P010 → RGB in a shader, Rec.709/601, full/limited range),
   then transform, opacity, colour grade and alpha blend in track order per `TimelineEvaluator`. Titles rendered to a texture.
   *Test:* GPU frame vs export frame within a small tolerance on the demo project.
4. ✅ **Done 2026-12-02 (`GpuPreviewRenderer`, PreviewController).** Paused/scrub frames come from the GPU: one render
   thread, latest request wins (a waiting frame's decode requests are cancelled), project snapshot per edit revision.
   Shown through a reused WriteableBitmap (≈7 ms per 1080p frame incl. read-back), not yet a zero-copy D3DImage: that
   is only worth its complexity if real-time playback (step 5) needs it. Per-frame fallback to the FFmpeg render for
   titles or decode failures; the badge names the path. Playback still uses the prerender until step 5.
   **Preview surface in WPF.** Replace the interim PNG preview with the D3D surface; keep the interim path as the fallback
   with the reason shown ("GPU preview unavailable: …").
5. ✅ **Done 2026-12-02 (`AudioDecoder`, `BadCut.Playback`: `TimelineAudioMixer`, `AudioPlayback`).** Native audio decode
   bit-identical to the CLI (seeks with the same avformat_seek_file call as -ss; counts samples like the CLI). The mixer
   equals the export WAV to 16-bit precision (FFmpeg afade curves/rounding, pan law, loops, varispeed). WASAPI via
   NAudio 2.4.0 (3.x needs .NET 9); feeder thread 300 ms ahead; the device position is the clock. In the app: 576 of
   578 frames shown in 10 s, video 7.4 ms behind the audio clock (worst 18 ms), 0 underruns. Not exact live (reported):
   pitch-preserving speed (varispeed), reverse (silent). Titles: live too (drawn once by drawtext, composited on the GPU; 2026-12-02). Bluetooth latency not compensated.
   **Audio engine.** Mix clips at timeline sample positions (gain, pan, fades, crossfades, speed with tempo), resample
   to the device rate, WASAPI out. **The audio clock drives the playhead**; video drops frames to keep up, never audio.
   Seek = flush + generation bump. *Test:* A/V sync in live playback with the flash+beep clip (camera on screen + mic,
   or loopback capture).
6. **Hardware decode.** D3D11VA (works for NVIDIA/AMD/Intel) with zero-copy into the compositor where formats allow;
   per-codec fallback to CPU with the reason shown in Diagnostics. *Test:* 4K HEVC/AV1 playback CPU vs HW.
7. **Live meters + scopes groundwork.** Peak/LUFS meters in the mixer fed from the mix bus; the composited frame is
   already on the GPU, so the histogram/waveform scopes become cheap compute shaders later (M3).
8. **Device loss & stress.** Driver reset/TDR, GPU switch, sleep/resume, unplugging the audio device mid-play.

## Footage to bring (Tom)

* An OBS recording (MKV, 60 fps, ideally with two audio tracks), a long one (10+ min) too.
* A phone video (variable frame rate), a portrait one.
* Something 4K (HEVC if possible), something 29.97.
* A PNG with transparency, a music track, a voice-over WAV.

## Definition of done for M2

Open the demo + Tom's footage, press Space → plays in real time at full res with synced audio and moving meters;
scrubbing is responsive; editing during playback updates what you see within a frame or two; Diagnostics shows which
stages are on the GPU and why any fell back; export output still matches the preview.
