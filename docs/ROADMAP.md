# Roadmap

Honest status. ✅ done · 🟡 partial/interim · ⬜ not started.

## Agreed direction (Tom, 2026-12-02)

Keep the Vegas feel, fix what drives Vegas users away (GPU support tied to buying new versions, crashes), borrow good
ideas elsewhere, and stay friendly to beginners and modest PCs (a friend editing in Blender's sequencer is a target user).

**Next, in order:** ~~titles on the GPU~~ ✅ (every timeline plays live) · ~~Trimmer~~ ✅ (preview a file, mark in/out,
drag the part in) · NoorVox voice import (idea only: agree a versioned file interchange first, NoorVox's formats will
change) · ~~auto-ducking~~ ✅ (music dips under voice) · ~~offline auto-captions~~ ✅ (whisper.cpp) · ~~first Vegas-style effects~~ ✅
(per clip: blur, sharpen, LUT, vignette, glow, shake; per-track effects still to come). Remaining M2 steps fit in between as needed.

**Queue agreed with Tom (2026-12-06), in this order:** ✅ live audio meters · ✅ audio effects (EQ, compressor,
noise gate, per clip and per track, presets) · ⬜ **video masks** (Tom's request: shapes and freehand masks with feather,
invert and keyframes, to hide, reveal or effect just part of the picture; plus the other video tools Tom has in mind) ·
⬜ one-click captions engine download · ⬜ voice-over recording · ⬜ hardware video decoding · ⬜ surviving a GPU driver
reset · ⬜ plugin groundwork (licence exception + effect plugin interface) · ⬜ polish (stretch keyframes, opposite-edge
stretch, track "fx" badge, build warnings, audio spectrum in Scopes).

**Tom's wishlist batches (2026-12-03):** ✅ batch 1 (portrait thumbnails, foldable Inspector, track colours, fade
curves, any font) · ✅ batch 2 (title renderer with gradient/shadow/glow/box, text animations incl. typewriter, saved
title styles, on-preview move/scale/stretch/rotate handles, Vegas-style effects & generators gallery) · ✅ batch 3 (colour
wheels: lift/gamma/gain; track effects) · ✅ batch 4 (panels in their own windows,
for a second monitor).

**Requested by Tom (2026-12-03, from Vegas screenshots):**
- ✅ **Render window with the nerd numbers** (done 2026-12-03): elapsed, estimated time left and finish time (clock), average and current
  render fps, speed (× real time), frame N of M, current bitrate and file size, encoder used. Optional live picture of
  the frame being rendered (toggle, off when it would slow the render).
- ✅ **Event Pan/Crop** (done 2026-12-03): crop and frame a clip on a canvas (drag the frame, keep shape), keyframeable.
- ✅ **Keyframe lane** (done 2026-12-03): in the Pan/Crop window and in the Inspector (Position, Scale, Rotation,
  Opacity, Colour, Pan/Crop; Volume and Pan for audio). Effects get a row when they arrive.
- ✅ **Custom export settings** (done 2026-12-03): a "Customize" page per template (frame size, rate, profile, bitrate mode and rates,
  two-pass, keyframe interval, audio format) and saving it as your own template.

**Fixed 2026-12-03:** a second BadCUT no longer "recovers" (or deletes) a running one's autosave.

**Ideas list:** track volume/pan envelopes · audio track FX (EQ, compressor, gate) · Event Pan/Crop window · nested
projects · silence removal / jump cuts · beat markers on music · Shorts safe-zone overlay · speed ramps, freeze frame,
flash/glitch transitions, cinematic bars · proxies · scopes · "New Short / New Trailer" starters · undo history panel ·
generate a voice line via NoorVox · optional, opt-in AI assistant.

