# Getting started (5 minutes)

1. **Open the sample:** File › Open › `Samples/Northern Frontier (Demo).badcut`. Everything in it was generated from maths, so it's yours to mangle.
2. **Look around:** click a clip — the Inspector (right) shows transform, speed, colour and fades. Press **Space** to play
   (in real time: the GPU draws the picture, the sound card keeps the time).
3. **Cut something:** put the playhead somewhere, press **S**. Drag the right half away. **Ctrl+Z** if you regret it.
4. **Crossfade:** drag a clip so it overlaps the one before it. The X in the overlap is your dissolve.
5. **Speed ramp-ish:** Ctrl-drag a clip's right edge to make it faster/slower.
6. **Grade:** in the Inspector, nudge Contrast/Saturation/Temperature. Press the ◇ next to a value to keyframe it.
7. **Title:** open the **Effects & Titles** tab (left), pick a look and click it (or drag it onto a track). Type your
   text in the Inspector; under **Animation** pick an In and Out (try Typewriter) and press Apply. Drag the title
   around on the preview; its corners resize it, the round knob rotates it.
8. **Export:** **Ctrl+M**, pick "Game trailer 1080p60", Render. The status bar shows progress; the file appears only when it's complete and validated.
9. **Your own footage:** drag files from Explorer onto the Media panel or straight onto the timeline. Originals are never modified.
10. **Just the good bit:** double-click a file in the Media list. It opens in the **Trimmer** tab: play it, press **I**
    where the good bit starts and **O** where it ends, then **A** to put just that part at the playhead (or drag the
    picture onto the timeline).
11. **Captions:** Tools › **Auto-captions** (Ctrl+Shift+T). The first time, BadCUT offers to download the speech
    engine (about 583 MB, once; it runs on your PC and never uploads anything) into a folder you pick, on any drive. Already
    have it? Click **I already have it…** and point at that folder. Tools › **Speech engine** changes it later. Tick the track with the speech, type names it should
    spell right, press Make captions. They appear as title clips on a Captions track: click one to fix a word.
    File › Export captions (SRT) for YouTube.
12. **Pan and zoom:** right-click a clip › **Pan/Crop…**. Drag the frame's corner to zoom in. In the lane at the
    bottom, press **+** to add a keyframe, move the cursor, drag the frame somewhere else: that's a Ken Burns move.

If something goes wrong: logs live in `%LOCALAPPDATA%\BadCUT\Logs`, autosaves in `%LOCALAPPDATA%\BadCUT\Autosave`.
Short on space on C:? Tools › **Storage** puts BadCUT's working files, cache, autosaves and logs in one folder on any
drive (it moves them the next time BadCUT starts); Tools › Open log folder always finds the logs.
13. **Effects in one click:** select a clip, open **Effects & Titles**, pick Glow, Vignette, a colour look… The tiles
    show your own clip with each effect. Click one (or drag it onto a clip), then fine-tune it in the Inspector.
14. **Grade like a colourist:** in the Inspector's **Colour wheels**, drag the Shadows puck towards teal and the
    Highlights puck towards orange. Double-click a wheel to centre it again.
15. **One effect for the whole track:** drag an effect tile from **Effects & Titles** onto the empty part of a video
    track (or select the track and use **Track effects** in the Inspector). Every clip on it gets the effect.
16. **Two monitors?** Drag a panel's tab (Inspector, Media, Audio Mixer, Trimmer…) out of the window, or right-click
    the tab, and it gets its own window: put it on your other screen. Close that window to put the panel back.
    BadCUT remembers where they were next time. View › Panels lists them all.
17. **Check your grade with scopes:** open the **Scopes** tab (right) and pick Waveform, RGB Parade, Vectorscope or
    Histogram. Waveform: is anything stuck at 0 % or 100 %? Parade: on something white, the three should match.
    Vectorscope: faces should sit near the skin-tone line. Tip: give Scopes its own window on your second monitor.
18. **Watch your levels:** open the **Audio Mixer** and play. Each track and the master have meters; a red light at
    the top means something hit 0 dB (click it to reset). Under the master: live loudness in LUFS. For YouTube and
    Shorts aim near −14 LUFS; export's loudness normalization can do the last step for you.
19. **Make a voice sound better:** in **Effects & Titles**, open **Audio › Voice** and drag **Podcast voice** onto your
    dialogue clip (or onto the empty part of the dialogue track, for the whole track). Fine-tune it in the Inspector
    under **Audio effects**. Play: what you hear is exactly what the export will sound like.
20. **Blur a face:** select a clip, open **Effects & Titles › Masks** and click **Blur a face**. In the Inspector under
    **Masks**, press **Edit on preview** and drag the oval onto the face (corners resize it). Keyframe its Centre X/Y to
    follow someone who moves. For any shape: **+ Add mask › Freehand** and draw round it on the preview.
