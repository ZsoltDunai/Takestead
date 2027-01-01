# Takestead: plan for version 1

*Draft and review: 26 December 2026. State of the work: end of section 6. Until 31 December 2026 the working title was
SteadyRec; the name was changed because another screen recorder on GitHub has it.*

A free, open source screen recorder for Windows. No licence keys, account, watermark or time limit.
A browser version with fewer features follows, and then an editor.

## 1. What version 1 must do

| # | Wanted | How it works |
|---|---|---|
| 1 | Record a screen | One tile per screen with a live thumbnail, name and resolution. An "Identify" button shows a big number on each screen. |
| 2 | Record an area | Dim the screens and drag a rectangle. Adjust it with handles or exact numbers. The last area is remembered. |
| 3 | Record one application | Pick a window from a thumbnail list. The recording follows that window to any screen. |
| 4 | Easy with several screens | Tiles laid out like the real desk, plus "switch to another screen" while recording. |
| 5 | No garbage when an app moves between screens | Fixed-size video canvas (section 3). |
| 6 | Record sound and choose the device | One list for microphones, one for speakers, each with an on/off switch, volume and live level meter. |
| 7 | Record both sounds together | Both are mixed into the video. Optionally each is also saved as its own file for later editing. |
| 8 | Choose where to save | Folder setting, with free space shown next to it. |
| 9 | Record the camera and choose which one | Off by default. One list with every camera and a live preview. Shown in a corner of the video (corner and size can be chosen), or saved as its own file for later editing. |
| 10 | Open that folder immediately | Folder icon in the main window and tray menu, plus "Show in folder" when a recording finishes. |

Also included, because a recorder is annoying without them: pause/resume, global hotkeys, optional countdown,
show/hide mouse pointer, 30 or 60 fps, three quality levels, and a small floating control bar that does not
appear in the video.

**Not in version 1:** editor, one video of all screens combined, areas that span two screens,
sound from a single app only, streaming, macOS/Linux.

## 2. Technology

| Part | Choice | Why |
|---|---|---|
| Language and UI | C#, .NET 10, WPF | .NET 10 SDK is already installed here and is supported until November 2028. |
| Screen capture | Windows.Graphics.Capture | One Windows API covers both screens and windows, and reports size changes on every frame. |
| Scaling and cropping | Direct3D 11 through Vortice.Windows (MIT) | Runs on the graphics chip, so the processor stays free. |
| Video file | Media Foundation, H.264 + AAC in MP4 | Built into Windows and can use the hardware encoder. No FFmpeg to ship. |
| Camera | Media Foundation source reader | Built into Windows, works with every webcam that Windows supports. |
| Sound | WASAPI through NAudio (MIT) | Records any speaker directly, without needing "Stereo Mix". |
| Licence | MIT | Simple, and compatible with every library above. |
| Minimum Windows | Windows 10 version 2004, 64-bit | Older versions cannot hide the control bar from the video. This PC (22H2) qualifies. |

The app works offline: no telemetry, no upload.

### Why not a ready-made recording library

ScreenRecorderLib (MIT, active) was the obvious shortcut. Its source and issue list show four problems:

- Open issue #366: it crashes on laptops with a second monitor on another connector, with different scaling and
  a reduced output size. It was reported on Windows 11 and not reproduced here, but it is very close to this
  project's main use case.
- Open issue #332: recording fails when a monitor is unplugged.
- It writes one mixed audio track, so an editor could never separate voice from system sound.
- It is built for .NET Framework 4.8, not modern .NET.

It stays useful as a reference, and as the fallback if milestone 0 fails.

### Why not continue the 2024 prototypes

Earlier experiments copy the screen with GDI, use a
fixed 1920x1080 or primary-screen size, and write sound to a separate file or rely on Stereo Mix. Those are the
limits this design removes. They are left untouched.

## 3. Moving between screens

**Cause.** Screens differ in resolution and scaling (100%, 125%, 175%). When a window moves, its real pixel size
changes mid-recording. A video file has one fixed size, so a simple recorder stretches, crops or corrupts the picture.

**Design.**

