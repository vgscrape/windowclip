# WindowClip look

Subject: a capture utility a developer leaves running beside games and editors. Its one visible job is to tell you what it is capturing, then hand you the clip in the format you will paste.

- **Tally lamp.** The app icon and tray icon are a broadcast camera's tally light, a lit lens in a dark rounded housing (`#2D2D2D`, `#4A4A4A` edge). In the tray the lens shows the state: grey `#6B6B6B` idle, green `#2DBE4E` while a window is buffered (armed, nothing saved yet), red `#E8202A` while recording. Red wins when both run.
- **Popup** sits in the Windows 11 dark flyout family so it does not fight whatever is on screen: background `#202020`, button `#2D2D2D` (hover `#383838`, border `#3A3A3A`), text `#FFFFFF`, secondary `#A0A0A0`.
- **Type:** Segoe UI Variable. Display Semibold 12pt for the window name and length, Text 9pt for everything else. It is a system utility, so it reads as part of Windows.
- **Spacing** base 4px; popup padding 12, gaps 8. Rounded popup corners come from DWM, not drawing.
- **Lead item** of the popup is a thumbnail of the clip's last frame: the real thing you just captured.
- **Picker frame** around the hovered window uses the tally colour of the mode being started: red for record, green for buffer.
- **Settings window** uses the popup's flyout palette. Sections are a semibold heading over a `#3A3A3A` rule; plain-language choices ("That app only", "Sharp: text stays crisp") instead of raw values, each number with its unit or cost beside it. Errors in `#FF8A80`.
- **Editor window** is the same flyout palette in a web page (editor.html). The video fills the stage on black; under it a filmstrip of the clip is the timeline. The kept stretch is outlined in white with white grab handles and the cut parts are dimmed, with no accent colour, since red and green already mean recording and buffering. The kept length is the one Display Semibold number.
- **Picker hint** pill names both targets: click a window, or Space for the whole screen under the mouse.
