using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using static ScreenPath.Native;

namespace ScreenPath;

/// <summary>
/// Tray app: when a Win+Shift+S snip lands on the clipboard AND a new file appears in the Screenshots
/// folder at (nearly) the same moment, replace the clipboard image with the file's path.
/// Everything is event-driven (clipboard listener + directory change notifications), so idle CPU is zero.
/// </summary>
internal static unsafe class App
{
    const string ClassName = "ScreenPath.Window";
    const string AppName = "ScreenPath";
    const uint WM_TRAY = WM_APP + 1;
    const uint WM_NEWFILE = WM_APP + 2;
    const uint WM_SETTINGS_CHANGED = WM_APP + 3;
    const int HotkeyId = 1;
    /// <summary>Max gap between "image hit the clipboard" and "file appeared" to treat them as one snip.</summary>
    const long MatchWindowMs = 3000;

    // Menu command ids (also accepted via WM_COMMAND so the app can be scripted/tested)
    const int ID_TOGGLE = 100, ID_COPY_LAST = 101, ID_OPEN_FOLDER = 102;
    const int ID_MODE_PATH = 110, ID_MODE_BOTH = 111;
    const int ID_QUOTE = 120, ID_STYLE_WINDOWS = 121, ID_STYLE_FORWARD = 122, ID_STYLE_WSL = 123;
    const int ID_STARTUP = 130, ID_BOOT_ON = 131, ID_BOOT_OFF = 132, ID_BOOT_REMEMBER = 133, ID_SETTINGS = 140, ID_SET_HOTKEY = 150, ID_CLEAR_HOTKEY = 151, ID_EXIT = 199;

    static nint _hwnd;
    static uint _msgTaskbarCreated;
    static uint _cfPng;
    static Settings _s = null!;
    static nint _iconOn, _iconOff;
    static List<string> _folders = [];
    static readonly List<FileSystemWatcher> _watchers = [];
    static FileSystemWatcher? _settingsWatcher;
    static readonly ConcurrentQueue<string> _newFiles = new();
    static readonly Stopwatch _clock = Stopwatch.StartNew();
    static string? _lastScreenshot;
    static string? _hotkeyError;

    // Pending halves of a match
    static long _imageAt = -1;
    static uint _imageSeq;
    static long _fileAt = -1;
    static string? _filePath;
    static uint _ownSeq;

    static long Now => _clock.ElapsedMilliseconds;

