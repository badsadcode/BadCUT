# NoorCut architecture

*Studio motto #001: "Code shall remain understandable to whichever AI inherits this mess."* This file is for you, inheritor.

## The five rules everything follows

1. **Time is integer flicks** (`Flicks.PerSecond = 705,600,000`). This unit divides 23.976/29.97/59.94/24/25/30/50/60/120 fps
   frame durations **and** 44.1/48/96 kHz sample periods exactly. Frame rates and stream timebases are exact `Rational`s.
   No floating-point frame durations are ever accumulated. Frame lookup uses floor semantics (`FrameRates.FlicksToFrame`),
   audio boundaries use `Flicks.ToSamplesFloor`.
2. **The model is plain data** (`NoorCut.Core.Model`), serialised by exactly one serializer (`ProjectJson`).
   Computed properties are `[JsonIgnore]` — there is a test for this.
3. **Edits are pure functions on the model** (`NoorCut.Timeline.EditOps`). They know nothing about undo or UI and never
   touch locked tracks.
4. **Undo = snapshots** (`EditHistory`). `Execute(label, mutate)` is one step; drags use `Begin` → live mutation →
   `Commit` (Esc → `Cancel`). Undo/redo replace the whole `Project` instance, so **UI code never holds model references
   across edits** — it addresses clips/tracks by `Guid`.
5. **One set of edit semantics.** `ClipTiming` (fades, crossfades) and `TimelineEvaluator` define what's visible/audible at
   time *t*. The exporter (`FilterGraphBuilder`) is built on the same rules, and the paused preview renders through the
   exporter itself (`FrameRenderer`), so preview and export cannot disagree.

## Render path today (Milestone 1)

```
timeline ─► FilterGraphBuilder ─► one FFmpeg filter graph ─► encoder (HW tested, SW fallback) ─► temp file ─► validate ─► rename
                    │
                    └─► FrameRenderer (single PNG frame at the playhead, for the paused preview)
```

Per clip: input seek (`-ss`, accurate) → reverse/speed → `fps` conform → fit to frame (Rec.709) → scale/rotate (keyframes
become FFmpeg expressions via `ExprBuilder`) → colour → alpha fades → overlay at its timeline offset. Audio: resample →
tempo → exact-sample `atrim`/`apad` → gain/fades/pan → `adelay` by an exact sample count → `amix`.

Known limits of this path: one process per preview frame (100–400 ms), Windows command-line length (~100 clips with
long paths), reverse buffers the whole clip in RAM, some keyframed colour params export as constants (a warning says so).

## Where the real engine goes (Milestone 2/3)

```
demux/decode (FFmpeg libs, D3D11VA/NVDEC) ─► timestamped frame cache ─► D3D11 textures ─► colour convert ─► NoorFX HLSL ─► composite ─► preview (D3DImage) | encoder
WASAPI audio clock drives playback; seeks carry generation IDs; bounded queues; preview may drop frames, export never does.
```

`TimelineEvaluator` is already the contract for that engine: it returns, for any time t, the layers with source time,
opacity (incl. fades/crossfades), transform and colour parameters.

## Module boundaries

`Core` ← `Timeline` ← `Export` → `Media`; `Project` → `Core`; `App` → all. Core/Timeline/Project/Media/Export are
`net8.0` (no WPF) and fully testable on Linux CI.

## Gotchas learned the hard way

* FFmpeg's `color` source drops `@0` alpha unless `format=rgba` follows it immediately (titles were opaque black boxes).
* FFmpeg ≥ 7 reads filter graphs from files with `-/filter_complex file`; 6.x needs `-filter_complex_script`.
  `ExportRunner.GetMajorVersionAsync` picks.
* `color=…:d=` sources and clip inputs are padded by one frame and trimmed exactly, so rounding never leaves a black frame.
* WPF `WindowChrome` windows overhang the screen when maximized — `RootGrid.Margin = 7` fixes it.
* Do not mutate the model *before* `History.Begin` — the change becomes un-undoable (there's a test).
