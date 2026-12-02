# Getting started (5 minutes)

1. **Open the sample:** File › Open › `Samples/Northern Frontier (Demo).noorcut`. Everything in it was generated from maths, so it's yours to mangle.
2. **Look around:** click a clip — the Inspector (right) shows transform, speed, colour and fades. Press **Space** to play
   (the first time, NoorCut quickly prerenders a preview — that's the interim engine; real-time GPU preview is coming).
3. **Cut something:** put the playhead somewhere, press **S**. Drag the right half away. **Ctrl+Z** if you regret it.
4. **Crossfade:** drag a clip so it overlaps the one before it. The X in the overlap is your dissolve.
5. **Speed ramp-ish:** Ctrl-drag a clip's right edge to make it faster/slower.
6. **Grade:** in the Inspector, nudge Contrast/Saturation/Temperature. Press the ◇ next to a value to keyframe it.
7. **Title:** **Ctrl+T**, type your text in the Inspector.
8. **Export:** **Ctrl+M**, pick "Game trailer 1080p60", Render. The status bar shows progress; the file appears only when it's complete and validated.
9. **Your own footage:** drag files from Explorer onto the Media panel or straight onto the timeline. Originals are never modified.

If something goes wrong: logs live in `%LOCALAPPDATA%\NoorCut\Logs`, autosaves in `%LOCALAPPDATA%\NoorCut\Autosave`.
