# WindowClip

A tray app that records any single window or a whole monitor, or keeps the last stretch of it so you can save a clip after something happens. Each clip carries sound: just that app's audio for a window, everything you hear for a whole screen, plus your microphone if you pick one. After each clip a small popup turns it into a smaller MP4, a GIF or a WebM and puts the file on the clipboard. Each of those is kept under a size limit (10 MB by default, Discord's cap without Nitro; 5, 25 or 50 MB or none in Settings): a file that comes out bigger is redone at a lower bitrate, or for a GIF smaller and choppier.

Capture is ffmpeg's `gfxcapture` (Windows.Graphics.Capture), so GPU-drawn windows and games record properly. Needs Windows 10 2004+ and FFmpeg 8.0+ on PATH (`winget install Gyan.FFmpeg`).

## Run

Start `dist\WindowClip.exe` (self-contained, no .NET install needed; the editor uses the WebView2 runtime that ships with Windows 11), or from source:

```
dotnet run -c Release
```

To rebuild `dist\WindowClip.exe` (quit WindowClip first):

```
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o dist
```

| Hotkey | Does |
|---|---|
| Ctrl+Alt+R | Click a window (or press Space for the screen under the mouse) to start recording. Press again to stop and save. No length limit. |
| Ctrl+Alt+B | Same pick, but keeps only the last 30 s (up to an hour, in settings). Press again to stop. |
| Ctrl+Alt+C | Save the buffered stretch. The buffer keeps running. |

**Editing and shrinking old clips:** tray menu → *Edit or shrink a video…* (or *Edit* on the clip popup) opens any MP4, WebM or GIF. Drag the white handles on the filmstrip, or press I and O at the playhead, to keep a stretch; tick *No sound* to drop the audio; type a size limit in MB (any number, such as 7.5; empty for none) and press Smaller MP4, GIF or WebM. The result lands next to the source (`name-cut.webm`, or `name-small.mp4` when nothing was trimmed) and goes on the clipboard. Space plays, ←/→ step a frame (Shift for a second). Drop another file on the window to switch to it.

Recordings and exports are cut to sizes that are multiples of 16 (at most 8 px off each edge): at other sizes GPU video decoders in browsers and Discord painted a green strip along the top of WebMs and down the right of MP4s.

Esc or right-click cancels picking. Clips go to `Videos\WindowClip`. Tray menu → Settings changes hotkeys, frame rate, quality, sound sources, buffer length, save folder and export sizes (the file size limit takes any MB value); they apply on Save. The log is `%LOCALAPPDATA%\WindowClip\log.txt`.

If the microphone you picked delivers nothing but silence (muted, or a headset switched off), the clip popup says so.

Windows only hands over a frame when the window redraws. Browsers and Electron apps stop drawing while fully covered or minimised, so they record nothing until they are visible again; the tray warns you 4 s after picking if that happens.

## Test

```
pwsh tools/smoke.ps1 -Long -Mic fifine
```

Records, buffers and exports from Task Manager's window, records monitor 1 with system audio, keeps a 40 s buffer, measures audio/video sync on a flash-and-beep window, renders the settings window, then runs the tray app end to end (record hotkey, Space, hotkey, popup GIF button, Settings Save), and fails if any ffmpeg is left running. Quit WindowClip first: the tray probe needs its hotkeys. `-Mic <name>` adds a recording with that microphone; `-Silent brave` checks that a covered window fails fast.
