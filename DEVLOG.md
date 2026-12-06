# BadCUT devlog

The pretty version lives at the GitHub Pages site (`docs/site/`). This is the short version for the repo.

## #1 — 2026-12-02 · "We built a video editor on a Wednesday. Mostly."

**Built:** rational/flick time model, project format with atomic saves + backups + autosave/crash recovery, snapshot
undo/redo with drag transactions, edit operations (split/trim/ripple/roll/slip/slide/crossfade/speed/keyframes),
FFmpeg media probing + thumbnail/waveform cache, real hardware-encoder detection, a filter-graph export engine with
presets/queue/cancel/validation, a WPF editor (timeline, inspector, mixer, bins, palette, shortcuts), a procedural
sample-project generator, Windows CI that builds, tests, launches the app and screenshots it.

**Proved with tests (73):** an hour of 29.97 fps lands on the exact frame; A/V sync survives trim + offset + export
within one frame; a 5 s/60 fps export has exactly 300 frames; crossfade midpoints are actually blended; cancelled
exports leave no files; existing files are never silently overwritten; projects survive save/reload/relocation.

**Bloopers:** titles rendered as opaque black boxes (FFmpeg colour source drops `@0` alpha unless `format=rgba`
follows); computed properties doubled the project file (91 KB → 21 KB); the sync test's beep was 1/8 volume;
loop-region drags weren't undoable (mutation before `Begin`); the "VFR" test clip was CFR.

**Interim / not yet:** preview is exact-frame-when-paused + prerendered playback, not real-time GPU; no meters,
scopes or BadFX effects yet. FFmpeg ≥7 code path (`-/filter_complex`) is exercised by Windows CI, not locally.

**Next:** Milestone 2 — native decode → D3D11 compositor → WASAPI-clocked real-time playback.

**Post-credits blooper (first Windows CI run):** 71/72 green on Windows + FFmpeg 8.1, but animated scale changed the
frame size every frame, which FFmpeg 7+ refuses. Now padded onto a fixed canvas and zoomed with `zoompan` (constant size).

## #2 — 2026-12-02 · "Same editor, worse name. Better name."

**Renamed:** NoorCut → **BadCUT**. The Noor family is for game-asset generators and NoorEngine; BadCUT is Tom's.
Projects are now `.badcut`, settings/cache/logs live under `%APPDATA%\BadCUT` / `%LOCALAPPDATA%\BadCUT`, env vars are
`BADCUT_*`, the future effect library is BadFX. New home: github.com/badsadcode/BadCUT.

**Blooper:** the sample generator wrote `261,63` into FFmpeg expressions on a Polish-locale machine. It now runs
culture-invariant (the editor itself already did).

## #3 — 2026-12-02 · "Where did my microphone go?"

**Built:** multi-track audio. OBS recordings carry several audio streams (mix / game / mic); BadCUT used to keep the
first and quietly drop the rest. Now every stream becomes its own clip on its own audio track, all linked to the
video. Each clip remembers its stream (`AudioStream`), so export, preview, waveforms and loudness use the right one,
and the inspector can switch a clip's source track. Old projects load unchanged (one stream, index 0).

**Proved with tests (7 new, 102 total):** a fixture with three different tones per stream exports each stream at its
own frequency (the test fails if export falls back to the first stream); waveform peaks differ per stream; locked
tracks are skipped; a clip pointing at a stream that no longer exists is skipped, not a crash. Checked on a real
30 s OBS recording: three tracks, mix and game at -18.4 LUFS, mic at -55 LUFS (silent, as it was).

## #4 — 2026-12-02 · "Stick together"

**Built:** visible, usable grouping. G groups any clips (say a video and its music cue), Ctrl+G ungroups (U still
works), and grouped clips wear a chain badge. Ctrl+Shift+G, or the new Groups toolbar toggle, ignores grouping so you
can nudge one clip of a group without breaking it; splits then cut only the selected clip.

**Blooper:** the "bug" was the demo project. Its footage is silent and the music is a separate file, so nothing was
ever grouped. Grouping existed but was invisible, which made it look broken.

## #5 — 2026-12-02 · "Nerah fills the frame"

**Built:** Fit / Fill framing. Fit shows the whole picture with bars (the old behaviour); Fill covers the frame and
crops, and Position X/Y (keyframes included) pans the crop, which turns 16:9 gameplay into a vertical Short.
Project-wide default in the Project panel, per-clip override in Transform, and a Framing submenu for a selection.

**How:** one word in the filter graph: `min` becomes `max` in the fit scale. The overlay that centres and positions
clips already crops whatever spills past the frame.

**Proved with tests (4 new, 112 total):** real exported pixels: a tall clip in 16:9 gets side bars with Fit and
covered edges with Fill; a red|blue wide clip in a vertical frame shows red or blue depending on Position X;
project default vs clip override; round trip. Checked in the app with Tom's Nerah clips.

**Then, same day:** Blur mode. The whole picture sits over a blurred, darkened, frame-filling copy of itself
(blurred at quarter resolution: fast and smooth). Position/scale/rotation move only the sharp picture; fades,
opacity and grading apply to both. The interim engine decodes the clip twice for it, about +40% export time on
the clips that need it (55 s of 1080p60: 12.4 s → 18.8 s), and nothing on clips that already match the frame. The GPU
compositor (Milestone 2) will need its own version. Fill now rounds up so a float can't leave a 1 px bar.

## #6 — 2026-12-02 · "Loud enough for Shorts"

