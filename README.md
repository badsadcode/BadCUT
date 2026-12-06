<p align="center"><img src="docs/badcut-logo.png" alt="BadCUT" width="560"></p>

# BadCUT

**A non-destructive video editor for game trailers, devlogs and everyday cuts.** Windows · C#/.NET 10 · WPF · FFmpeg.
A Bad Ideas Works production — *where bad ideas receive suspiciously serious engineering.*

![BadCUT running on Windows (CI smoke-test screenshot)](docs/screenshot-windows.png)

> **Status: v0.5.0 (alpha).** Edit, play in real time on the GPU, export. Titles, effects, captions and a gallery are in;
> see [What works today](#what-works-today), the [roadmap](docs/ROADMAP.md) and [the story so far](docs/site/index.html).
>
> **Licence:** free software under the [GNU GPL v3 or later](LICENSE). The BadCUT name and logo stay with Bad Ideas Works
> ([details](COPYRIGHT.md)).

## Download

Every push to `main` builds a ready-to-run zip on GitHub Actions:
**Releases → `nightly` → `BadCUT-win-x64.zip`**. Unzip, run `BadCUT.exe`. No installer, no .NET install, no login.
FFmpeg and a sample project (`Samples/Northern Frontier (Demo).badcut`) are included.

## What works today

| Area | Status |
|---|---|
| Projects | New / open / save / save-as, versioned `.badcut` JSON, **atomic saves** + 3 rotating backups, autosave + crash recovery, relative paths (move the folder, it still opens), relink missing media, collect-media archive |
| Media | Import via FFmpeg probe (MP4/MOV/MKV/AVI/WebM, H.264/HEVC/AV1/ProRes/DNxHR…, WAV/FLAC/MP3/AAC, PNG/JPEG/TIFF/EXR), container vs codec shown separately, **multi-track audio** (OBS mix/game/mic streams each land on their own linked audio track), VFR detection, alpha, HDR flagged, bins/search/tags/favorites/unused/missing, cached thumbnails + waveforms |
| Trimmer | Vegas-style: double-click a file (or right-click a clip › Open in Trimmer) to watch and hear it in its own tab, mark **In/Out** (I/O) on its waveform strip, then **A** puts just that part at the playhead (all its audio streams, linked), or drag the picture onto the timeline. Marks are remembered per file for the session; what the Trimmer shows is what lands on the timeline |
| Timeline | Multiple video/audio tracks, mute/solo/lock/hide/height, drag from bin or Explorer, linked A/V, Ctrl/Shift multi-select, Vegas-style looping past media end (with notches), speed zigzag, middle-mouse pan, split (S), trim, ripple (with scope + locked-track protection), roll, slip, slide, move across tracks, snapping, copy/paste/duplicate, markers, named regions, Vegas-style **time selection** (drag the ruler's top bar, double-click a clip; Q loops it, Export renders just it by default), zoom around cursor |
| Fades & crossfades | Fade handles on clip corners, overlap = crossfade (video dissolve / equal-power audio), opacity & gain lines you drag directly on the clip. **Six fade curves** (Linear, Smooth, Equal power, Fast, Slow, Sharp), set separately for fade-in and fade-out (right-click a clip or the Inspector), drawn on the clip in their real shape, identical in preview and export |
| Speed | 0.05×–20×, Ctrl-drag edge to stretch, reverse, pitch-preserving audio |
| Framing | **Fit** (whole picture, bars), **Fill** (cover the frame, crop) or **Blur** (whole picture over a blurred, darkened copy of itself) for clips of a different shape — e.g. 16:9 gameplay in a vertical Short. Project default + per-clip override; Position X/Y pans a filled clip (keyframeable) and moves only the sharp picture in Blur mode |
| Pan/Crop | Vegas-style **Event Pan/Crop** window (right-click a clip or the Inspector button): drag a frame over the picture to crop, Keep shape, presets (frame shape, 16:9, 9:16, 1:1, 4:5), and a **keyframe lane** to animate it: pan-and-zoom (Ken Burns) that glides sub-pixel in the export too |
| Effects pack (BadFX) | Per clip, in any order, each switchable and fully keyframeable (lane rows): **Gaussian blur, Sharpen, Vignette, LUT (.cube), Glow, Camera shake**. Every effect is tested GPU preview vs export (within ~1–2 levels) and plays live at 1080p60. **Track effects**: put effects on a whole video track once (Inspector, or drop a gallery tile on the track's empty space); they run on every clip after its own |
| Masks | Ellipse, rectangle and **freehand** masks (draw them on the preview), with feather, invert, add / subtract / overlap and keyframes. A clip's masks either **cut the picture** (round picture-in-picture, spotlight, split screen) or **limit its effects** (blur a face or a number plate). Edit them on the preview: move, size, rotate, drag points. Preview and export use the same mask image |
| Effects | Transform (position, scale, rotation, opacity), colour (exposure, contrast, saturation, temperature, tint) — all **keyframeable** (linear / hold / smooth / bezier), with a **keyframe lane** in the Inspector (pick a row, + to animate, drag ◆ to retime); every keyframed colour control now exports animated too. **Colour wheels**: lift / gamma / gain (shadows, midtones, highlights), each with a colour puck and a brightness slider, matched preview to export |
| Titles | Drawn by Windows' own text engine, the same picture in preview and export: **any installed font**, bold/italic, alignment, letter & line spacing, **gradient fill**, true outline, soft shadow (colour, angle, distance, blur), **glow**, rounded box. **Animations** (fade, slide up / from the side, pop, **typewriter**), written as ordinary keyframes you can tweak. **Save your own styles** and reuse them in any project |
| Gallery | Effects & Titles tab, Vegas-style: categories with search and ★ favourites, **thumbnail tiles** for 12 title looks, 10 solid colours, 15 effect presets and 8 colour looks. Effect tiles show **your own clip** rendered through the export path. Click to use, or drag onto the timeline |
| On-preview handles | Select a clip or title and drag it on the preview: move (snaps to centre, Shift = one axis), corners scale, sides **stretch** (new Width/Height), the knob rotates (Shift = 15° steps). Undoable, keyframe-aware, identical in export |
| Captions | **Offline auto-captions** (Tools › Auto-captions, Ctrl+Shift+T): whisper.cpp listens to the speech tracks on this PC (nothing uploaded; auto-detects English, Polish and ~90 more), captions are cut at punctuation and balanced, your spellings are enforced ("BadCUT", "Nerah"), and they land as editable title clips on a Captions track. SRT export / import. **One-click setup:** the first time, BadCUT offers to download the speech engine itself (583 MB, shown with sources and licences first) into **any folder you choose**, or uses a folder that already has it (Tools › Speech engine), checks every file against a pinned fingerprint and resumes an interrupted download |
| Storage | **Tools › Storage**: one folder on any drive for everything BadCUT keeps for itself (working files, cache, autosaves, logs), shown with sizes; moved at the next start, nothing deleted that isn't BadCUT's own. Only the tiny settings file stays in %APPDATA% |
| Audio | Clip gain/pan, track volume/pan, master, mixer panel; **auto-ducking** (Ctrl+Shift+D: the music dips under the voice, written as ordinary volume keyframes you can see and drag; preview and export match to −80 dB); **EBU R128 loudness analysis** (integrated LUFS, LRA, true peak — our own BS.1770 meter, verified against FFmpeg) and **loudness-normalized export** (−14/−16/−23/−24 LUFS with true-peak ceiling; optional peak limiter, up to 6 dB, so streaming targets are actually reached, with the amount reported). **Live meters** while playing: peak, average and hold per track and master, a clip light, live loudness (momentary / short-term / integrated LUFS) and level bars on the timeline's track headers, timed to what you hear. **Audio effects**: EQ (low cut, bass, mid, treble), compressor and noise gate on clips or whole tracks, with presets (Clear voice, Podcast voice, Phone call, Leveller, Silence the hum…); live playback runs FFmpeg's own algorithms, so it sounds exactly like the export |
| Export | MP4 H.264/HEVC/AV1, WebM VP9/AV1, MOV ProRes (incl. 4444 alpha) / DNxHR, FFV1 MKV, PNG sequence, WAV/FLAC/MP3 (audio-only: one mixed file, **stems** = one file per audio track that add up to the mix, or both); **Extract audio** from any file (right-click media: each OBS track its own file, untouched or as WAV/FLAC/MP3); presets (YouTube 1080p/4K, trailer 1080p60, vertical, Discord 10 MB, archival) and **your own templates** (Save as template…); Advanced: encoder speed, peak bitrate (VBR), **two-pass** (target sizes land within a few %), keyframe interval, 8/10-bit colour, sample rate, mono/stereo; **hardware encoders are tested for real** (NVENC/AMF/QSV) with honest software fallback; render queue with a **render window** (time left, finish time, average and current fps, speed, frame N of M, size, projected size, bitrate, encoder; optional live picture of the frame being rendered), cancel, renders to a temp file and never silently overwrites; output duration validated |
| Preview | **Real-time playback**: the sound card's clock drives the playhead and the GPU draws each frame (60 fps, video within ~1 frame of the audio clock), no prerender. Paused and scrubbing: GPU frames, matched to export within ~1 level. Titles included: each is drawn once by the exporter's own text renderer, then moved, faded and composited on the GPU |
| Scopes | **Waveform, RGB parade, vectorscope** (75 % targets, skin-tone line) and **histogram**, any of them at once, measured on the frame the preview shows (the export's picture), live while playing. Best in its own window on a second monitor |
| UI | Dark graphite theme, command palette (Ctrl+Shift+P), Vegas-style shortcuts (customisable JSON), context menus, pop-out preview window (move/resize anywhere, remembered) and full-screen preview on a 2nd monitor. **Panels in their own windows**: drag a panel's tab out (or right-click it, or View › Panels) to put Media, Effects & Titles, Inspector, Mixer, Trimmer… on your second monitor; close the window to put it back. Remembered between sessions; a panel whose monitor is gone comes back on screen |

**Not yet (and not faked):** hardware decode, live meters, scopes, more BadFX effects (VHS, chroma key, masks…), masks/keying, nested sequences, proxies, transcription, subtitles. See [docs/ROADMAP.md](docs/ROADMAP.md).

## Build & run

Requirements: Windows 10/11 x64, the .NET 10 SDK (pinned by global.json), and the FFmpeg **9.x shared** build (DLLs + `ffmpeg.exe`/`ffprobe.exe`). In-process decoding needs the DLLs; a static FFmpeg on PATH only covers probing and export.

```powershell
git clone https://github.com/badsadcode/BadCUT
cd BadCUT
./build/get-ffmpeg.ps1 -Destination .ffmpeg     # pinned FFmpeg 9 shared build; the app and tests find .ffmpeg/ in a checkout
dotnet run --project src/BadCut.App
```

Tests (also run on Linux — the core is UI-free):

```bash
dotnet test tests/BadCut.Tests
```

Integration tests generate real media with FFmpeg (60 fps, 29.97 fps MKV, VFR, ProRes 4444 alpha, stills, WAV) and render/measure real exports (A/V sync, crossfade pixels, exact durations). Set `BADCUT_REQUIRE_FFMPEG=1` to fail instead of skip when FFmpeg is missing.

Sample project + rendered demo trailer:

```bash
dotnet run --project tools/BadCut.SampleGen -- ./Samples --render
```

## Repository map

```
src/BadCut.Core       time (rational/flicks), domain model, JSON format, undo/redo   — no UI, no FFmpeg
src/BadCut.Timeline   edit operations, snapping, deterministic timeline evaluation
src/BadCut.Project    save/load/migrate, backups, autosave/recovery, relink, collect
src/BadCut.Decode     in-process decoding (FFmpeg libs via FFmpeg.AutoGen): frame-accurate seek, exact flick timestamps,
                      memory-budgeted frame cache + per-file decode workers with scrub cancellation and look-ahead — M2 engine
src/BadCut.Gpu        D3D11 compositor (M2): layers drawn on the GPU with the exporter's maths, tested against export frames
src/BadCut.Playback   live playback: in-process audio mixer (matched to export) + WASAPI output whose clock drives the playhead
src/BadCut.Audio      loudness meter (BS.1770-4 / EBU R128 / true peak) — pure DSP, reused by the future real-time meters
src/BadCut.Media      FFmpeg location, probing, thumbnail/waveform cache, encoder detection
src/BadCut.Export     filter-graph compiler, export runner + queue, frame renderer, presets
src/BadCut.App        WPF shell: timeline, inspector, preview, mixer, dialogs
tests/BadCut.Tests    unit + real-media integration tests
tools/BadCut.SampleGen  procedural CC0 sample media + demo project
docs/                  architecture, roadmap, user docs, devlog site
```

More: [Architecture](docs/ARCHITECTURE.md) · [Roadmap](docs/ROADMAP.md) · [Milestone 2 plan](docs/MILESTONE-2-PLAN.md) · [Shortcuts](docs/user/SHORTCUTS.md) · [Getting started](docs/user/GETTING-STARTED.md) · [Devlog](DEVLOG.md) · [Third-party notices](THIRD-PARTY-NOTICES.md)

## Licence

BadCUT is free software: you can use, study, share and change it under the terms of the
[GNU General Public License, version 3 or later](LICENSE). If you share a changed version, it stays under the same
licence and comes with its source. The **BadCUT** and **Bad Ideas Works** names and logos are not covered by the GPL:
please give a modified version its own name ([COPYRIGHT.md](COPYRIGHT.md)). Copyright (C) 2026 Bad Ideas Works.
