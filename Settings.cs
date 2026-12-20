using Microsoft.Win32;

namespace ScreenPath;

internal enum ClipMode { PathOnly, PathAndImage }

/// <summary>What on/off state to begin in when launched by Windows at sign-in.</summary>
internal enum StartupState { Remember, On, Off }

/// <summary>How the path is written: C:\..., C:/..., or as WSL sees it (/mnt/c/...).</summary>
internal enum PathStyle { Windows, ForwardSlashes, Wsl }

/// <summary>Plain key=value settings in %APPDATA%\ScreenPath\settings.ini.</summary>
internal sealed class Settings
{
    public bool Enabled = true;
    public ClipMode Mode = ClipMode.PathOnly;
    public bool Quote = false;
    public PathStyle Style = PathStyle.Windows;
    /// <summary>Where WSL mounts Windows drives (the automount root in /etc/wsl.conf). Default /mnt.</summary>
    public string WslMountRoot = "/mnt";
    /// <summary>Global on/off hotkey. Empty (the default) = none, so we never grab anyone's existing shortcut.</summary>
    public string Hotkey = "";
    public bool NotifyOnHotkey = true;
    public StartupState OnWindowsStartup = StartupState.Remember;
    /// <summary>Extra folders to watch, separated by ';'. The Windows Screenshots folder is always watched.</summary>
    public string ExtraFolders = "";

    public static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenPath");
    public static readonly string FilePath = Path.Combine(Dir, "settings.ini");

    /// <summary>True when no settings file existed at startup (first launch).</summary>
    public static bool FirstRun;

    /// <summary>Settings folder used before the app was renamed to ScreenPath (v1.0.0).</summary>
    static readonly string LegacyFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ScreenshotPathClip", "settings.ini");

    public static Settings Load()
    {
        if (!File.Exists(FilePath) && File.Exists(LegacyFilePath))
        {
            try
            {
                Directory.CreateDirectory(Dir);
                File.Copy(LegacyFilePath, FilePath);
                var migrated = TryLoad() ?? new Settings();
                migrated.Save(); // rewrite with the new header/comments
                Log.Write("migrated settings from " + LegacyFilePath);
                return migrated;
            }
            catch (Exception e) { Log.Write("settings migration failed: " + e.Message); }
        }
        if (!File.Exists(FilePath))
        {
            FirstRun = true;
            var fresh = new Settings();
            fresh.Save();
            return fresh;
        }
        return TryLoad() ?? new Settings();
    }

