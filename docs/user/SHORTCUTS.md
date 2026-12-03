# BadCUT keyboard shortcuts

Vegas-inspired defaults. Press **F1** in the app for the live list, **Ctrl+Shift+P** to search every command.
Customise in `%APPDATA%\BadCUT\keybindings.json` (Tools › Customize keyboard shortcuts), e.g. `{ "edit.split": "S" }`.

| Action | Keys |
|---|---|
| Play / pause | Space |
| Stop & return to start position / Play / Back 1 s | K / L / J |
| Previous / next frame | ← / → |
| Previous / next edit point | Ctrl+← / Ctrl+→ |
| Go to start / end | Home / End |
| Loop playback on/off | Q |
| Set time selection start / end | I / O |
| Clear the time selection | Ctrl+Shift+A |
| Prerender preview | Shift+B |
| Split at playhead | S |
| Delete / ripple delete | Delete / Shift+Delete |
| Trim start / end to playhead | Alt+[ / Alt+] |
| Cut / copy / paste / duplicate | Ctrl+X / Ctrl+C / Ctrl+V / Ctrl+D |
| Undo / redo | Ctrl+Z / Ctrl+Y (or Ctrl+Shift+Z) |
| Select all / deselect | Ctrl+A / Esc (Esc during a drag cancels it) |
| Group / ungroup | G / Ctrl+G (U also ungroups) |
| Ignore grouping on/off (edit one clip of a group) | Ctrl+Shift+G |
| Add marker / named region from loop | M / R |
| Insert title | Ctrl+T |
| Add video track / audio track | Ctrl+Shift+Q / Ctrl+Q |
| Snapping on/off | F8 |
| Auto-ripple on/off | Ctrl+L |
| Zoom in / out / fit | ↑ / ↓ / Ctrl+Shift+F |
| Import / export / export frame | Ctrl+I / Ctrl+M / Ctrl+Shift+E |
| New / open / save / save as | Ctrl+N / Ctrl+O / Ctrl+S / Ctrl+Shift+S |
| Command palette | Ctrl+Shift+P |
| Preview full screen on the other monitor (F11 again / Esc to leave) | F11 |
| Pop out the preview into its own window (move, resize; double-click for full screen there) | Shift+F11 |
| Auto-duck music under voice | Ctrl+Shift+D |
| Help: shortcuts | F1 |

## Trimmer tab

Double-click a file in the Media list (or right-click a clip › Open in Trimmer). While the Trimmer tab is open these
keys work on the Trimmer, not the timeline:

| Action | Keys |
|---|---|
| Play / stop | Space (also L / K) |
| Mark In / Out at the cursor | I / O |
| Add the marked part at the timeline's playhead | A |
| Previous / next frame · back 1 s | ← / → · J |
| Start / end of the file | Home / End |

## Mouse

| Gesture | Does |
|---|---|
| Wheel / Shift+Wheel / Ctrl+Wheel | Zoom around cursor / scroll time / scroll tracks |
| Middle-button drag | Pan the timeline (time and tracks) |
| Drag clip | Move (also between tracks of the same kind); its group follows (a file's own audio is grouped automatically) |
| Drag clip edge | Trim (auto-ripple applies to end-trims); past the end of the media it loops — notches mark each loop |
| Ctrl+click / Shift+click | Add/remove clip from selection / select a range (then drag any selected clip to move all) |
| Ctrl+drag edge | Change speed (stretch) |
| Shift+drag edge at a cut | Roll edit |
| Alt+drag clip | Slip (change source in/out, clip stays put) |
| Ctrl+Alt+drag clip | Slide (neighbours adjust) |
| Drag a top corner triangle | Fade in / out |
| Drag the thin line on a clip | Opacity (video) / gain (audio) |
| Overlap two clips | Crossfade |
| Click empty timeline | Move playhead |
| Drag on empty timeline | Rubber-band select |
| Shift+drag on the ruler | Set loop region |
| Double-click marker | Rename / delete |
| Double-click a clip | Time selection over it (loop it with Q, export it as "Selection") |
| Drag in the ruler's top bar | Make a time selection; drag its ends to resize, its middle to move |
| Right-click | Context menu |
