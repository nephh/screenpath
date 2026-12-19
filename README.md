# Screenshot Path Clip

A tiny Windows tray app: when you take a screenshot with **Win+Shift+S** (or Print Screen), the clipboard gets the
**path of the saved file** instead of the image. Toggle it off and screenshots paste as images like normal.

Handy for pasting screenshots into terminals, AI coding tools, chat, docs, or anything that wants a file path.

![Snip with Win+Shift+S, press Ctrl+V in a terminal, and the screenshot's file path is pasted](docs/demo-terminal.gif)

Paste the path into Claude Code and it attaches the screenshot as an image:

![Snip an error, paste the path into Claude Code, and Claude reads the screenshot](docs/demo-claude.gif)

## Install

**Scoop**

```powershell
scoop bucket add screenshot-path-clip https://github.com/nephh/screenshot-path-clip
scoop install screenshot-path-clip
```

Then open **Screenshot Path Clip** from the Start menu.

**winget** (once the package is approved)

```powershell
winget install nephh.ScreenshotPathClip
```

Then press Win+R and run `ScreenshotPathClip` (winget installs portable apps without a Start menu entry). Turn on
*Start with Windows* from the tray menu so you never have to launch it by hand again.

**Direct download**

Grab **ScreenshotPathClip.exe** from the [latest release](https://github.com/nephh/screenshot-path-clip/releases/latest)
and run it. It's a single ~2 MB file: no installer, no .NET runtime needed. Windows 10/11, x64.

> Windows SmartScreen may say "Windows protected your PC" because the exe isn't code-signed yet.
> Click **More info → Run anyway**. Each release also includes a SHA-256 checksum file to verify the download.

## Use

Run `dist\ScreenshotPathClip.exe`. An icon appears in the system tray (bottom right; it may be under the `^` overflow
arrow; drag it onto the taskbar to keep it visible).

- **Left-click the icon**: turn on/off. Blue = on (paths), gray = off (images).
- **Optional hotkey**: none by default, so it never steals a shortcut you already use. Right-click ->
  *Set toggle hotkey...* and press the combination you want. Combos already registered by another app are rejected.
- **Right-click** for options:
  - *Clipboard gets*: **Path only**, or **Path + keep the image** (text apps like terminals/editors paste the path,
    image apps like Paint/Discord paste the image; note some apps prefer the image when both are present).
  - *Path format*: wrap in quotes, forward slashes (`C:/Users/...`).
  - *Copy last screenshot's path*: works even while turned off.
  - *When Windows starts*: **Start with Windows** on/off, plus what state to begin in at sign-in:
    **turned on**, **turned off**, or **as I left it** (default). Remembered in settings. Only applies when Windows
    launches it; starting it by hand keeps whatever state it was last in.
  - *Edit settings file...*: `%APPDATA%\ScreenshotPathClip\settings.ini`, reloaded automatically on save
    (hotkey, extra folders to watch, etc.).

**Requirement:** Snipping Tool's *Automatically save screenshots* setting must be on (it is by default). The app
doesn't save anything itself; it points at the file Snipping Tool saves to your Screenshots folder.

## How it works

Snipping Tool puts the image on the clipboard and saves a PNG to the Screenshots folder at nearly the same time.
The app listens for clipboard changes (`AddClipboardFormatListener`) and for new files in the Screenshots folder
(`ReadDirectoryChangesW` via `FileSystemWatcher`). When an image hits the clipboard and a new image file appears
within 3 seconds of each other (in either order), it replaces the clipboard contents with the path. Images copied
from anywhere else have no matching new file, so they're left alone. Everything is event-driven: zero CPU while
idle, ~3 MB private memory.

## Build

Needs the .NET 10 SDK and the Visual Studio C++ build tools (for the NativeAOT linker).

```powershell
.\build.ps1      # -> dist\ScreenshotPathClip.exe (single native exe, no runtime needed)
```

### Releasing

Push a version tag (the tag sets the exe's version). GitHub Actions builds the exe, publishes a release, updates
the Scoop manifest in `bucket/`, and (if the `WINGET_TOKEN` secret is set) submits the new version to winget:

```powershell
git tag v1.0.1; git push origin v1.0.1
```

## Troubleshooting

Run with `--log` to write a diagnostic log to `%APPDATA%\ScreenshotPathClip\log.txt` (shows each clipboard change,
which app owned it, each new file, and match timings).