    /// <summary>Reads the file; returns null if it can't be read right now (e.g. mid-save).</summary>
    public static Settings? TryLoad()
    {
        var s = new Settings();
        bool sawStyle = false, legacySlashes = false;
        try
        {
            foreach (var raw in File.ReadAllLines(FilePath))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';') continue;
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                var key = line[..eq].Trim().ToLowerInvariant();
                var val = line[(eq + 1)..].Trim();
                switch (key)
                {
                    case "enabled": s.Enabled = ParseBool(val, s.Enabled); break;
                    case "mode": s.Mode = val.Equals("path+image", StringComparison.OrdinalIgnoreCase) ? ClipMode.PathAndImage : ClipMode.PathOnly; break;
                    case "quote": s.Quote = ParseBool(val, s.Quote); break;
                    case "path_style":
                        sawStyle = true;
                        s.Style = val.ToLowerInvariant() switch
                        {
                            "forward" or "forward_slashes" => PathStyle.ForwardSlashes,
                            "wsl" => PathStyle.Wsl,
                            _ => PathStyle.Windows,
                        };
                        break;
                    case "forward_slashes": legacySlashes = ParseBool(val, false); break; // before 1.2.0
                    case "wsl_mount_root": s.WslMountRoot = val.Length == 0 ? "/mnt" : val; break;
                    case "hotkey": s.Hotkey = val; break;
                    case "notify_on_hotkey": s.NotifyOnHotkey = ParseBool(val, s.NotifyOnHotkey); break;
                    case "on_windows_startup":
                        s.OnWindowsStartup = val.ToLowerInvariant() switch
                        {
                            "on" => StartupState.On,
                            "off" => StartupState.Off,
                            _ => StartupState.Remember,
                        };
                        break;
                    case "extra_folders": s.ExtraFolders = val; break;
                }
            }
        }
        catch (Exception e) { Log.Write("settings load failed: " + e.Message); return null; }
        if (!sawStyle && legacySlashes) s.Style = PathStyle.ForwardSlashes;
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath,
$"""
# ScreenPath settings. Changes here are picked up automatically.
enabled={(Enabled ? "true" : "false")}
# path      = clipboard gets only the file path (text)
# path+image = clipboard gets the path as text AND keeps the image
mode={(Mode == ClipMode.PathAndImage ? "path+image" : "path")}
# Wrap the path in quotes. In wsl style paths use single quotes, and are quoted anyway if they contain spaces.
quote={(Quote ? "true" : "false")}
# windows = C:\Users\...   forward = C:/Users/...   wsl = /mnt/c/Users/... (for WSL terminals)
path_style={Style switch { PathStyle.ForwardSlashes => "forward", PathStyle.Wsl => "wsl", _ => "windows" }}
# Where WSL mounts Windows drives (only used by the wsl style). Change it if you set root= in /etc/wsl.conf.
wsl_mount_root={WslMountRoot}
# Global on/off hotkey, e.g. Ctrl+Alt+P, Win+Shift+P, Ctrl+Alt+F9. Empty = no hotkey (default).
# Easiest to set from the tray menu: "Set toggle hotkey...".
hotkey={Hotkey}
# Show a notification when toggled with the hotkey
notify_on_hotkey={(NotifyOnHotkey ? "true" : "false")}
# State to begin in when Windows starts the app at sign-in: on, off, or remember (= as you left it)
on_windows_startup={OnWindowsStartup switch { StartupState.On => "on", StartupState.Off => "off", _ => "remember" }}
# Extra folders to watch for new screenshots, separated by ';'
extra_folders={ExtraFolders}
""");
        }
        catch (Exception e) { Log.Write("settings save failed: " + e.Message); }
    }

    static bool ParseBool(string v, bool fallback) =>
        v.ToLowerInvariant() switch
        {
            "true" or "1" or "yes" or "on" => true,
            "false" or "0" or "no" or "off" => false,
            _ => fallback,
        };

    // ---- Start with Windows (HKCU Run key) ----
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunValue = "ScreenPath";
    public const string AutostartArg = "--autostart";
    static string RunCommand => $"\"{Environment.ProcessPath}\" {AutostartArg}";

    /// <summary>If start-with-Windows is on, make sure the entry points at this exe with the current arguments
    /// (fixes it up if the exe was moved or the entry predates --autostart).</summary>
    public static void RefreshStartupEntry()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            if (k == null) return;
            // Before the rename the entry was called "ScreenshotPathClip": carry it over to the new name.
            const string LegacyRunValue = "ScreenshotPathClip";
            if (k.GetValue(LegacyRunValue) is string)
            {
                k.DeleteValue(LegacyRunValue, false);
                k.SetValue(RunValue, RunCommand);
                Log.Write("migrated start-with-Windows entry");
            }
            if (k.GetValue(RunValue) is string current && current != RunCommand) k.SetValue(RunValue, RunCommand);
        }
        catch (Exception e) { Log.Write("startup entry refresh failed: " + e.Message); }
    }

    public static bool StartupEnabled
    {
        get
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(RunValue) is string;
        }
        set
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(RunValue, RunCommand);
            else k.DeleteValue(RunValue, false);
        }
    }

    /// <summary>Parses "Ctrl+Alt+S" into RegisterHotKey modifiers + virtual key.</summary>
    public static bool TryParseHotkey(string text, out uint mods, out uint vk)
    {
        mods = 0; vk = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var p = part.ToUpperInvariant();
            switch (p)
            {
                case "CTRL" or "CONTROL": mods |= Native.MOD_CONTROL; break;
                case "ALT": mods |= Native.MOD_ALT; break;
                case "SHIFT": mods |= Native.MOD_SHIFT; break;
                case "WIN" or "WINDOWS": mods |= Native.MOD_WIN; break;
                default:
                    if (vk != 0) return false;
                    if (p.Length == 1 && (char.IsAsciiLetterUpper(p[0]) || char.IsAsciiDigit(p[0]))) vk = p[0];
                    else if (p.Length >= 2 && p[0] == 'F' && int.TryParse(p[1..], out int f) && f is >= 1 and <= 24) vk = (uint)(0x70 + f - 1);
                    else return false;
                    break;
            }
        }
        return vk != 0 && mods != 0;
    }
}