1. The video size is fixed when recording starts (the *canvas*).
2. Every frame is checked for a new size. If it changed, the capture buffers are rebuilt.
3. The picture is scaled to fit the canvas in proportion, with black bars if needed. It is never stretched.
4. Switching screens mid-recording only swaps the source. The canvas and file continue.
5. If a screen is unplugged, the PC locks, or it sleeps: hold the last picture, then resume or finish the file cleanly.
6. The app's own windows are per-monitor DPI aware, so Takestead stays sharp when it is moved too.

## 4. Structure

```
Takestead/
  src/Takestead.Core/      settings, file naming, recording state (no UI, no Windows calls)
  src/Takestead.Capture/   screens, windows, camera, canvas, sound, MP4 writing
  src/Takestead.App/       WPF app: picker, area selector, control bar, tray, settings
  web/                     browser version (static page)
  tests/                   unit tests and recording checks
```

Each recording gets a small `.json` file next to it (source, canvas, sound files, pauses) when separate sound files
are enabled. The later editor can start from that instead of guessing.

## 5. Browser version

Assumption: "use from browser" means recording from a web page without installing anything, not controlling the
desktop app from a browser.

A static page that needs no installation and uploads nothing. Browsers set hard limits:

| | Desktop app | Chrome / Edge | Firefox |
|---|---|---|---|
| Screen or window | Yes | Yes, through the browser's own dialog each time | Yes, same |
| Area | Yes | Choose a screen, then crop | Same |
| Microphone choice | Yes | Yes | Yes |
| Camera choice | Yes | Yes | Yes |
| System sound | Yes, any speaker | Yes when sharing a whole screen; no speaker choice | No |
| Save to chosen folder | Yes | Yes | No, normal download |
| Open the folder | Yes | No | No |
| Global hotkeys | Yes | No | No |

So the desktop app is the main product and the browser version is for quick recordings on any PC.

## 6. Milestones

| | Result | Done when |
|---|---|---|
| **M0 Proof** | Small console program: one screen + speaker + microphone into one MP4 | 10-minute file plays, sound and picture within 50 ms at the end, processor load acceptable on this laptop |
| **M1 Engine** | Screen, window, area, canvas, pause, source switching | A window resized and moved during recording never distorts |
| **M2 App** | Picker, area selector, sound choice with meters, camera choice with preview, settings, folder icon, tray, hotkeys | Every row in section 1 works |
| **M3 Reliability** | Crash recovery, unplugging, low disk, sleep/lock | Killing the app mid-recording loses only the last seconds |
| **M4 Release** | GitHub repository, README, automatic build, installer and portable zip | A clean PC can install and record |
| **M5 Browser** | Static page | Works in current Chrome, Edge and Firefox within the table above |
| Afterwards | Editor: trim, cut, join, sound levels, zoom and captions | [docs/EDITOR-PLAN.md](docs/EDITOR-PLAN.md) |

M0 comes first because it tests the riskiest assumption before any UI exists.

### M0 result: passed on 27 December 2026

Measured on this laptop (Windows 10 22H2, Intel HD 530), 10 minutes of 1920x1080 at 30 fps with speaker and microphone,
while the PC was in normal use:

| Check | Target | Result |
|---|---|---|
| Sound against picture at the end | within 50 ms | sound 15 ms ahead (median), the same as at the start |
| Drift over 10 minutes | none | 0.2 ms |
| Pictures | no visible holes | 17,997 written, 7 skipped; longest gap 0.1 s |
| Processor | acceptable | 1.4% of the whole computer, encoding on the graphics chip |
| File | plays | decodes completely without errors; 612 MB, so about 3.7 GB per hour |

Also confirmed: the yellow border is not in the video, software encoding works (about 10% processor load), and in a
simulation the sound stays within 3 ms for an hour even when the sound card's clock is wrong.

Repeat it with `Takestead.Proof record`, `markers` and `check`. Run the program without arguments for help.

Found for the next milestones:

- With the Windows volume at 0% and muted, the speaker was still recorded, but about 19 dB quieter. The app should warn
  about this. How the recording level follows the volume on other sound cards needs testing.
- Screens faster than about 100 Hz deliver more pictures than the buffer held. Solved in M1, but not tested on such a
  screen.
- Camera (tested with the built-in webcam, 1280x720): corner picture and separate file both record without dropped
  pictures at about 3.5% processor load, and the camera is released afterwards. Position, colours and sharp edges are
  checked by a test that draws a known picture. Still open: the camera saw only an even, almost black picture and
  delivered 8 pictures per second instead of 30. A covered lens or a dark room would explain both. Repeat in good light.