**Built:** "Limit peaks to reach the target". Nerah's Short measured −18.6 LUFS with peaks at −2.2: reaching −14
needed +4.6 dB, which would have pushed peaks over the −1 dBTP ceiling, so normalization stopped at −17.3. Now a
lookahead limiter (4× oversampled, so it sees near-true peaks) holds the ceiling while the gain goes all the way.
It's on by default for the streaming targets and off for broadcast, and it's capped at 6 dB: past that BadCUT stops
short and says why rather than squashing the mix. A second measuring pass tops up the small loudness the limiter
takes away. Result: −14.0 LUFS, −1.3 dBTP, peaks limited by up to 3.6 dB, confirmed by FFmpeg's own meter.

**Gotchas caught by tests:** FFmpeg's `alimiter` auto-levels by default (undoing the normalization) and does not
compensate its lookahead by default (audio ~1.5 ms late). Both are set explicitly, and a test fails if either flips.

## #7 — 2026-12-02 · "Milestone 2, step 1: frames, in-process"

**Built:** `BadCut.Decode`. BadCUT now opens video with FFmpeg's libraries inside its own process (FFmpeg.AutoGen 9 +
the FFmpeg 9.1 shared build) and fetches any frame by time: seek to the keyframe before it, decode forward, return
the last frame at or before t. Nearby forward requests just keep decoding (that's playback). Timestamps come out as
exact flicks. The FFmpeg download script now really pins the major (bindings and DLLs must match), and a dev
checkout finds `.ffmpeg/` on its own.

**Proved:** pixel-IDENTICAL to the FFmpeg CLI (not "close": max difference 0) on 60 fps MP4, 29.97 MKV, phone VFR,
ProRes 4444 alpha, and on Tom's OBS recordings and Nerah clips; random seeks return exactly what straight-through
decoding returns (mutation-checked); 1/60 s frames are exact flicks. 15 new tests, 137 total.

**Numbers on Tom's PC (CPU only):** 1080p60 decode + BGRA 75–84 fps; random seek 30–55 ms median, ~100 ms worst,
including a 43-minute MKV. Real time for one stream, but with little headroom for two, which is why GPU colour
conversion (step 3) and hardware decode (step 6) matter.

**Licence note:** loading GPL FFmpeg DLLs in-process raises the stakes of the open "BadCUT licence / GPL vs LGPL
FFmpeg" decision before any public release (THIRD-PARTY-NOTICES).

**Next:** step 2, the frame cache and decode workers.

## #8 — 2026-12-02 · "Milestone 2, step 2: frames on demand"

**Built:** `FrameCache` + `FrameServer`. Every file gets a background worker that owns its decoder; frames land in
one memory-budgeted cache and are found by time (each frame knows the interval it's on screen). Scrubbing bumps a
generation, so older requests are cancelled instead of decoded, and workers serve the newest request first. Playback
gives each file a look-ahead window.

**Blooper (caught by measuring, then by a test):** the first crossfade run on Tom's PC dropped 13 % of frames while
burning 9 CPU cores. Plain LRU eviction threw away the UPCOMING frames: during playback you keep looking at the
frames just played, so those stay "recent", while frames decoded ahead aren't looked at yet. Re-decoding them meant
backward seeks through long OBS GOPs. Now look-ahead windows are protected from eviction and each gets a fair share
of the budget: 100 % on time at 0.5 cores.

**Numbers (CPU only):** 1080p60 playback 100 % on time at 0.14–0.5 cores; two 1080p60 streams at once 100 % at 0.5;
scrubbing a 43-minute MKV lands the exact frame 40–90 ms after release. 16 new tests (153 total), including a
1,200-request scrub storm across 5 files from 4 threads (no deadlock, nothing faulted, memory bounded), repeated 15×.

**Next:** step 3, the D3D11 compositor.

## #9 — 2026-12-02 · "Milestone 2, step 3: the GPU learns to agree"

**Built:** `BadCut.Gpu`, a Direct3D 11 compositor. For any time t it draws what the timeline evaluator says is on
screen: Fit/Fill/Blur, position, scale, rotation, colour grading, fades, opacity, alpha media, phone rotation tags.
Real GPU (RTX 3080) or WARP when there's none (so CI runs it too). 6.5–7.5 ms per 1080p frame.

**The bar:** the GPU must draw what the EXPORTER draws. Each test renders a project both ways and compares pixels.
Now 0.15–1.6 levels apart (of 255), ≈1.1 on the Nerah projects, and a side-by-side looks identical.

**What agreeing dug up (three real exporter bugs):**
- Blur blurred colour twice as wide as brightness: gblur ran on 4:2:0 YUV, whose colour planes are half size. Now
  it blurs in RGB, with steps=4 so it's a real Gaussian.
- FFmpeg's eq filter doesn't use the textbook contrast formula; its integer fast path is k·(Y − 128) + 127. The
  shader now does exactly that.
- swscale's default fast RGB→YUV path darkened anything through the RGB-only channel mixer (exposure, temperature,
  tint) by 3–5 levels. Precise rounding now where RGB is involved, and only there: using it everywhere cost 40 %
  export time. Exports came out slightly faster than before overall.

**Blooper:** I "proved" the darkening was still there. It wasn't: my test's colour reader used the same fast swscale
path. Fixed the reader; the regression test now passes on the fixed exporter and fails on the old one.

**Next:** step 4, putting the GPU frame in the preview window.

## #10 — 2026-12-02 · "Milestone 2, step 4: the preview goes GPU"

**Built:** the paused/scrub preview now comes from the GPU compositor instead of one FFmpeg process per frame.
A render thread owns the GPU; requests are latest-wins (a frame still waiting on the decoder is abandoned when the
playhead moves on), and it reads a project snapshot taken once per edit. A frame with a title, or a file that won't
decode, falls back to the exact FFmpeg render for that frame only, and the preview badge says which path drew it.

**Checked in the app:** dragging the playhead across Tom's Nerah 16:9 blur project updates the picture while the
mouse is still down. One mid-drag frame looked like two images blended: it's the source clip itself dissolving from
a photo studio into the neon alley.

**Not yet:** playback is still the prerendered proxy (real time needs the audio clock, step 5); titles on the GPU.

## #11 — 2026-12-02 · "Milestone 2, step 5: press Space, it just plays"

**Built:** real-time playback. No more "Preparing playback…": the timeline's audio is decoded and mixed in-process
and played through WASAPI, and the sound card's clock drives the playhead; the GPU draws each frame at that time.

**The bar, again:** the live mix must sound like the export. Each test mixes a timeline in-process and compares it
with the exporter's WAV: equal to 16-bit precision for volume, pan, every fade curve, crossfades, a 44.1 kHz source
trimmed at the start, a multi-track recording with a muted track, varispeed. A loop came out bit-identical (and
the test now refuses to "pass" on a silent export, after that one briefly looked too good to be true).

**Bloopers:** FLAC in MKV after a seek was 1.6 ms off the CLI. MKV stores milliseconds, so the frame you land on
decides the alignment; seeking with exactly the CLI's call fixed it (0 samples). And NAudio 3 needs .NET 9; 2.4 works.

**Numbers in the app (Tom's PC, Bluetooth headphones):** 10 s of the Nerah 16:9 blur project: 576 of 578 frames
shown, video 7.4 ms behind the audio clock on average (18 ms worst), 0 audio underruns. Skipping repeat requests on a
144 Hz screen halved the GPU work.

**Not yet:** titles (those timelines use the prerender), pitch-preserving speed and reverse live, live meters,
a Bluetooth latency offset.

## #12 — 2026-12-02 · ".NET 10"

**Moved** every project from .NET 8 (support ended November 2026) to .NET 10 LTS; global.json pins the SDK, CI
installs 10.0.x. Nothing else had to change except the name of a deliberately suppressed WinForms DPI warning
(WFAC010 is WFO0003 now). Same results: 194 tests (GPU tests on WARP too), live playback 577/579 frames with video
9.4 ms behind the audio clock, exports within run-to-run noise of .NET 8.

**Not taken:** NAudio 3. It builds, but deprecates WasapiOut for a new player API; that's its own change, with the
playback measurements redone, not a drive-by upgrade.

## #13 — 2026-12-02 · "Preview, anywhere"

**Built:** Tom's request: the preview in its own window. Shift+F11 (or the new button under the preview) pops it out
into a window you can drag anywhere and resize; it remembers where it was. Double-click or F11 inside it: full
screen on whichever monitor it's on. F11 in the editor: full screen on the monitor BadCUT is NOT on. Esc leaves full
screen, then closes. All shortcuts work from it (Space played the timeline from the pop-out).

**Fixed on the way:** the old full screen mirrored the whole preview panel, badge included. The output window
shows the picture only: the main preview's own bitmap (GPU frames, live playback), or the prerender player.

## #14 — 2026-12-02 · "Every timeline plays live"

**Built:** titles on the GPU, first item of the agreed plan. Each title is drawn ONCE by the exporter's own drawtext
filter (same font, shadow, box, outline; same pixel-format chain) into a transparent image, cached by its settings
and size. The GPU treats it as one more layer: moves, scales, rotates, grades and fades it. Titles don't change
over time, so one image per title is exact. Live playback no longer refuses timelines with titles; it draws every
title ahead before starting.

**Measured:** GPU vs export on title cases: boxed 0.66–1.49 levels; text over video 2.8–3.0 raw (antialiased
edges, checked side by side). In the app (Nerah + two titles, RTX 3080): 600 of 603 frames shown, 0 underruns.

**Fixed on the way:** the first try re-uploaded the 8 MB title image every frame and dropped 23 of 477 frames.
Titles now stay on the GPU while they're in use (up to 8, least recently used goes first).

## #15 — 2026-12-02 · "Just the good bit"

**Built:** the Trimmer, Vegas-style, second item of the agreed plan. A tab next to Preview: double-click a file (or
right-click a clip › Open in Trimmer, which brings the clip's own range as the marks), play and scrub it on a strip
with its waveform, mark In/Out with I/O, then A puts just that part at the playhead (every audio stream, linked) and
moves the playhead to its end, ready for the next bit. Or drag the picture onto the timeline. Marks are remembered
per file for the session.

**How:** no second playback engine. The Trimmer builds a tiny scratch project (the file alone at 0, at its own size
and frame rate) and plays it with the same GPU compositor and audio engine as the main preview, so what it shows is
what lands on the timeline; a test proves it frame by frame (hash-identical). It has its own GPU renderer so it never
fights the main preview for frames.

**Changed:** double-clicking media now opens it in the Trimmer (as in Vegas) instead of adding it at the playhead;
"Add to timeline at playhead" is still on the right-click menu, and dragging from the list works as before.

## #16 — 2026-12-03 · "Music, hush"

**Built:** auto-ducking, third item of the agreed plan. Timeline › Auto-duck music under voice (Ctrl+Shift+D, or
right-click an audio track). Tick which tracks dip (music) and which are the voice; pick how far (−12 dB default) and
how sensitive. BadCUT mixes the voice tracks alone with the live mixer, measures them every 20 ms, finds the talking
(short sounds ignored, pauses under 0.8 s bridged so the music doesn't pump), and writes the dip as volume keyframes:
down 0.3 s before the first word, back up over 0.8 s after the last. Running it again replaces the earlier dip.

**Why keyframes, not a live sidechain effect:** you see the envelope on the clip, can drag any point, Ctrl+Z works,
and the export can't disagree with the preview, which matters more here than a fancy compressor.

**Fixed on the way:** keyframed clip gain only *nearly* matched between preview and export (FFmpeg steps the gain once
per audio frame of whatever size arrived; the live mix changed it every sample). Both now step every 256 samples at the
same points: preview vs export went from 0.02 to 0.000015 (−81 dB), for ducking and any hand-made volume keyframes.

**Checked:** on Nerah with Ambient_Theme on the Music track: 3 stretches of voice found (52 of 55 s, she talks a lot),
the dips visible on the clip, live playback 244/246 frames, 0 underruns.

## #17 — 2026-12-03 · "All the nerd numbers"

**Built:** Tom's render window (from his Vegas wishlist). It opens when a render starts: big percentage, elapsed,
time left, the clock time it'll finish, speed (× real time), frame N of M, average fps and fps right now, file size,
projected final size, bitrate, duplicated/dropped frames, the encoder. "Show the frame being rendered" (remembered)
draws the part being rendered. Hide keeps rendering (click the status bar to bring it back); at the end it offers
Show in Explorer and Play instead of a message box.

**How:** FFmpeg's -progress already sends all of it in blocks; BadCUT used to read two keys. A RenderStatsTracker now
reads whole blocks. Time left blends the average since the start with the last 10 s, so a heavy stretch of the
timeline moves the estimate quickly (tested: a 4× slowdown halfway). The live picture is drawn by the GPU compositor
from the job's own snapshot (same picture as the export within ~1 level), small and at most ~3 per second, so the
encoder doesn't notice; it isn't read back from the encoder.

**Checked:** Nerah ducking, 1080p60 x264 "slow": 3,332 frames in 22 s (2.5× real time); 7 s in, it predicted 17:48:15,
it finished at 17:48:11. Found on the way: a second BadCUT instance recovers the first one's autosave (on the roadmap).

## #18 — 2026-12-03 · "Not dead, just busy"

**Fixed:** opening a second BadCUT while one was running offered the first one's autosave as crash leftovers. Worse,
answering No deleted the running window's autosave, and two windows on one project wrote the same autosave file.
Each running BadCUT now holds a "<session>.lock" open in the autosave folder (Windows releases it on exit AND on a
crash) and puts its session id in its autosave names. Recovery only offers autosaves whose session is gone. A
recovered autosave is kept until this session's own autosave or a real save replaces it, so a second crash can't
lose it. Autosaves from older builds (no session in the name) are still offered.

## #19 — 2026-12-03 · "Ken Burns would approve"

**Built:** Event Pan/Crop, from Tom's Vegas screenshots. Right-click a clip › Pan/Crop… (or the Inspector button):
the whole picture with a frame over the part that's used. Drag inside to pan, corners/edges to crop; Keep shape holds
its proportions; presets for the frame's own shape, 16:9, 9:16, 1:1, 4:5. Underneath, a **keyframe lane**: + adds a
keyframe at the cursor (pinning the start), after which every change sets one; drag diamonds to retime, right-click
for Linear / Smooth / Hold, jump between them. The lane is a generic control, ready for the Inspector and for effects.

**Model:** four keyframeable edges (crop.left/top/right/bottom, % of the upright picture). The cropped part IS the
picture: Fit/Fill/Blur, scale, rotation and position act on it as on any clip, so a frame-shaped animated crop is a
Ken Burns pan-and-zoom. One set of rules (Core.Cropping) for GPU, export and window: a still crop snaps to whole even
pixels; an animated one is continuous and keeps its starting size and shape.

**Export:** still crops use FFmpeg's crop; animated ones use perspective (sub-pixel, per frame) then a fixed-size
scale. zoompan would have been the obvious choice, but it moves in whole pixels and slow pans visibly step. Found on
the way: perspective maps pixel corners, not centres; corrected by ½(1−k) source pixels.

**Measured:** GPU vs export: still crop 0.96, blurred-backdrop crop 0.69, animated crop mid-move 2.0 levels (softness:
two resamples vs one). In the app: a keyframed zoom on Nerah plays live, 301/305 frames, 0 underruns.

## #20 — 2026-12-03 · "Everything on one strip"

**Built:** the keyframe lane in the Inspector. Select a clip: a Keyframes section shows one row per animatable group
(Position, Scale, Rotation, Opacity, Colour, Pan/Crop; Volume and Pan on audio). Click a row to pick it; + animates
that row at the cursor, delete / clear act on it, ◀ ▶ jump through every keyframe; drag ◆ to retime, right-click for
Linear / Smooth / Hold. The Pan/Crop window uses the same control with one row.

**Fixed on the way:** keyframes on Exposure, Temperature and Tint exported as constants (with a warning); the lane
would have made that easy to trip over. FFmpeg's colorchannelmixer can't evaluate time, but it takes commands, so
sendcmd now feeds it the keyframed values frame by frame. The animated export matches a still grade with the same
values to the decimal (2.74 raw / 2.23 % at 3.0 s, both).

**Also:** my file-writing tool turned ""-style icon escapes into invisible characters again (the play-button
bug); the lane's icons are escapes now and the whole tree was re-swept.

**Not seen on screen yet:** the Inspector lane compiled, its operations are tested and the control works in the
Pan/Crop window; I stopped clicking around in the app when Tom started using it.

## #21 — 2026-12-03 · "Stems"

**Built:** audio-only exports (WAV / FLAC / MP3) get an "Audio files" choice: one mixed file, one file per audio track
(stems, named "song - A1 Dialogue.wav"…), or both. Each stem is the normal export of a copy where only that track is
heard, so it keeps its fades, gains, pan and the master volume, and the stems add up to the mix (tested: within 16-bit
rounding). Loudness normalization and the limiter stay on the mixed file; per stem they'd break the sum.
And right-click media › Extract audio…: every audio stream of a file as its own file (an OBS recording's mix, game and
mic separately), untouched ("Original": AAC → .m4a, no re-encode, instant) or as WAV 24-bit / FLAC / MP3 320, written
as .partial and renamed on success.

## #22 — 2026-12-03 · "Like in Vegas"

**Built (Tom: "selection rendering … and selection loop playing, like in Vegas"):** the loop region becomes a proper
time selection. A loop bar along the top of the ruler: drag in it to select, drag the ends to resize, the middle to
move (one undo step each). Double-click a clip: the selection covers it. With Loop on (Q), Play starts at the
selection's start when the cursor is outside it and loops at its end. Export opens with Range = "Selection (start –
end)" whenever there is one. Ctrl+Shift+A clears it.

**Checked in the app:** double-click a Nerah clip, Q, Space: it looped back at the clip's end; dragging the bar's end
moved the selection to 28:45 and Export offered it; WAV mix + stems of that selection came out 12.88 s each.

**Fixed on the way:** the mouse wheel barely scrolled the Inspector (sliders and boxes swallowed it); it always
scrolls the panel now. The render window hides the live picture for audio-only exports. The keyframe lane's ruler
fits its labels to its width.

## #23 — 2026-12-03 · "Customize template"

**Built (Tom's Vegas "Customize Template" request):** Save as template… keeps the current export settings under your
name (★ in the preset list, Delete for yours only; built-ins are never changed). A collapsed "Advanced" section:
encoder speed (x264's names, mapped to NVENC p1–p7, AMF speed/balanced/quality, QSV, SVT-AV1, VP9 cpu-used), peak
bitrate for VBR, two-pass, keyframe interval, 8/10-bit colour, sample rate, mono/stereo. Templates now also remember
loudness and the limiter (the dialog didn't restore those from a preset before).

**Two-pass:** software encoders (x264, x265, VP9, AOM AV1) run FFmpeg twice in the job's work folder: pass 1 analyses
to a null output, pass 2 writes the file; the render window shows "Pass 1 of 2 / Pass 2 of 2". NVENC uses its own
"multipass fullres" in one run; AMF/QSV say they can't. Tested: a 1.50 MB target came out at 1.472 MB.

**Fixed on the way:** with Advanced open the dialog was taller than the Dell monitor and Render fell off the bottom.
The settings scroll now, the buttons are pinned below them, and the window fits the monitor it's on (sizes and scaling
differ per monitor). The Advanced header was invisible (default black text on the dark theme).

## #24 — 2026-12-03 · "She said it, now it's written"

**Built:** offline auto-captions. Tools › Auto-captions (Ctrl+Shift+T): tick the speech tracks, pick the language
(or auto-detect), short captions for vertical or one-line for 16:9, whole timeline or the selection, and "spell these
right". The voice tracks are mixed alone by the live mixer, streamed to a 16 kHz mono WAV (own windowed-sinc
decimation, so an hour needs no more memory than a second), whisper.cpp transcribes it with a time per word, and
BadCUT groups the words into captions: cut at sentence ends, pauses and the length limit, at the last comma rather
than mid-phrase, and a balancing pass turns "full line + stub" into even halves. Your spellings are enforced after
recognition ("Bad Cut" → "BadCUT"). Captions land as Title clips on a "Captions" track on top, so the GPU preview,
export, trimming and the Inspector all work on them already. File › Export / Import captions (SRT).

**Engine:** whisper.cpp b5907 CPU build + ggml-large-v3-turbo-q5_0 (Tom's OK; both checksum-verified, kept out of git
in .whisper/). Nerah's 55 s: 20 captions in 18 s on the CPU, English auto-detected:
"Welcome to BadCUT by Bad Ideas Works, / where bad ideas receive / suspiciously serious engineering."

**Found on the way:** whisper-cli reads its command line in the ANSI code page, so a path with "ë" or an emoji (or a
Polish user name in C:\Users) arrived mangled ("M?dia ??"). It now runs in the audio's folder with plain relative
names, and the model goes by its 8.3 short path when needed; the test runs through "Mëdia 🎞" on purpose.
Sentence starts after silence come ~0.5 s early (whisper's word timing); a later refinement can snap them to the voice
onset with the auto-duck level meter. 120 captions export fine (2.8 s for 6 s of 640×360).

**Not yet:** a one-click download of the engine in the app (today: a "whisper" folder next to BadCUT), the optional
CUDA engine, and a caption style editor (the style is one preset; any caption can be restyled in the Inspector).

## #25 — 2026-12-03 · "Six effects, one promise"

**Built:** the first BadFX effects pack: Gaussian blur, Sharpen, Vignette, LUT (.cube), Glow, Camera shake. Per clip,
in any order (Inspector › Effects: add, switch on/off, ↑ ↓, remove), every setting keyframeable with its own lane row
(fixed settings like vignette size or shake speed say so instead). Effects run on the picture at its fitted size,
after Pan/Crop and Fit/Fill, before transform and colour, the same order on the GPU and in the export.

**How each stays "preview = export":** effect settings are ordinary clip params ("fx:type:instance:key"), so keyframes,
the lane and undo needed no new code. Keyframed values reach FFmpeg filters through sendcmd, frame by frame.
- Blur: separable Gaussian / gblur in RGB (sigma AND sigmaV: gblur copies sigma into sigmaV only at start-up, which
  made animated blur look half-done until found).
- Sharpen: FFmpeg's unsharp can't take keyframes, so it's built from gblur + blend grainextract + colorlevels + blend
  grainmerge; the GPU mirrors the 8-bit steps.
- Vignette: BadCUT computes the mask (same formula as the shader) and writes it as a PNG; multiply at opacity = amount.
- LUT: half-float 3D texture vs lut3d (trilinear), strength via mix weights (sendcmd quoting tested first).
- Glow: lutrgb highlight curve → blur → blend addition at opacity = amount.
- Shake: three sine waves with per-effect phases, added to the overlay position expression and the GPU's quad.

**Measured (per 4×4 patch, GPU vs export):** blur 1.1, sharpen 1.8, vignette 1.4, LUT 1.6–1.8, glow 1.3–1.4, shake 1.1,
blur → vignette chain 1.1; colour bias stays the plain downscale's in every case (sharpen only amplifies its noise).
In the app: Glow on Nerah plays live at full 1080p, 293/296 frames, 0 underruns.

**Not yet:** per-track effects, effect presets, more effects (chroma key, VHS, masks).

## #26 — 2026-12-03 · "Batch 1 of Tom's list"

**Built:** the quick wins from Tom's wishlist.
- Timeline thumbnails keep the picture's shape (a portrait clip on a 16:9 timeline was squashed into 16:9).
- Inspector sections fold (click the header; remembered). The first version didn't react: the Inspector is a
  ScrollViewer, which swallows plain mouse-downs, and the "is it the reset button?" check matched any button anywhere
  above the header. Now it listens in the preview stage and only skips its own reset button.
- Track colours: 16 swatches picked for the dark theme (+ custom hex), in the Inspector and the track's right-click menu.
- Fade curves: Linear, Smooth, Equal power, Fast, Slow, Sharp, separately for fade-in and fade-out (right-click a clip
  › Fade-in/out curve, with a picture of each, or the Inspector); the clip draws each fade's real shape. One formula
  per curve for preview, live mixer and export (FFmpeg afade's tri/hsin/qsin/ipar/qua/ihsin): every curve's live mix
  matches the export to 70–77 dB below the signal.
- Any installed font for titles: the picker shows every family in its own shape with a sample ("Nerah & BadCUT 123"),
  type to jump. The title remembers the exact font file Windows uses for that family/weight, and the exporter, which
  used to know 8 fonts and quietly fall back to Segoe UI, now also looks families up in Windows' installed-fonts list.

**Fixed on the way:** video fades never matched between preview and export: the preview curved (Smooth), the exporter
used FFmpeg's fade filter, which is linear only. They agreed only at the exact middle, which is where the old test
looked. Video fades now go through colorchannelmixer frame by frame with the preview's own formula (25 % into a
Smooth fade: 0.36 levels apart).

## #27 — 2026-12-03 · "Batch 2: words, and where they go"

**Built:** Tom asked for more ways to tweak text, then for Vegas's thumbnail gallery.
- **Titles drawn by Windows' text engine** (WPF, on its own STA thread) behind a small `ITitleRasterizer` in Core. The
  GPU preview and the exporter both use it (export writes a PNG), so they agree. FFmpeg's drawtext stays only as the
  fallback. New: italic, alignment, letter/line spacing, gradient fill, true outline, shadow colour/angle/distance/blur,
  glow, rounded box with padding. The Inspector groups them in folding sections.
- **Animations** as ordinary keyframes and fades (fade, slide up, slide in from left, pop, typewriter; matching outs).
  Typewriter is a new `title.reveal` parameter: the renderer draws the first N letters in their final places;
  the export times one picture per letter count with an ffconcat list. Checked GPU vs export mid-typing.
- **Saved title styles**: everything but the words, kept in the app settings; right-click to rename/update/delete.
- **On-preview handles** for clips and titles (move, scale, stretch, rotate), computed with the GPU's own placement
  maths, so the box sits on the picture (around a title's text, not its whole frame). Stretch needed new Width/Height
  parameters: export scales right after the effects, the GPU stretches the fitted size the same way (even-truncated).
- **Gallery** (Effects & Titles tab): categories, search, ★ favourites, tiles. Title tiles are the real renderer
  cropped to the text; effect and look tiles are the selected clip's frame rendered through the exporter, three at a
  time. Click to use, or drag onto the timeline (generators onto a track, effects onto a clip).

**Numbers:** 283 tests. Stretched + zooming title vs export: raw 3.7 / boxed 2.1. The export resamples twice there
(stretch, then zoompan); unstretched it's 3.4 / 1.8, so the gap is softness, not position.

**Not done:** stretch is one value per clip (no keyframes yet); dragging a side stretches about the centre, not the
opposite edge.

## #28 — 2026-12-03 · "Batch 3: colour, everywhere at once"

**Built:**
- **Colour wheels** (lift / gamma / gain): shadows, midtones, highlights, each a colour puck (direction = hue,
  distance = strength, Ctrl = fine, double-click = centre) and a brightness slider. One formula (`ColorWheels`): per
  channel `y = clamp(gain·(v + lift·(1 − v)))`, `out = y^exponent`. The exporter writes it out as `lutrgb` inside the
  RGB stretch the channel mixer already uses (no extra conversion); the shader runs the same numbers with the same
  8-bit rounding. One value per clip: `lutrgb` can't change over time, so no keyframes rather than a mismatch.
  Gallery: "Teal & orange" and "Moonlight", looks only wheels can make.
- **Track effects**: effects on a whole video track, run on every clip after its own (Vegas: event FX, then track
  FX). Stored on a hidden holder clip on the track (starts at 0, so its keyframes are in timeline time);
  `TrackEffects.Apply` hands every renderer the clip with its track's effects added (keyframes shifted into clip
  time) in the evaluator and the exporter, the only two places that read the timeline. Drop a gallery effect on a
  track's empty space, or use Track effects in the track's Inspector.

**Numbers:** 288 tests. Wheels vs export: boxed 1.27–1.38 (the same as the plain grading controls), raw 2.8–3.0;
track vignette + keyframed blur on the second clip: raw 1.17.

**Design call:** track effects run per clip, not on the composited track. Same result for full-frame footage; on a
picture-in-picture clip a vignette or shake follows the clip. Doing it on the composited track needs a transparent
canvas path whose soft edges (fades) would be darkened twice unless the alpha handling is redone: not worth it yet.

## #29 — 2026-12-03 · "Batch 4: room on the other monitor"

**Built:** panels in their own windows. Media, Effects & Titles, Transitions, Inspector, Audio Mixer, Scopes and the
Trimmer can each leave the editor: drag the tab out, right-click it, or View › Panels. Closing the window puts the
panel back in its tab. When all of one side's panels are out, that side folds away (and comes back at its old width).
Torn-off panels are remembered between sessions; one whose monitor is gone (or saved somewhere impossible) is brought
back next to the editor. Shortcuts typed in a panel window act on the editor (text boxes keep their keys). The
Trimmer in its own window has the keyboard when its window is active; activating it stops timeline playback and
leaving it stops its player, like switching to its tab.

**How:** the panel's content moves from its TabItem into a small owned window (PanelWindow, dark title bar) and back;
everything that used to "select the Inspector tab" now asks for the panel instead (ShowPanel), so nothing selects
an empty tab.

**Found on the way:** something above the tabs marks their mouse presses handled, so the tab's own menu never opened
and a drag never started; the tabs now listen with handledEventsToo. And a test copy of BadCUT used to share the
user's settings (it would have restored its test panels in Tom's own BadCUT): BADCUT_SETTINGS_DIR gives a test copy
its own settings folder.

**Checked on Tom's two monitors:** a panel restored on the DELL at its saved spot; one saved at x = −9000 came back
beside the editor; the torn-off Inspector follows the selection; the Trimmer window opens a double-clicked file.

## #30 — 2026-12-03 · "Now you can see it"

**Built:** video scopes, the old "not implemented yet" page in the Scopes tab is gone. Waveform (brightness across the
picture), RGB parade, vectorscope (75 % colour-bar targets and the skin-tone line) and histogram (R, G, B, luma), any
of them at once, chosen with toggles and remembered. They measure the frame the preview shows, the GPU frame that
matches the export, and follow live playback. The maths (`ScopeAnalysis`, Core) samples big frames on an even grid
(about 250 000 pixels) and runs off the UI thread; the panel only works while it's visible and always takes the
newest frame, so a slow scope skips frames instead of falling behind.

**Bugs found on screen:** switching scopes on and off tried to put a scope into a new frame while it was still in
the old one (WPF: "already the logical child of another element"; BadCUT caught it and kept running). And the panel
tabs' right-click menu: WPF's own context-menu opener and ours raced; it now opens on the button press only. (Part of
"it doesn't open" was the test's fault: the zoomed screenshot didn't reach as low as the menu.)

**Numbers:** 291 tests (3 new: a gradient is a diagonal on the waveform, pure red sits up-left on the vectorscope,
1080p is sampled not counted).

## #31 — 2026-12-06 · "Hear it, see it"

**Built:** live audio meters. Every audio track and the master get a stereo meter in the Audio Mixer: peak (light)
over RMS (solid), a 1.5 s hold tick, a clip light that stays red after 0 dBFS (click to reset), desk ballistics
(instant rise, 20 dB/s fall). Under the master: momentary, short-term and integrated loudness (LUFS, since play was
pressed). The audio track headers on the timeline get a thin level bar on their own layer, so meters moving at
screen rate never redraw the timeline.

**How:** the live mixer now sums each track on its own before adding it to the mix (the same sum; the 16
mix-vs-export tests still pass) and measures it there. Each block's levels are stored with their timeline sample
(MixMeters): the mixer runs ~300 ms ahead of the sound card, so the UI asks for the block being HEARD (the sound
card's clock) and the meters move with the sound, not before it. Loudness uses the same BS.1770 meter as Analyze
loudness and the export's normalization.

**Learned from the test:** the OBS fixture's mono streams reach the stereo mix at −3 dB a side, live and in the
export alike; my first test assumed full level, the meter was right.

**Numbers:** 292 tests.

## #32 — 2026-12-06 · "Same maths, both sides"

**Built:** audio effects. EQ (low cut, bass shelf, mid bell, treble shelf), compressor and noise gate, on audio clips
(on their own sound, before volume, fades and pan) or on whole audio tracks (on the track's mix). Nine presets in a
new Audio section of the gallery (Clear / Warm / Podcast voice, Phone call, Gentle compression, Punchy, Leveller,
Silence the hum, Cut the rumble), drag onto a clip or a track's empty space.

**The rule held:** the live mixer had to sound like the export, so I read FFmpeg's own source for highpass /
lowshelf / equalizer / highshelf, acompressor and agate and ported it: same coefficients, same order of float
additions in the EQ (float rounding depends on it; the EQ is pinned to 32-bit in the export so both run the same
arithmetic), same detector and knee in the dynamics (double). Four new mix-vs-export tests: EQ, compressor, gate and
track effects all match to 16-bit precision (74–81 dB below the signal), and each also proves the effect really
changes the sound, so a match can't be two silent nothings agreeing. In the export, a track with effects is mixed on
its own bus (padded to full length, so filter tails ring out the same as live) before the master mix.

**Fixed on the way:** presses inside a panel are routed through its tab, so dragging a gallery tile far enough
"pulled the tab out" into its own window. Only presses on the tab header itself count now (the tab's right-click
menu too). Also caught: icon glyphs written through a shell heredoc arrived as raw invisible characters again; now
escapes, and a sweep found no others.

**Queue (with Tom):** video masks are next in line after this round, then one-click captions, voice-over, hardware
decoding (see ROADMAP).

**Numbers:** 296 tests.

## #33 — 2026-12-06 · "Only that bit"

**Built:** masks (Tom's request). Ellipse, rectangle and freehand shapes on a clip's picture, with feather, opacity,
invert and add / subtract / keep-the-overlap, all keyframeable. A clip's masks either cut the picture (outside goes
see-through) or limit the clip's effects to them. Inspector: Masks section; preview: Edit on preview (move, corner
size, rotate knob, freehand points) and Freehand / Redraw (press, draw, release). Gallery: Blur a face, Spotlight,
Round picture, Cinema bars, Left half. Masks live in the picture's own space (after Pan/Crop and Fit, before
transform), so they move with the clip.

**How preview = export holds:** one rasterizer (Masks.Raster: signed distance to the shape, smooth ramp across the
feather) makes an 8-bit mask image; the GPU uploads it and the exporter feeds the very same image to FFmpeg (a
looping PNG, or a timed list of PNGs when keyframed). Cutting = alphaextract → blend multiply → alphamerge (the GPU's
PSMaskAlpha does the same 8-bit sum); effects = split → effects → maskedmerge, with the mask copied into all four
planes of a yuva420p picture via mergeplanes. GPU vs export: raw 0.2–0.8 on cut masks (a moving freehand star
included), 2.6 with a blur limited to an oval.

**Bugs found on screen:** the gallery renders three tiles at once from the same sample clip, and mask files were named
after the clip, so two different masks fought over one file ("used by another process"). Generated pictures are now
named after their exact content (a hash) and written to a temporary name, then moved into place. The same fix went to
title pictures, whose names had ignored the title's text: after editing a title, a frame render could have picked up
the old picture from the shared temp folder. Also: gallery categories are now grouped by section (Masks had shown up
under a second "Effects" heading).

**Numbers:** 302 tests.

## #34 — 2026-12-06 · "No more 'put a folder next to it'"

**Built:** one-click setup for auto-captions. The first time captions are asked for, BadCUT says what it would
download (whisper.cpp b5907 and the large-v3-turbo model: 583 MB in all, sources and licences listed), and only on
Yes fetches them into `%LOCALAPPDATA%\BadCUT\whisper` with progress, speed and Cancel in the preview area, then goes
straight on to the captions dialog. Every file is checked against a SHA-256 pinned in the code (a changed or
corrupted file is refused and deleted), an interrupted download resumes with an HTTP Range request, the model isn't
kept twice, and the user agent is a generic "BadCUT-video-editor".

**Tested without the internet:** a small web server inside the test serves a stand-in zip and 3 MB of "model":
install + found by Locate afterwards, nothing re-downloaded when it's already there, a tampered file refused, and a
download cut at 1 000 000 bytes resumed from exactly there. In the app (a test copy that can't see the dev engine)
the question shows sizes, sources and licences; answering No downloads and creates nothing.

**Numbers:** 305 tests.

## #35 — 2026-12-06 · "Not on my C: drive"

**Asked:** Tom keeps his C: SSD clean, so anything BadCUT downloads must go where he says.

**Built:** the speech-engine question is now a proper dialog. It lists what would be downloaded and suggests a
folder, which can be changed to any drive (with Browse…). Under it, a line shows the space needed and how much the
chosen drive has free, and says when it's the Windows drive. **I already have it…** points BadCUT at a folder
that already holds whisper.cpp and a model, with nothing downloaded; the folder is checked first. The choice is
remembered and searched first, and Tools › **Speech engine for auto-captions** shows which engine is in use and
changes it later. Download refuses a folder it can't write to or a drive without enough space.

**Checked:** a test copy found Tom's existing engine on D: through "I already have it", saved it in the settings, and
showed it as the engine in use when the dialog was opened again. A new test installs into a chosen folder and checks
that the app looks there first.

**Numbers:** 306 tests.

## #36 — 2026-12-06 · "Almost nothing on C:"

**Asked:** the same for everything else BadCUT writes.

**Built:** Tools › **Storage** lists where BadCUT keeps its own files: working files (title pictures, masks, export and
caption scratch), the cache (thumbnails, waveforms, previews), autosaves and logs, each with its size. The speech engine
and settings are shown too. One folder on any drive takes them all. The move happens at the next start, before
anything is open: autosaves and logs are moved, the cache and working files are dropped and rebuilt when needed. It
waits if another BadCUT is running. Only settings.json stays in %APPDATA%, because that's where the choice is
remembered. All paths come from one place (`AppPaths` in Core) instead of nine.

**Safety:** BadCUT only deletes folders it owns: the Windows defaults, or a data folder it marked with a
`.badcut-data-folder` file. Picking a folder that already has other things in it uses a "BadCUT data" folder inside it
instead.

**Checked:** a test copy with its own data folder A was switched to B in the dialog and restarted. The autosave and log
were in B, A's cache was gone, A itself was removed, and the log recorded both steps. Tests: everything follows the
data folder; a move keeps autosaves and logs; and someone's own folder with "Cache" and "Temp" in it, without the
marker, is left untouched.

**Numbers:** 309 tests.