## Milestone 1 — "the loop works" (this release)
✅ Rational/flick time, project model, snapshot undo/redo with transactions
✅ Edit ops: split, trim, ripple (scoped, lock-protected), roll, slip, slide, move, duplicate, copy/paste, insert gap, overwrite
✅ Crossfades by overlap, fade handles, opacity/gain lines, speed/reverse, keyframes (linear/hold/smooth/bezier)
✅ Save/load/migrate, atomic save, backups, autosave, crash recovery, relative paths, relink, collect media
✅ FFmpeg probe, thumbnails, waveforms, cache with invalidation + clean command
✅ Export: containers/codecs/presets, HW-encoder detection with real test encodes, queue, cancel, validation, batch regions
✅ Titles (drawtext), solid colours, markers, regions, loop range
✅ WPF shell: timeline, inspector, mixer, bins, palette, shortcuts, full-screen preview
🟡 Preview: exact frames while paused + prerendered playback (not real-time compositing)
🟡 Audio mixer: volume/pan/mute/solo; offline loudness analysis + normalized export ✅; live meters (peak/RMS/hold per track + master, live LUFS, header bars) ✅ 2026-12-06
✅ Vegas-style looping past media end, speed zigzag indicator, Ctrl/Shift multi-select, middle-mouse pan

## Milestone 2 — real-time engine
🟡 Native FFmpeg (libav*) demux/decode via FFmpeg.AutoGen 9 — **CPU decode + frame-accurate seek done** (step 1; pixel-identical to the CLI); D3D11VA/NVDEC hardware decode with per-stage CPU fallback still to do (step 6)
✅ Frame cache with generation IDs, per-file decode workers, protected look-ahead, accurate seek (keyframe → decode forward), B-frame order (step 2; reverse look-ahead later)
🟡 D3D11 compositor **done** (step 3: Fit/Fill/Blur, transform, grading, fades, alpha, rotation metadata; ≈1 level from export; WARP fallback). Step 4 done: paused/scrub preview drawn by the GPU (render thread, latest request wins, per-frame CPU fallback for decode failures; shown via WriteableBitmap — a zero-copy D3DImage surface only if real-time playback needs it). Titles on the GPU done (drawn once by the exporter's drawtext, kept on the GPU, ≈1.5 levels from export). Device-loss handling to do
🟡 WASAPI playback with audio-driven clock **done** (step 5: in-process mixer matched to the export WAV to 16-bit precision; 60 fps, video ~7 ms behind the clock, 0 underruns on Tom's PC). To do: live peak meters (the BS.1770 meter in BadCut.Audio already streams), pitch-preserving speed and reversed audio live, an audio-latency offset for Bluetooth
⬜ Voice-over recording, ducking, audio effect chains (EQ, compressor, limiter, gate, reverb, delay, de-esser, NR)
⬜ Proxies (auto/on-demand), background prerender of complex regions

## Milestone 3 — BadFX & finishing
⬜ HLSL effect API with typed params/presets, sandboxed shader failures
⬜ Curves, wheels, LUT (.cube), blur/sharpen/glow/vignette/grain/CA/pixelate/lens/shake, VHS/CRT/old film/glitch/PS1
⬜ Masks (rect/ellipse/polygon, feather), chroma key, blend modes, perspective
✅ Scopes: waveform, RGB parade, vectorscope, histogram, measured on the composited GPU frame (2026-12-03) · ⬜ audio spectrum
⬜ Wipes and other transitions with easing curves
⬜ Freeze frame, variable speed curves, frame blending / optical flow (labelled quality modes)

## Milestone 4 — quality of life
⬜ Nested sequences / compound clips (recursion-safe), alternative takes
⬜ Scene-change & silence detection with editable proposed cuts, optional whisper.cpp transcription
⬜ Subtitles (SRT/VTT import/export, burn-in, soft subs)
⬜ Dockable/detachable panels & workspace presets, light theme, in-app shortcut editor, recent-project thumbnails
⬜ Smart rendering / stream copy when provably safe
⬜ Validated HDR workflow

## Distribution checklist (before any public release)
✅ BadCUT's licence: **GPL-3.0-or-later** (Tom, 2026-12-03). Name and logo stay with Bad Ideas Works (COPYRIGHT.md)
✅ FFmpeg: keep the GPL build (x264/x265 included); obligations listed in THIRD-PARTY-NOTICES.md
✅ Release zips carry SOURCE.txt (this build's commit) next to ffmpeg/FFMPEG-SOURCE.txt, plus LICENSE and COPYRIGHT.md
⬜ Code signing, installer (optional — the zip already works)