- The Intel graphics driver leaves a thin stripe when a picture is placed between its pixel blocks. The camera picture is
  therefore always placed on whole blocks. Area recording and the app's preview in M1 and M2 must respect this too.

### M2 started early: settings window (27 December 2026)

`src/Takestead.App` has the first window: screen tiles with Identify, speaker and microphone with level meters, camera
with corner and size, quality, frame rate, folder with free space, open-folder buttons, and Record/Stop. Every choice is
saved at once in `%APPDATA%\Takestead\settings.json` and was checked by operating the real window. It keeps itself out of
the video, warns about a muted speaker, a missing device or a full disk, and completes the file when it is closed.

### State on 30 December 2026

| | State |
|---|---|
| **M1 Engine** | Done, also with two real screens of different size and scaling |
| **M2 App** | Done. The camera was tested, but it only saw black (ffmpeg gets the same picture), so colours and sharpness of a real scene are still unseen |
| **M3 Reliability** | Done, except unplugging a screen while recording: not tried yet |
| **M4 Release** | Portable zip, installer, readme, licence and automatic build are prepared. Installed, used and uninstalled on this PC without an administrator. Published on GitHub, which builds and tests every change. Version 1.0 can be downloaded there, since 1.0.1 with the browser version in both packages. Not yet tried on a clean PC |
| **M5 Browser** | Done for Edge, Chrome and Firefox. Firefox saves WebM and manages only about 15 pictures per second at 1920x1080 here |

**How a recording is written.** The first idea, short files joined at the end, was not needed. Windows writes the
crash-safe kind of MP4 (many small pieces). When the recording ends, `Mp4Pieces.Finish` adds one ordinary index and turns
the pieces into a normal MP4 by changing 16 bytes, without copying anything. The same step repairs a recording after a
crash, at the next start of the app.

**What was measured** (this laptop, in normal use):

| Check | Result |
|---|---|
| Two screens (1920x1080 at 125% and 2560x1440 at 100%): an application dragged between them, half on each, resized, minimized | 529 of 529 pictures correct |
| Each screen and three areas on each, compared with screenshots; one video going from one screen to the other | right place, size and exact pixel. This found a fault: areas beginning at an odd pixel were one pixel off with the Intel driver. Fixed |
| Window changing its size while recorded, 10 runs of about 180 changes | about 6,700 pictures, none distorted, cut off or partly empty |
| 10 minutes with the PC busy (builds and browser tests alongside) | 18,003 pictures, none dropped or skipped; sound 3 ms from the picture at the end (median), worst of 309 markers 105 ms; 1.2% processor |
| Two pauses | sound within 18 ms of the picture everywhere |
| Program killed after about 7 s | 7.2 s recovered |
| Halted for 12 s, as in sleep | recording ended and saved, reason shown |
| Sound device lost while recording (simulated) | recording continued, sound came back |
| File over 4 GB (4.69 GB, 104 s of noise) | all 6,240 pictures and all sound readable |
| Disk filling up while recording | ended and saved in time |
| Going on with another window in the same video, three times, also while paused | correct and undistorted |
| Browser version, made-up pictures: resizing, camera, pause, switching, area | correct; sound within 50 ms, no drift |
| Speaker and microphone together, one pause, also as own files | nothing lost; sound 13 ms from the picture at the end |
| Shortcuts and tray menu, also with the window closed | 13 of 13 checks |
| Browser version, real sharing of a tab in Edge and Chrome, also while its own tab is hidden | even 30 fps, sound within 40 ms |

Repeat with `Takestead.Proof` (`record`, `markers`, `check`, `window-test`, `big-file`, `finish`) and `dotnet test`. Use
`--behind` for `markers`, and start the app with `--behind --settings FILE`: then nothing gets in the way of the person at
the PC.

**Learned on the way**

- Windows raises `FrameArrived` while holding its own lock, so using the event could make a recording hang forever.
  Pictures are collected by a thread of ours.
- Capture objects belong to the kind of thread that created them: always go through `Recorder.Prepare` or `Start`.
- While a window is resized, Windows reports the new size before the picture has it. The real end of the picture is
  therefore measured in the picture itself.
