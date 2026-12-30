using System;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace SecondScreen.Desktop.Settings;

public sealed class AppSettings
{
    public string TargetDisplayDeviceName { get; set; } = "AUTO_VIRTUAL"; // "AUTO_VIRTUAL" or e.g. "\\.\DISPLAY2"
    public string ResolutionPreset { get; set; } = "Match Tablet"; // "Match Tablet", "1920x1200", "1920x1080", "2560x1600", "2560x1440", "1600x1000", "1280x800", "1280x720", "Custom"
    public int CustomWidth { get; set; } = 1920;
    public int CustomHeight { get; set; } = 1200;
    public int TargetFps { get; set; } = 60; // 30, 60, 90, 120
    public int BitrateMbps { get; set; } = 18; // 4..50
    public string Codec { get; set; } = "h264"; // "h264" or "hevc"
    public string ScaleMode { get; set; } = "fit"; // "fit", "fill", "stretch"
    public bool ApplyResolutionToVirtualDisplay { get; set; } = true;
    public bool AutoManageVirtualDisplay { get; set; } = true;
    public int? VirtualDisplayPosX { get; set; }
    public int? VirtualDisplayPosY { get; set; }
    public bool ShowCursor { get; set; } = true;
    public bool AutoConnectAndLaunch { get; set; } = true;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartMinimized { get; set; } = false;
    public bool StartWithWindows { get; set; } = false;
    public bool CompletedSetupWizard { get; set; } = false;
    public int Port { get; set; } = 27183;

    private static string SettingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SecondScreen");

    private static string SettingsFilePath => Path.Combine(SettingsDir, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsFilePath))
            {
                var json = File.ReadAllText(SettingsFilePath);
                var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                if (loaded != null)
                {
                    loaded.Sanitize();
                    return loaded;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted settings
        }

        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Sanitize();
            Directory.CreateDirectory(SettingsDir);
            string tempPath = SettingsFilePath + ".tmp";
            File.WriteAllText(tempPath, JsonSerializer.Serialize(this, JsonOptions));
            File.Move(tempPath, SettingsFilePath, overwrite: true);
            SyncWindowsStartup();
        }
        catch
        {
            // Ignore IO errors on save
        }
    }

    public void Sanitize()
    {
        TargetDisplayDeviceName = string.IsNullOrWhiteSpace(TargetDisplayDeviceName)
            ? "AUTO_VIRTUAL"
            : TargetDisplayDeviceName.Trim()[..Math.Min(TargetDisplayDeviceName.Trim().Length, 128)];
        ResolutionPreset = ResolutionPreset is
            "Match Tablet" or "Match Display" or "2560x1600" or "2560x1440" or
            "1920x1200" or "1920x1080" or "1600x1000" or "1280x800" or "1280x720" or "Custom"
            ? ResolutionPreset
            : "Match Tablet";
        CustomWidth = Math.Clamp(CustomWidth, 640, 3840) & ~1;
        CustomHeight = Math.Clamp(CustomHeight, 480, 2400) & ~1;
        TargetFps = TargetFps is 30 or 60 or 90 or 120 ? TargetFps : 60;
        BitrateMbps = Math.Clamp(BitrateMbps, 4, 50);
        Port = Math.Clamp(Port, 1024, 65535);
        Codec = Codec.Equals("hevc", StringComparison.OrdinalIgnoreCase) ? "hevc" : "h264";
        ScaleMode = ScaleMode is "fit" or "fill" or "stretch" ? ScaleMode : "fit";
    }

    public (int Width, int Height) ResolveTargetResolution(int? tabletWidth, int? tabletHeight, int sourceWidth, int sourceHeight)
    {
        int w, h;
        switch (ResolutionPreset)
        {
            case "Match Tablet" when tabletWidth is > 0 && tabletHeight is > 0:
                // Prefer landscape matching tablet aspect ratio, capped reasonably to 2560px long edge for crisp low-latency encoding
                w = Math.Max(tabletWidth.Value, tabletHeight.Value);
                h = Math.Min(tabletWidth.Value, tabletHeight.Value);
                if (w > 2560)
                {
                    double scale = 2560.0 / w;
                    w = 2560;
                    h = (int)Math.Round(h * scale);
                }
                break;
            case "Match Display":
                w = sourceWidth;
                h = sourceHeight;
                break;
            case "2560x1600": w = 2560; h = 1600; break;
            case "2560x1440": w = 2560; h = 1440; break;
            case "1920x1200": w = 1920; h = 1200; break;
            case "1920x1080": w = 1920; h = 1080; break;
            case "1600x1000": w = 1600; h = 1000; break;
            case "1280x800": w = 1280; h = 800; break;
            case "1280x720": w = 1280; h = 720; break;
            case "Custom":
                w = CustomWidth;
                h = CustomHeight;
                break;
            default:
                w = sourceWidth > 0 ? sourceWidth : 1920;
                h = sourceHeight > 0 ? sourceHeight : 1080;
                break;
        }

        // H.264/NV12 requires even dimensions
        w = Math.Max(640, w & ~1);
        h = Math.Max(480, h & ~1);
        return (w, h);
    }

    private void SyncWindowsStartup()
    {
        try
        {
            const string runKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
            using var key = Registry.CurrentUser.OpenSubKey(runKeyPath, writable: true);
            if (key == null) return;

            if (StartWithWindows)
            {
                var exePath = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exePath))
                {
                    key.SetValue("SecondScreen", $"\"{exePath}\" --minimized");
                }
            }
            else
            {
                key.DeleteValue("SecondScreen", throwOnMissingValue: false);
            }
        }
        catch
        {
            // Non-critical if registry unavailable
        }
    }
}
