# SteadyRec

A free, open source screen recorder for Windows. No licence key, no account, no watermark, no time limit, and nothing is
sent over the internet.

![The main window](docs/pictures/1-main-window.png)

- Record **a screen**, **an area** or **one application**. An application is followed wherever it goes: moving it to
  another screen or resizing it never stretches or garbles the video.
- Record **what the PC plays** and **a microphone** together, each with its own device, volume and level meter.
- Add **a camera** in a corner of the video, or as its own file.
- **Pause** at any time, and **go on with another screen or application** in the same video.
- A small **control bar** and **shortcuts in every program**: Ctrl+Shift+F9 records and stops, Ctrl+Shift+F10 pauses.
- Choose where recordings are saved, and open that folder with one click.
- If the PC crashes, the recording is repaired at the next start. Only the last second is missing.

Needs Windows 10 version 2004 or newer, 64-bit.

## Install

There is no release to download yet. Until then, take both packages from the latest build under
[Actions](https://github.com/ZsoltDunai/SteadyRec/actions) (needs a GitHub login), or build them yourself.

- **Portable:** unpack `SteadyRec-…-portable.zip` anywhere and start `SteadyRec.exe`. It keeps its settings in that folder.
- **Installer:** run `SteadyRec-….msi`. It installs for you only and needs no administrator.

Neither is signed yet, so Windows may warn at the first start.

There is also a [browser version](web/index.html) for quick recordings in Edge, Chrome or Firefox. It cannot choose a speaker, open the
folder or use shortcuts in other programs, because browsers do not allow that.

## Good to know

- One video keeps one size. When an application changes its size, it is fitted in without stretching:

  ![Four moments of one video](docs/pictures/2-one-video-four-sizes.png)
- Windows 10 shows a yellow border around what is recorded. It is not in the video.
- Recording one application leaves out its pop-up windows and some menus. Record the screen or an area to have them too.
- Protected video, such as Netflix, is black in recordings. Windows intends that.
- When the PC goes to sleep, the recording ends and is saved.

## What comes next

A small editor: cut, sound levels, zoom and captions. See the [plan](docs/EDITOR-PLAN.md).

## Build it yourself

With the .NET 10 SDK on Windows:

```powershell
dotnet build SteadyRec.slnx -c Release
dotnet test tests/SteadyRec.Tests -c Release
./tools/publish.ps1     # portable zip and installer in dist/
```

`src/SteadyRec.Core` has everything without Windows calls, `src/SteadyRec.Capture` the recording engine,
`src/SteadyRec.App` the window, and `src/SteadyRec.Proof` a console program with measuring tools: for example
`window-test`, which records a window through 180 size changes and checks every picture. See [PLAN.md](PLAN.md) for the
design and what was measured.

## Licence

[MIT](LICENSE). The libraries used are listed in [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