- A restored window is empty until its program has painted it: the previous picture is kept meanwhile.
- Taking thumbnails can halt the whole desktop (0.2 to 0.4 s measured): never on a timer.
- The control bar has no menus, because a menu is its own window and would be in the video.
- Browsers slow down pages in hidden tabs, so the browser version draws in a worker.
- A browser's recorder counts sound and picture each from their own first piece. Both must flow before it starts, or one
  is late for the whole video. Shared sound also takes about 40 ms longer than the picture.
- A browser's sound track in which nothing ever arrives cuts the whole video short, so silence is always mixed in.
- The first recording in a browser that was just started takes 2 to 4 seconds to wake up, on a busy PC up to 14, and the
  pictures of that time are thrown away. Version 1.0.0 waited at most 1.5 seconds for it, so a short video could end up
  with sound but no picture. Now the page wakes the browser when it opens, waits until pictures are really written before
  it says that it records, and checks every finished video for a picture.
- Firefox writes nothing at all when the chosen format names a sound format but there is no sound track.
- Edge and Chrome also write MP4 in pieces, but count from the start of each piece, and the lengths of their pictures are only
  roughly right: the time at which a piece begins is exact. The editor uses that time, or sound and picture would drift.
- Browsers write WebM without its length. The page fills it in, or players cannot jump to a place.

**Still open after version 1.0**

- Unplug a screen while recording.
- The camera with an open lens in good light.
- Install and record on a clean PC, on Windows 11, and with other graphics chips.
- Browser version: a whole screen with its sound in Edge and Chrome, shared by hand.
- Perhaps a signature, so that Windows does not warn.

## 7. Review: what changed after checking the draft

| Problem found | Change |
|---|---|
| The first idea was to build on ScreenRecorderLib, but it has an open crash report for laptops with a second monitor. | Own engine on Windows APIs, proven first in M0. |
| A normal MP4 is unreadable if the app crashes. The crash-safe kind (fragmented) is only documented as safe up to 4 GB, about an hour. | Solved without segments: the crash-safe kind is turned into a normal MP4 at the end (section 6). Checked above 4 GB. |
| Windows' MP4 writer takes one sound track, but the editor will need voice and system sound apart. | Optional separate sound files next to the video. |
| Windows sends no sound data while the speaker is silent, and the microphone and speaker clocks drift apart. | Fill the silence and correct drift. Checked in M0 with a 10-minute recording. |
| Recording one window misses its pop-up dialogs and some menus. This is a Windows limitation. | The app says so and suggests screen or area. A "follow window including pop-ups" mode is a later option. |
| On Windows 10 a yellow border shows around the recorded screen or window. It can only be turned off from build 20348; this PC is 19045. | Accept in version 1. M0 confirmed that it is not in the video. If it is disruptive, add Desktop Duplication as a second method for screens. |
| The default Videos folder is on C:, which has 10 GB free. Medium quality needs roughly 3.6 GB per hour. | Ask for the folder on first start, show free space, stop cleanly before the disk is full. |
| A cropped browser recording can freeze when its tab is in the background. | Process frames in a worker, and record directly when no crop is used. |

## 8. Known risks

- **Own engine is more work than a library.** M0 limits the risk; the fallback is ScreenRecorderLib.
- **Two graphics chips.** This laptop has Intel HD 530 and GeForce GTX 960M. The encoder must run on the right one,
  with a software fallback.
- **Screens.** Tested with two of different size and scaling. Not tested: unplugging one while recording, three screens, and
  drawing an area by hand on the second one (the area itself was tested there).
- **Unsigned installer.** Windows SmartScreen will warn until the app is signed.
- **Protected video** (Netflix and similar) records as black. That is intended by Windows and will not be bypassed.

## 9. Sources

- ScreenRecorderLib: https://github.com/sskodje/ScreenRecorderLib (issues 179, 332, 366)
- Capture border: https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.graphicscapturesession.isborderrequired
- Capture size changes: https://learn.microsoft.com/en-us/uwp/api/windows.graphics.capture.direct3d11captureframepool.recreate
- MP4 writer limits: https://learn.microsoft.com/en-us/windows/win32/medfound/mpeg-4-file-sink
- Browser capture: https://developer.mozilla.org/en-US/docs/Web/API/MediaDevices/getDisplayMedia
