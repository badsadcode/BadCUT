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
