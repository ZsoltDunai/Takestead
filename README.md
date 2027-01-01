# Takestead

A free, open source screen recorder and editor for Windows, with a small version for the browser. No licence key, no account,
no watermark, no time limit, and nothing is sent over the internet.

![The main window, with the four steps to a recording](docs/pictures/1-main-window.png)

**Four steps to a recording:** choose what to record (1), check the sound (2) and the folder (3), and press **Record** (4).
Stop with the small control bar on the screen, or with Ctrl+Shift+F9. Then press **Edit** to cut the video, or open the folder.

## What it can do

- Record **a screen**, **an area** or **one application**. An application is followed wherever it goes: moving it to
  another screen or resizing it never stretches or garbles the video.
- Record **what the PC plays** and **a microphone** together, each with its own device, volume and level meter.
- Add **a camera** in a corner of the video, or as its own file.
- **Pause** at any time, and **go on with another screen or application** in the same video.
- A small **control bar** and **shortcuts in every program**: Ctrl+Shift+F9 records and stops, Ctrl+Shift+F10 pauses.
- Choose where recordings are saved, and open that folder with one click.
- If the PC crashes, the recording is repaired at the next start. Only the last second is missing.
- **Edit** right away: cut, zoom in, add captions, cover something private, set the sound, and save as a new video.

Needs Windows 10 version 2004 or newer, 64-bit.

## Install

**[Download the latest version](https://github.com/ZsoltDunai/Takestead/releases/latest)** and choose one of the two:

- **Installer:** run `Takestead-….msi`. It installs for you only and needs no administrator. Then start **Takestead** from the
  Start menu.
- **Portable:** nothing is installed. Unpack `Takestead-…-portable.zip` anywhere, for example with a right-click and
  **Extract all**, and open the new folder:

  | File | |
  |---|---|
  | `Takestead.exe` | The recorder and editor. Double-click to start |
  | `Takestead in the browser.html` | The [browser version](#in-the-browser). Double-click to open it |
  | `portable.txt` | While it is there, the settings are kept in this folder |

Neither is signed yet, so Windows may warn at the first start: choose **More info**, then **Run anyway**. That start can also
take up to a minute, because Windows checks the new file. After that it takes 2 to 3 seconds.

## In the browser

For a quick recording without starting a program, also on a PC where you may not run one. Double-click
`Takestead in the browser.html` in the portable folder, or choose **Takestead in the browser** in the Start menu after installing. Only
need this one? Download `Takestead-…-browser.html` from the [same page](https://github.com/ZsoltDunai/Takestead/releases/latest).

![The browser version, with the steps to a recording](docs/pictures/5-browser-version.png)

1. Press **Choose what to record…**. The browser asks for a screen, a window or a tab. For sound, take a whole screen or a tab
   and tick the sound option there.
2. Only a part of it? Drag a box over the picture.
3. Press **Record**, and the same button again to stop. Right after opening the browser it can take some seconds to begin.
4. The video is in your downloads folder, or in the one you choose here.

Edge and Chrome work best: they save MP4. Firefox saves WebM, with fewer pictures per second. Leave the tab open while it records. The
browser version has no editor, but the Windows program can edit its MP4 videos. It cannot choose a speaker, use shortcuts in other programs
or repair a video after a crash, because browsers do not allow that.

## Editing

Press **Edit** after a recording, or **Edit a recording…** for an earlier one.

![The editor](docs/pictures/6-editor.png)

- **Split** (S) cuts at the red line, **Delete** takes a piece out. Drag the ends of a piece to trim it, or its middle to
  move it. Everything can be undone, and the recording itself is never changed.
- **Zoom** enlarges a part of the picture, **Caption** writes on it, **Cover** puts a black box over something private. Drag
  them in the picture, and their ends in the timeline.
- Space plays, the arrow keys go picture by picture, Ctrl with an arrow key goes to the next cut.
- **Add recording…** puts another video behind the first.
- Switch on **Record for editing** before recording to set the PC sound, the microphone and the camera apart afterwards.
- **Quick save** copies the pictures instead of encoding them again. It takes seconds and loses no quality, but only works for
  plain cuts, and a piece can begin up to 2 seconds later than you cut.

The edit is kept in a small `.edit.json` file next to the recording, so you can go on another day.

## Good to know

- One video keeps one size. When an application changes its size, it is fitted in without stretching:

  ![Four moments of one video](docs/pictures/2-one-video-four-sizes.png)
- Windows 10 shows a yellow border around what is recorded. It is not in the video.
- Recording one application leaves out its pop-up windows and some menus. Record the screen or an area to have them too.
- Protected video, such as Netflix, is black in recordings. Windows intends that.
- When the PC goes to sleep, the recording ends and is saved.
- The editor opens MP4 files with H.264 video and AAC sound, also from other programs. Videos filmed upright are refused.

## What is not tested yet

Takestead was built and tested on one Windows 10 laptop with Intel graphics, with one and with two screens. Not tried yet:
Windows 11, other graphics chips, and unplugging a screen while recording. If something does not work, please
[open an issue](https://github.com/ZsoltDunai/Takestead/issues).

The [plan](PLAN.md) and the [editor's plan](docs/EDITOR-PLAN.md) say what was built and measured.

## Build it yourself

With the .NET 10 SDK on Windows:

```powershell
dotnet build Takestead.slnx -c Release
dotnet test tests/Takestead.Tests -c Release
./tools/publish.ps1     # portable zip and installer in dist/
```

`src/Takestead.Core` has everything without Windows calls, `src/Takestead.Capture` the recording engine,
`src/Takestead.Editing` reading, playing and saving for the editor, `src/Takestead.App` the windows, and `src/Takestead.Proof` a console program with measuring tools: for example
`window-test`, which records a window through 180 size changes and checks every picture. See [PLAN.md](PLAN.md) for the
design and what was measured.

## Licence

[MIT](LICENSE). The libraries used are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
