# ScreenPath

A tiny Windows tray app: when you take a screenshot with **Win+Shift+S** (or Print Screen), the clipboard gets the
**path of the saved file** instead of the image. Toggle it off and screenshots paste as images like normal.

Handy for pasting screenshots into terminals, AI coding tools, chat, docs, or anything that wants a file path.

![Snip with Win+Shift+S, press Ctrl+V in a terminal, and the screenshot's file path is pasted](docs/demo-terminal.gif)

Paste the path into Claude Code and it attaches the screenshot as an image:

![Snip an error, paste the path into Claude Code, and Claude reads the screenshot](docs/demo-claude.gif)

## Install

**Scoop**

```powershell
scoop bucket add screenpath https://github.com/nephh/screenpath
scoop install screenpath
```

Then open **ScreenPath** from the Start menu.

**winget** (once the package is approved)

```powershell
winget install nephh.ScreenPath
```

Then press Win+R and run `ScreenPath` (winget installs portable apps without a Start menu entry). Turn on
*Start with Windows* from the tray menu so you never have to launch it by hand again.

**Direct download**

Grab **ScreenPath.exe** from the [latest release](https://github.com/nephh/screenpath/releases/latest)
and run it. It's a single ~2 MB file: no installer, no .NET runtime needed. Windows 10/11, x64.

> Windows SmartScreen may say "Windows protected your PC" because the exe isn't code-signed yet.
> Click **More info → Run anyway**. Each release also includes a SHA-256 checksum file to verify the download.

## Use

Start ScreenPath. An icon appears in the system tray (bottom right; it may be under the `^` overflow
arrow; drag it onto the taskbar to keep it visible).

- **Left-click the icon**: turn on/off. Blue = on (paths), gray = off (images).
- **Optional hotkey**: none by default, so it never steals a shortcut you already use. Right-click ->
  *Set toggle hotkey...* and press the combination you want. Combos already registered by another app are rejected.
- **Right-click** for options:
  - *Clipboard gets*: **Path only**, or **Path + keep the image** (text apps like terminals/editors paste the path,
    image apps like Paint/Discord paste the image; note some apps prefer the image when both are present).
  - *Path format*: **Windows** (`C:\Users\...`), **forward slashes** (`C:/Users/...`), or **WSL**
    (`/mnt/c/Users/...`) for pasting into a WSL terminal, plus *Wrap in quotes*. WSL paths are single-quoted
    automatically when they contain spaces. See [Using it with WSL](#using-it-with-wsl).
  - *Copy last screenshot's path*: works even while turned off.
  - *When Windows starts*: **Start with Windows** on/off, plus what state to begin in at sign-in:
    **turned on**, **turned off**, or **as I left it** (default). Remembered in settings. Only applies when Windows
    launches it; starting it by hand keeps whatever state it was last in.
  - *Edit settings file...*: `%APPDATA%\ScreenPath\settings.ini`, reloaded automatically on save
    (hotkey, extra folders to watch, etc.).

**Requirement:** Snipping Tool's *Automatically save screenshots* setting must be on (it is by default). The app
doesn't save anything itself; it points at the file Snipping Tool saves to your Screenshots folder.

### Using it with WSL

If your terminal runs WSL (Ubuntu, etc.), Linux programs can't open `C:\...` paths. Right-click the tray icon ->
*Path format* -> **WSL**, and screenshots paste as Linux paths instead:

```
'/mnt/c/Users/you/Pictures/Screenshots/Screenshot 2026-12-20 101530.png'
```

This works with Claude Code running inside WSL too: paste the path and it attaches the screenshot.

**Changed where WSL mounts your drives?** WSL puts the C: drive at `/mnt/c` unless the `root` option under
`[automount]` in `/etc/wsl.conf` says otherwise. If yours is different, tell ScreenPath:

1. In WSL, run `grep -A3 automount /etc/wsl.conf` to see your setting. For example, `root = /` puts the C: drive at
   `/c`, and `root = /win/` puts it at `/win/c`. No output means the default, `/mnt`, so there's nothing to change.
2. Right-click the tray icon -> *Edit settings file...* and set `wsl_mount_root` to the same value:
   ```ini
   wsl_mount_root=/
   ```
3. Save. ScreenPath picks up the change right away, and the menu shows the new path (for example *WSL (/c/...)*).

## How it works

Snipping Tool puts the image on the clipboard and saves a PNG to the Screenshots folder at nearly the same time.
The app listens for clipboard changes (`AddClipboardFormatListener`) and for new files in the Screenshots folder
(`ReadDirectoryChangesW` via `FileSystemWatcher`). When an image hits the clipboard and a new image file appears
within 3 seconds of each other (in either order), it replaces the clipboard contents with the path. Images copied
from anywhere else have no matching new file, so they're left alone. Everything is event-driven: zero CPU while
idle, ~3 MB private memory.

## Troubleshooting

Run with `--log` to write a diagnostic log to `%APPDATA%\ScreenPath\log.txt` (shows each clipboard change,
which app owned it, each new file, and match timings).

## Build from source

Needs the .NET 10 SDK and the Visual Studio C++ build tools (for the NativeAOT linker).

```powershell
.\build.ps1      # -> dist\ScreenPath.exe (single native exe, no runtime needed)
```