    static int Main(string[] args)
    {
        string? watchOverride = null;
        bool autostart = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--log": Log.Enabled = true; break;
                case Settings.AutostartArg: autostart = true; break;
                case "--watch" when i + 1 < args.Length: watchOverride = args[++i]; break;
                case "--write-icon" when i + 1 < args.Length: Icons.WriteIco(args[++i]); return 0;
            }
        }

        CreateMutexW(0, 0, @"Local\ScreenPath.SingleInstance");
        if (Marshal.GetLastPInvokeError() == ERROR_ALREADY_EXISTS)
        {
            MessageBoxW(0, $"{AppName} is already running.\nLook for its icon in the system tray (bottom right).", AppName, MB_OK | MB_ICONINFORMATION);
            return 0;
        }

        // The app before its rename (v1.0.0, "Screenshot Path Clip") would swap the clipboard too: ask it to exit.
        nint legacy = FindWindowW("ScreenshotPathClip.Window", null);
        if (legacy != 0) PostMessageW(legacy, WM_COMMAND, ID_EXIT, 0);

        _s = Settings.Load();
        if (autostart && _s.OnWindowsStartup != StartupState.Remember)
        {
            bool on = _s.OnWindowsStartup == StartupState.On;
            if (_s.Enabled != on) { _s.Enabled = on; _s.Save(); }
        }
        Settings.RefreshStartupEntry();
        _cfPng = RegisterClipboardFormatW("PNG");
        int iconSize = Math.Max(16, GetSystemMetrics(SM_CXSMICON));
        _iconOn = Icons.CreateHIcon(iconSize, on: true);
        _iconOff = Icons.CreateHIcon(iconSize, on: false);

        nint hInstance = GetModuleHandleW(0);
        fixed (char* cls = ClassName)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &WndProc,
                hInstance = hInstance,
                hIcon = _iconOn,
                hIconSm = _iconOn,
                lpszClassName = cls,
            };
            if (RegisterClassExW(&wc) == 0) return Fail("RegisterClassEx failed");
        }
        // Hidden top-level window (not message-only, so it receives the TaskbarCreated broadcast).
        _hwnd = CreateWindowExW(0, ClassName, AppName, 0, 0, 0, 0, 0, 0, 0, hInstance, 0);
        if (_hwnd == 0) return Fail("CreateWindowEx failed");

        _msgTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        if (AddClipboardFormatListener(_hwnd) == 0) return Fail("AddClipboardFormatListener failed");

        _folders = ResolveFolders(watchOverride);
        StartWatchers();
        StartSettingsWatcher();
        _lastScreenshot = FindNewestScreenshot();
        AddTrayIcon();
        RegisterToggleHotkey();
        Log.Write($"started{(autostart ? " by Windows" : "")}; on_windows_startup={_s.OnWindowsStartup} enabled={_s.Enabled} mode={_s.Mode} folders=[{string.Join("; ", _folders)}] hotkey='{_s.Hotkey}' {_hotkeyError}");

        if (Settings.FirstRun)
            ShowBalloon($"{AppName} is running",
                "Screenshots (Win+Shift+S) now copy as file paths. Click this tray icon to switch back to images. Right-click for options.");

        MSG msg;
        while (GetMessageW(&msg, 0, 0, 0) > 0)
        {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
        return 0;
    }

    static int Fail(string what)
    {
        MessageBoxW(0, $"{what} (error {Marshal.GetLastPInvokeError()}).", AppName, MB_OK | MB_ICONWARNING);
        return 1;
    }

    [UnmanagedCallersOnly]
    static nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            switch (msg)
            {
                case WM_CLIPBOARDUPDATE: OnClipboardUpdate(); return 0;
                case WM_NEWFILE: OnNewFiles(); return 0;
                case WM_SETTINGS_CHANGED: OnSettingsFileChanged(); return 0;
                case WM_HOTKEY:
                    if (wParam == HotkeyId) SetEnabled(!_s.Enabled, fromHotkey: true);
                    return 0;
                case WM_TRAY:
                    uint ev = (uint)(lParam & 0xFFFF);
                    if (ev is NIN_SELECT or NIN_KEYSELECT) SetEnabled(!_s.Enabled, fromHotkey: false);
                    else if (ev == WM_CONTEXTMENU) ShowMenu();
                    return 0;
                case WM_COMMAND:
                    HandleCommand((int)(wParam & 0xFFFF));
                    return 0;
                case WM_DESTROY:
                    Shutdown();
                    PostQuitMessage(0);
                    return 0;
            }
            if (msg == _msgTaskbarCreated && msg != 0)
            {
                AddTrayIcon(); // Explorer restarted: our icon is gone, put it back
                return 0;
            }
        }
        catch (Exception e)
        {
            Log.Write("error: " + e);
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    // ------------------------------------------------------------------ core matching

    static void OnClipboardUpdate()
    {
        uint seq = GetClipboardSequenceNumber();
        if (seq == _ownSeq || GetClipboardOwner() == _hwnd) return; // our own write

        bool image = IsClipboardFormatAvailable(CF_DIB) != 0
                  || IsClipboardFormatAvailable(CF_DIBV5) != 0
                  || IsClipboardFormatAvailable(CF_BITMAP) != 0
                  || (_cfPng != 0 && IsClipboardFormatAvailable(_cfPng) != 0);
        if (Log.Enabled) Log.Write($"clipboard seq={seq} image={image} owner={ClipboardOwnerName()}");

        if (!image) { _imageAt = -1; return; }
        _imageAt = Now;
        _imageSeq = seq;
        TryMatch();
    }

    static void OnNewFiles()
    {
        while (_newFiles.TryDequeue(out var path))
        {
            _lastScreenshot = path;
            _fileAt = Now;
            _filePath = path;
            Log.Write($"new file {path}");
        }
        TryMatch();
    }

    static void TryMatch()
    {
        if (!_s.Enabled || _imageAt < 0 || _fileAt < 0) return;

        if (Math.Abs(_imageAt - _fileAt) > MatchWindowMs)
        {
            // Unrelated events: drop whichever is older and keep waiting for its partner.
            if (_imageAt < _fileAt) _imageAt = -1; else _fileAt = -1;
            return;
        }
        if (GetClipboardSequenceNumber() != _imageSeq)
        {
            Log.Write("clipboard changed again since the image; waiting for the next update");
            return;
        }

        string path = _filePath!;
        long gap = _fileAt - _imageAt;
        _imageAt = _fileAt = -1;
        bool ok = WriteClipboard(FormatPath(path), keepImage: _s.Mode == ClipMode.PathAndImage);
        Log.Write($"match (file {(gap >= 0 ? "+" : "")}{gap}ms vs image) -> {(ok ? "clipboard replaced" : "FAILED to write clipboard")}");
    }

    internal static string FormatPath(string path) => FormatPath(path, _s.Style, _s.Quote, _s.WslMountRoot);

    internal static string FormatPath(string path, PathStyle style, bool quote, string wslMountRoot)
    {
        if (style == PathStyle.Wsl)
        {
            path = ToWslPath(path, wslMountRoot);
            // Single quotes: nothing inside is special to bash/zsh except ' itself, written as '\''
            bool needsQuotes = quote || path.AsSpan().IndexOfAny(" '\"$`\\!&;|<>()*?[]{}#~") >= 0;
            return needsQuotes ? "'" + path.Replace("'", "'\\''") + "'" : path;
        }
        if (style == PathStyle.ForwardSlashes) path = path.Replace('\\', '/');
        if (quote) path = $"\"{path}\"";
        return path;
    }

    /// <summary>C:\Users\me\a.png -> /mnt/c/Users/me/a.png. \\wsl$\Distro\home\a.png -> /home/a.png.
    /// Other network paths have no WSL equivalent, so they just get forward slashes.</summary>
    static string ToWslPath(string path, string mountRoot)
    {
        if (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        {
            string root = mountRoot.TrimEnd('/');
            return $"{root}/{char.ToLowerInvariant(path[0])}{path[2..].Replace('\\', '/')}";
        }
        foreach (var prefix in new[] { @"\\wsl$\", @"\\wsl.localhost\" })
        {
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            int slash = path.IndexOf('\\', prefix.Length); // end of the distro name
            return slash < 0 ? "/" : path[slash..].Replace('\\', '/');
        }
        return path.Replace('\\', '/');
    }

    // ------------------------------------------------------------------ clipboard

    static bool WriteClipboard(string text, bool keepImage)
    {
        if (!OpenClipboardWithRetry()) return false;
        try
        {
            var keep = new List<(uint Format, nint Mem)>();
            if (keepImage)
            {
                foreach (uint fmt in (ReadOnlySpan<uint>)[_cfPng, CF_DIBV5, CF_DIB])
                {
                    if (fmt == 0 || IsClipboardFormatAvailable(fmt) == 0) continue;
                    nint h = GetClipboardData(fmt); // forces delayed rendering if the owner uses it
                    nint copy = h == 0 ? 0 : CloneGlobal(h);
                    if (copy != 0) keep.Add((fmt, copy));
                }
            }

            EmptyClipboard();
            nint str = AllocUnicode(text);
            if (SetClipboardData(CF_UNICODETEXT, str) == 0) GlobalFree(str);
            foreach (var (fmt, mem) in keep)
                if (SetClipboardData(fmt, mem) == 0) GlobalFree(mem);
        }
        finally
        {
            CloseClipboard();
            _ownSeq = GetClipboardSequenceNumber();
        }
        return true;
    }

    static bool OpenClipboardWithRetry()
    {
        for (int i = 0; i < 25; i++)
        {
            if (OpenClipboard(_hwnd) != 0) return true;
            Thread.Sleep(10); // another app holds it for a moment
        }
        Log.Write("could not open clipboard");
        return false;
    }

    static nint AllocUnicode(string s)
    {
        nint mem = GlobalAlloc(GMEM_MOVEABLE, (nuint)((s.Length + 1) * 2));
        char* p = (char*)GlobalLock(mem);
        s.AsSpan().CopyTo(new Span<char>(p, s.Length));
        p[s.Length] = '\0';
        GlobalUnlock(mem);
        return mem;
    }

    static nint CloneGlobal(nint src)
    {
        nuint size = GlobalSize(src);
        void* from = GlobalLock(src);
        if (from == null || size == 0) return 0;
        nint dst = GlobalAlloc(GMEM_MOVEABLE, size);
        void* to = GlobalLock(dst);
        Buffer.MemoryCopy(from, to, (long)size, (long)size);
        GlobalUnlock(dst);
        GlobalUnlock(src);
        return dst;
    }

    static string ClipboardOwnerName()
    {
        nint owner = GetClipboardOwner();
        if (owner == 0) return "(none)";
        uint pid;
        GetWindowThreadProcessId(owner, &pid);
        nint h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if (h == 0) return $"pid {pid}";
        char* buf = stackalloc char[520];
        uint size = 520;
        string name = QueryFullProcessImageNameW(h, 0, buf, &size) != 0 ? Path.GetFileName(new string(buf, 0, (int)size)) : $"pid {pid}";
        CloseHandle(h);
        return name;
    }

    // ------------------------------------------------------------------ folders

    static List<string> ResolveFolders(string? overrideDir)
    {
        var list = new List<string>();
        void Add(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            dir = Path.GetFullPath(Environment.ExpandEnvironmentVariables(dir.Trim()));
            if (list.Exists(d => d.Equals(dir, StringComparison.OrdinalIgnoreCase))) return;
            try { Directory.CreateDirectory(dir); list.Add(dir); }
            catch (Exception e) { Log.Write($"cannot use folder {dir}: {e.Message}"); }
        }

        if (overrideDir != null) { Add(overrideDir); return list; }
        Add(KnownScreenshotsFolder() ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots"));
        foreach (var extra in _s.ExtraFolders.Split(';', StringSplitOptions.RemoveEmptyEntries)) Add(extra);
        return list;
    }

    static string? KnownScreenshotsFolder()
    {
        var id = new Guid("b7bede81-df94-4682-a7d8-57a52620b86f"); // FOLDERID_Screenshots
        char* p = null;
        const uint KF_FLAG_DONT_VERIFY = 0x4000;
        int hr = SHGetKnownFolderPath(&id, KF_FLAG_DONT_VERIFY, 0, &p);
        try { return hr == 0 && p != null ? new string(p) : null; }
        finally { if (p != null) Marshal.FreeCoTaskMem((nint)p); }
    }

    static bool IsImageFile(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);
    }

    static void StartWatchers()
    {
        foreach (var w in _watchers) w.Dispose();
        _watchers.Clear();
        foreach (var dir in _folders)
        {
            var w = new FileSystemWatcher(dir)
            {
                NotifyFilter = NotifyFilters.FileName,
                IncludeSubdirectories = false,
            };
            w.Created += (_, e) => QueueFile(e.FullPath);
            w.Renamed += (_, e) => QueueFile(e.FullPath);
            w.EnableRaisingEvents = true;
            _watchers.Add(w);
        }
    }

    static void QueueFile(string path)
    {
        if (!IsImageFile(path)) return;
        _newFiles.Enqueue(path);
        PostMessageW(_hwnd, WM_NEWFILE, 0, 0); // hop onto the UI thread
    }

    static string? FindNewestScreenshot()
    {
        FileInfo? best = null;
        foreach (var dir in _folders)
        {
            try
            {
                foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
                    if (IsImageFile(f.Name) && (best == null || f.LastWriteTimeUtc > best.LastWriteTimeUtc)) best = f;
            }
            catch { }
        }
        return best?.FullName;
    }

    // ------------------------------------------------------------------ settings

    static void StartSettingsWatcher()
    {
        try
        {
            _settingsWatcher = new FileSystemWatcher(Settings.Dir, "settings.ini")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            FileSystemEventHandler h = (_, _) => PostMessageW(_hwnd, WM_SETTINGS_CHANGED, 0, 0);
            _settingsWatcher.Changed += h;
            _settingsWatcher.Created += h;
            _settingsWatcher.Renamed += (_, _) => PostMessageW(_hwnd, WM_SETTINGS_CHANGED, 0, 0);
            _settingsWatcher.EnableRaisingEvents = true;
        }
        catch (Exception e) { Log.Write("settings watcher failed: " + e.Message); }
    }

    static void OnSettingsFileChanged()
    {
        Thread.Sleep(30); // let the editor finish writing
        var fresh = Settings.TryLoad();
        if (fresh == null) return; // unreadable mid-save; a later change event will retry
        bool hotkeyChanged = fresh.Hotkey != _s.Hotkey;
        bool foldersChanged = fresh.ExtraFolders != _s.ExtraFolders;
        _s = fresh;
        if (hotkeyChanged && !HotkeyDialog.IsOpen) RegisterToggleHotkey();
        if (foldersChanged) { _folders = ResolveFolders(null); StartWatchers(); }
        UpdateTrayIcon();
        Log.Write($"settings reloaded; enabled={_s.Enabled} mode={_s.Mode} quote={_s.Quote} style={_s.Style}");
    }

    static void RegisterToggleHotkey()
    {
        UnregisterHotKey(_hwnd, HotkeyId);
        _hotkeyError = null;
        if (string.IsNullOrWhiteSpace(_s.Hotkey)) return;
        if (!Settings.TryParseHotkey(_s.Hotkey, out uint mods, out uint vk))
            _hotkeyError = $"Hotkey \"{_s.Hotkey}\" isn't valid";
        else if (RegisterHotKey(_hwnd, HotkeyId, mods | MOD_NOREPEAT, vk) == 0)
            _hotkeyError = $"Hotkey {_s.Hotkey} is taken by another app";
    }

    static void SetEnabled(bool on, bool fromHotkey)
    {
        _s.Enabled = on;
        _imageAt = _fileAt = -1;
        _s.Save();
        UpdateTrayIcon();
        Log.Write($"enabled={on}");
        if (fromHotkey && _s.NotifyOnHotkey)
            ShowBalloon(on ? "Copying screenshots as paths" : "Copying screenshots as images",
                        on ? "Snips now put the file path on the clipboard." : "Snips work like normal again.");
    }

    // ------------------------------------------------------------------ tray

    static NOTIFYICONDATAW NewNid() => new() { cbSize = (uint)sizeof(NOTIFYICONDATAW), hWnd = _hwnd, uID = 1 };

    static void AddTrayIcon()
    {
        var nid = NewNid();
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        nid.uCallbackMessage = WM_TRAY;
        nid.hIcon = _s.Enabled ? _iconOn : _iconOff;
        CopyToFixed(Tooltip(), nid.szTip, 128);
        Shell_NotifyIconW(NIM_ADD, &nid);
        nid.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIconW(NIM_SETVERSION, &nid);
    }

    static void UpdateTrayIcon()
    {
        var nid = NewNid();
        nid.uFlags = NIF_ICON | NIF_TIP | NIF_SHOWTIP;
        nid.hIcon = _s.Enabled ? _iconOn : _iconOff;
        CopyToFixed(Tooltip(), nid.szTip, 128);
        Shell_NotifyIconW(NIM_MODIFY, &nid);
    }

    static string Tooltip() => _s.Enabled
        ? $"{AppName}: ON\nScreenshots copy as file paths"
        : $"{AppName}: OFF\nScreenshots copy as images";

    static void ShowBalloon(string title, string text)
    {
        var nid = NewNid();
        nid.uFlags = NIF_INFO | NIF_REALTIME;
        nid.dwInfoFlags = NIIF_INFO | NIIF_NOSOUND | NIIF_RESPECT_QUIET_TIME;
        CopyToFixed(title, nid.szInfoTitle, 64);
        CopyToFixed(text, nid.szInfo, 256);
        Shell_NotifyIconW(NIM_MODIFY, &nid);
    }

    static void ShowMenu()
    {
        nint menu = CreatePopupMenu();
        string toggleText = "Copy screenshots as paths" + (_hotkeyError == null && _s.Hotkey.Length > 0 ? "\t" + _s.Hotkey : "");
        AppendMenuW(menu, MF_STRING | MF_DEFAULT | (_s.Enabled ? MF_CHECKED : 0), ID_TOGGLE, toggleText);
        if (_hotkeyError != null) AppendMenuW(menu, MF_STRING | MF_GRAYED, 0, _hotkeyError);
        AppendMenuW(menu, MF_SEPARATOR, 0, null);
        AppendMenuW(menu, MF_STRING | (_lastScreenshot == null ? MF_GRAYED : 0), ID_COPY_LAST, "Copy last screenshot's path");
        AppendMenuW(menu, MF_STRING, ID_OPEN_FOLDER, "Open Screenshots folder");
        AppendMenuW(menu, MF_SEPARATOR, 0, null);

        nint mode = CreatePopupMenu();
        AppendMenuW(mode, MF_STRING | (_s.Mode == ClipMode.PathOnly ? MF_CHECKED : 0), ID_MODE_PATH, "Path only");
        AppendMenuW(mode, MF_STRING | (_s.Mode == ClipMode.PathAndImage ? MF_CHECKED : 0), ID_MODE_BOTH, "Path + keep the image");
        AppendMenuW(menu, MF_POPUP, (nuint)mode, "Clipboard gets");

        nint fmt = CreatePopupMenu();
        AppendMenuW(fmt, MF_STRING | (_s.Style == PathStyle.Windows ? MF_CHECKED : 0), ID_STYLE_WINDOWS, "Windows (C:\\...)");
        AppendMenuW(fmt, MF_STRING | (_s.Style == PathStyle.ForwardSlashes ? MF_CHECKED : 0), ID_STYLE_FORWARD, "Forward slashes (C:/...)");
        AppendMenuW(fmt, MF_STRING | (_s.Style == PathStyle.Wsl ? MF_CHECKED : 0), ID_STYLE_WSL, $"WSL ({_s.WslMountRoot.TrimEnd('/')}/c/...)");
        AppendMenuW(fmt, MF_SEPARATOR, 0, null);
        AppendMenuW(fmt, MF_STRING | (_s.Quote ? MF_CHECKED : 0), ID_QUOTE, "Wrap in quotes");
        AppendMenuW(menu, MF_POPUP, (nuint)fmt, "Path format");

        AppendMenuW(menu, MF_STRING, ID_SET_HOTKEY, _s.Hotkey.Length == 0 ? "Set toggle hotkey..." : $"Change toggle hotkey ({_s.Hotkey})...");
        if (_s.Hotkey.Length > 0) AppendMenuW(menu, MF_STRING, ID_CLEAR_HOTKEY, "Remove toggle hotkey");
        bool startup = Settings.StartupEnabled;
        nint boot = CreatePopupMenu();
        AppendMenuW(boot, MF_STRING | (startup ? MF_CHECKED : 0), ID_STARTUP, "Start with Windows");
        AppendMenuW(boot, MF_SEPARATOR, 0, null);
        uint dim = startup ? 0 : MF_GRAYED;
        AppendMenuW(boot, MF_STRING | dim | (_s.OnWindowsStartup == StartupState.On ? MF_CHECKED : 0), ID_BOOT_ON, "Begin turned on");
        AppendMenuW(boot, MF_STRING | dim | (_s.OnWindowsStartup == StartupState.Off ? MF_CHECKED : 0), ID_BOOT_OFF, "Begin turned off");
        AppendMenuW(boot, MF_STRING | dim | (_s.OnWindowsStartup == StartupState.Remember ? MF_CHECKED : 0), ID_BOOT_REMEMBER, "Begin as I left it");
        AppendMenuW(menu, MF_POPUP, (nuint)boot, startup ? "When Windows starts" : "When Windows starts (off)");
        AppendMenuW(menu, MF_STRING, ID_SETTINGS, "Edit settings file...");
        AppendMenuW(menu, MF_SEPARATOR, 0, null);
        AppendMenuW(menu, MF_STRING, ID_EXIT, "Exit");

        POINT pt;
        GetCursorPos(&pt);
        SetForegroundWindow(_hwnd); // required so the menu closes when you click elsewhere
        int cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_NONOTIFY, pt.X, pt.Y, _hwnd, 0);
        PostMessageW(_hwnd, WM_NULL, 0, 0);
        DestroyMenu(menu); // also destroys the submenus
        if (cmd != 0) HandleCommand(cmd);
    }

    static void HandleCommand(int id)
    {
        switch (id)
        {
            case ID_TOGGLE: SetEnabled(!_s.Enabled, fromHotkey: false); break;
            case ID_COPY_LAST:
                if (_lastScreenshot != null) WriteClipboard(FormatPath(_lastScreenshot), keepImage: false);
                break;
            case ID_OPEN_FOLDER:
                if (_folders.Count > 0) Process.Start("explorer.exe", $"\"{_folders[0]}\"");
                break;
            case ID_MODE_PATH: _s.Mode = ClipMode.PathOnly; _s.Save(); break;
            case ID_MODE_BOTH: _s.Mode = ClipMode.PathAndImage; _s.Save(); break;
            case ID_QUOTE: _s.Quote = !_s.Quote; _s.Save(); break;
            case ID_STYLE_WINDOWS: _s.Style = PathStyle.Windows; _s.Save(); break;
            case ID_STYLE_FORWARD: _s.Style = PathStyle.ForwardSlashes; _s.Save(); break;
            case ID_STYLE_WSL: _s.Style = PathStyle.Wsl; _s.Save(); break;
            case ID_STARTUP:
                try { Settings.StartupEnabled = !Settings.StartupEnabled; }
                catch (Exception e) { Log.Write("startup toggle failed: " + e.Message); }
                break;
            case ID_BOOT_ON: _s.OnWindowsStartup = StartupState.On; _s.Save(); break;
            case ID_BOOT_OFF: _s.OnWindowsStartup = StartupState.Off; _s.Save(); break;
            case ID_BOOT_REMEMBER: _s.OnWindowsStartup = StartupState.Remember; _s.Save(); break;
            case ID_SET_HOTKEY:
                UnregisterHotKey(_hwnd, HotkeyId); // so pressing the current combo is captured, not triggered
                HotkeyDialog.Show(_s.Hotkey, result =>
                {
                    if (result != null && result != _s.Hotkey) { _s.Hotkey = result; _s.Save(); }
                    RegisterToggleHotkey();
                    Log.Write($"hotkey='{_s.Hotkey}' {_hotkeyError}");
                });
                break;
            case ID_CLEAR_HOTKEY:
                _s.Hotkey = "";
                _s.Save();
                RegisterToggleHotkey();
                break;
            case ID_SETTINGS:
                _s.Save();
                Process.Start("notepad.exe", $"\"{Settings.FilePath}\"");
                break;
            case ID_EXIT: DestroyWindow(_hwnd); break;
        }
    }

    static void Shutdown()
    {
        var nid = NewNid();
        Shell_NotifyIconW(NIM_DELETE, &nid);
        RemoveClipboardFormatListener(_hwnd);
        UnregisterHotKey(_hwnd, HotkeyId);
        foreach (var w in _watchers) w.Dispose();
        _settingsWatcher?.Dispose();
        Log.Write("exit");
    }
}
