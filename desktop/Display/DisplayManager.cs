using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace SecondScreen.Desktop.Display;

public sealed class DisplayInfo
{
    public string DeviceName { get; init; } = "";
    public string FriendlyName { get; init; } = "";
    public string AdapterName { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public int RefreshRate { get; init; }
    public int PositionX { get; init; }
    public int PositionY { get; init; }
    public bool IsPrimary { get; init; }
    public bool IsVirtual { get; init; }
    public bool IsAttached { get; init; } = true;

    public string DisplayLabel
    {
        get
        {
            if (!IsAttached)
                return $"{FriendlyName} [Standby]";
            var tag = IsVirtual ? "Virtual" : (IsPrimary ? "Primary" : "Monitor");
            return $"{FriendlyName} ({Width}×{Height} @ {RefreshRate}Hz) [{tag}]";
        }
    }

    public override string ToString() => DisplayLabel;
}

public static class DisplayManager
{
    private static readonly string[] VirtualKeywords =
    [
        "virtual", "idd", "indirect", "parsec", "mttvdd", "mikethetech",
        "sudovda", "spacedesk", "luminon", "amyuni", "usbmmidd", "dummy", "vdd"
    ];

    private static bool IsVirtualName(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var k in VirtualKeywords)
        {
            if (text.Contains(k, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static List<DisplayInfo> EnumerateDisplays(bool includeInactiveVirtual = false)
    {
        var results = new List<DisplayInfo>();
        var adapter = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };

        uint devNum = 0;
        while (EnumDisplayDevices(null, devNum, ref adapter, 0))
        {
            devNum++;
            bool attached = (adapter.StateFlags & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP) != 0;

            var monitor = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            string monitorName = adapter.DeviceString;
            string monitorId = "";
            if (EnumDisplayDevices(adapter.DeviceName, 0, ref monitor, 0))
            {
                if (!string.IsNullOrWhiteSpace(monitor.DeviceString))
                    monitorName = monitor.DeviceString;
                monitorId = monitor.DeviceID ?? "";
            }

            string combined = $"{adapter.DeviceString} {monitorName} {monitorId}";
            bool isVirtual = IsVirtualName(combined);

            if (!attached)
            {
                if (includeInactiveVirtual && isVirtual)
                {
                    string shortId = adapter.DeviceName.Replace(@"\\.\", "");
                    results.Add(new DisplayInfo
                    {
                        DeviceName = adapter.DeviceName,
                        FriendlyName = $"Virtual Display ({shortId})",
                        AdapterName = adapter.DeviceString,
                        IsVirtual = true,
                        IsAttached = false
                    });
                }
                continue;
            }

            var devMode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettingsEx(adapter.DeviceName, ENUM_CURRENT_SETTINGS, ref devMode, 0))
                continue;

            bool isPrimary = (adapter.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0;
            string shortDevId = adapter.DeviceName.Replace(@"\\.\", "");
            string friendly = isVirtual
                ? $"Virtual Display ({shortDevId})"
                : $"{shortDevId} — {TrimName(monitorName)}";

            results.Add(new DisplayInfo
            {
                DeviceName = adapter.DeviceName,
                FriendlyName = friendly,
                AdapterName = adapter.DeviceString,
                Width = devMode.dmPelsWidth,
                Height = devMode.dmPelsHeight,
                RefreshRate = devMode.dmDisplayFrequency > 0 ? devMode.dmDisplayFrequency : 60,
                PositionX = devMode.dmPositionX,
                PositionY = devMode.dmPositionY,
                IsPrimary = isPrimary,
                IsVirtual = isVirtual,
                IsAttached = true
            });
        }

        return results;
    }

    public static DisplayInfo? SelectDisplay(string targetDeviceName, out bool isFallbackMirror)
    {
        var displays = EnumerateDisplays(includeInactiveVirtual: false);
        isFallbackMirror = false;
        if (displays.Count == 0) return null;

        if (targetDeviceName == "AUTO_VIRTUAL")
        {
            var virt = displays.FirstOrDefault(d => d.IsVirtual);
            if (virt != null) return virt;

            var secondary = displays.FirstOrDefault(d => !d.IsPrimary);
            if (secondary != null) return secondary;

            isFallbackMirror = true;
            return displays.FirstOrDefault(d => d.IsPrimary) ?? displays[0];
        }

        var exact = displays.FirstOrDefault(d => d.DeviceName.Equals(targetDeviceName, StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            isFallbackMirror = exact.IsPrimary && !exact.IsVirtual;
            return exact;
        }

        isFallbackMirror = true;
        return displays.FirstOrDefault(d => d.IsPrimary) ?? displays[0];
    }

    /// <summary>
    /// True if a virtual monitor is currently active & attached to the Windows desktop.
    /// </summary>
    public static bool HasActiveVirtualDisplay()
    {
        return EnumerateDisplays(includeInactiveVirtual: false).Any(d => d.IsVirtual);
    }

    /// <summary>
    /// Returns the (PositionX, PositionY) desktop coordinates of the currently active virtual display,
    /// or null if no virtual display is active.
    /// </summary>
    public static (int X, int Y)? GetActiveVirtualDisplayPosition()
    {
        var virt = EnumerateDisplays(includeInactiveVirtual: false).FirstOrDefault(d => d.IsVirtual);
        return virt != null ? (virt.PositionX, virt.PositionY) : null;
    }

    /// <summary>
    /// True if a Virtual Display Driver is installed on the system (even if currently detached/standby).
    /// </summary>
    public static bool HasVirtualDisplayDriver()
    {
        if (EnumerateDisplays(includeInactiveVirtual: true).Any(d => d.IsVirtual))
            return true;

        // Also check Windows CCD inactive paths (handles drivers that hide from EnumDisplayDevices when detached)
        if (TryQueryPaths(QDC_ALL_PATHS, out var paths, out _))
        {
            foreach (var p in paths)
            {
                if (IsVirtualCcdPath(p))
                    return true;
            }
        }
        return false;
    }

    public static bool HasVirtualDisplay() => HasActiveVirtualDisplay();

    /// <summary>
    /// Re-attaches/extends the Virtual Display so Windows exposes it as an extended second monitor.
    /// Preserves existing physical monitor modes and optionally restores a preferred desktop position.
    /// </summary>
    public static bool TryEnableVirtualDisplay(int? preferredPosX = null, int? preferredPosY = null)
    {
        if (HasActiveVirtualDisplay())
            return true;

        if (!HasVirtualDisplayDriver())
            return false;

        try
        {
            // Method 1: Ask Windows CCD to switch to Extend topology (exact equivalent of Win+P -> Extend).
            // Only do this on single-monitor PCs; on 2+ physical monitor PCs SDC_TOPOLOGY_EXTEND succeeds
            // without activating the virtual display.
            int activePhysicalCount = EnumerateDisplays(includeInactiveVirtual: false).Count(d => !d.IsVirtual);
            if (activePhysicalCount <= 1)
            {
                int res = SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SDC_APPLY | SDC_TOPOLOGY_EXTEND);
                if (res == ERROR_SUCCESS && HasActiveVirtualDisplay())
                {
                    ApplyPreferredVirtualDisplayPosition(preferredPosX, preferredPosY);
                    return true;
                }
            }

            // Method 2: Explicitly activate a virtual display path from QDC_ALL_PATHS
            if (TryQueryPaths(QDC_ALL_PATHS, out var allPaths, out var allModes))
            {
                // Keep all currently active paths + activate the first available virtual display path
                var activePaths = allPaths.Where(p => (p.flags & DISPLAYCONFIG_PATH_ACTIVE) != 0).ToList();
                var usedSources = new HashSet<(uint Low, int High, uint SourceId)>(
                    activePaths.Select(p => (p.sourceInfo.adapterId.LowPart, p.sourceInfo.adapterId.HighPart, p.sourceInfo.id)));

                var candidate = allPaths.FirstOrDefault(p =>
                    (p.flags & DISPLAYCONFIG_PATH_ACTIVE) == 0 &&
                    p.targetInfo.targetAvailable != 0 &&
                    IsVirtualCcdPath(p) &&
                    !usedSources.Contains((p.sourceInfo.adapterId.LowPart, p.sourceInfo.adapterId.HighPart, p.sourceInfo.id)));

                // Fallback: allow any virtual path even if targetAvailable wasn't set
                if (candidate.targetInfo.id == 0 && candidate.sourceInfo.adapterId.LowPart == 0 && candidate.sourceInfo.adapterId.HighPart == 0)
                {
                    candidate = allPaths.FirstOrDefault(p =>
                        (p.flags & DISPLAYCONFIG_PATH_ACTIVE) == 0 &&
                        IsVirtualCcdPath(p) &&
                        !usedSources.Contains((p.sourceInfo.adapterId.LowPart, p.sourceInfo.adapterId.HighPart, p.sourceInfo.id)));
                }

                if (candidate.sourceInfo.adapterId.LowPart != 0 || candidate.sourceInfo.adapterId.HighPart != 0)
                {
                    candidate.flags |= DISPLAYCONFIG_PATH_ACTIVE;
                    candidate.sourceInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                    candidate.targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;

                    activePaths.Add(candidate);
                    var pathArray = activePaths.ToArray();

                    // First attempt: preserve existing DISPLAYCONFIG_MODE_INFO entries and modeInfoIdx
                    // for all currently active physical paths so multi-monitor layout/modes stay intact.
                    int setRes = SetDisplayConfig(
                        (uint)pathArray.Length, pathArray,
                        (uint)allModes.Length, allModes,
                        SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);

                    if (setRes != ERROR_SUCCESS || !HasActiveVirtualDisplay())
                    {
                        // Fallback: clear all mode indices and let Windows re-resolve modes.
                        for (int i = 0; i < pathArray.Length; i++)
                        {
                            pathArray[i].sourceInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                            pathArray[i].targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                        }

                        setRes = SetDisplayConfig(
                            (uint)pathArray.Length, pathArray,
                            0, null,
                            SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);
                    }

                    if (setRes == ERROR_SUCCESS && HasActiveVirtualDisplay())
                    {
                        ApplyPreferredVirtualDisplayPosition(preferredPosX, preferredPosY);
                        return true;
                    }
                }
            }
        }
        catch { }

        bool active = HasActiveVirtualDisplay();
        if (active)
            ApplyPreferredVirtualDisplayPosition(preferredPosX, preferredPosY);
        return active;
    }

    private static void ApplyPreferredVirtualDisplayPosition(int? preferredPosX, int? preferredPosY)
    {
        if (!preferredPosX.HasValue || !preferredPosY.HasValue)
            return;

        var virt = EnumerateDisplays(includeInactiveVirtual: false).FirstOrDefault(d => d.IsVirtual);
        if (virt != null && (virt.PositionX != preferredPosX.Value || virt.PositionY != preferredPosY.Value))
        {
            TrySetDisplayPosition(virt.DeviceName, preferredPosX.Value, preferredPosY.Value);
        }
    }

    /// <summary>
    /// Cleanly detaches all Virtual Display(s) from the Windows desktop, reverting back to physical monitor(s) only.
    /// Open windows on the virtual display are automatically moved back onto the primary monitor by Windows.
    /// </summary>
    public static bool TryDisableVirtualDisplay()
    {
        if (!HasActiveVirtualDisplay())
            return true;

        try
        {
            // Method 1 (Primary): Windows CCD API — remove virtual paths from active display configuration
            if (TryQueryPaths(QDC_ONLY_ACTIVE_PATHS, out var activePaths, out var activeModes))
            {
                var virtualDeviceNames = new HashSet<string>(
                    EnumerateDisplays(includeInactiveVirtual: false)
                        .Where(d => d.IsVirtual)
                        .Select(d => d.DeviceName),
                    StringComparer.OrdinalIgnoreCase);

                var keepPaths = new List<DISPLAYCONFIG_PATH_INFO>();
                bool removedAny = false;

                foreach (var path in activePaths)
                {
                    string gdiName = GetSourceGdiDeviceName(path.sourceInfo.adapterId, path.sourceInfo.id);
                    bool isVirt = (!string.IsNullOrEmpty(gdiName) && virtualDeviceNames.Contains(gdiName)) ||
                                  IsVirtualCcdPath(path);

                    if (isVirt)
                    {
                        removedAny = true;
                    }
                    else
                    {
                        keepPaths.Add(path);
                    }
                }

                // Safety guard: never detach if zero physical displays would remain!
                if (removedAny && keepPaths.Count > 0)
                {
                    var keepArr = keepPaths.ToArray();

                    // First attempt preserving exact existing modes of the remaining physical display(s)
                    int res = SetDisplayConfig(
                        (uint)keepArr.Length, keepArr,
                        (uint)activeModes.Length, activeModes,
                        SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);

                    if (res == ERROR_SUCCESS && !HasActiveVirtualDisplay())
                        return true;

                    // Second attempt letting Windows re-resolve modes for remaining physical display(s)
                    for (int i = 0; i < keepArr.Length; i++)
                    {
                        keepArr[i].sourceInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                        keepArr[i].targetInfo.modeInfoIdx = DISPLAYCONFIG_PATH_MODE_IDX_INVALID;
                    }
                    res = SetDisplayConfig(
                        (uint)keepArr.Length, keepArr,
                        0, null,
                        SDC_APPLY | SDC_USE_SUPPLIED_DISPLAY_CONFIG | SDC_ALLOW_CHANGES | SDC_SAVE_TO_DATABASE);

                    if (res == ERROR_SUCCESS && !HasActiveVirtualDisplay())
                        return true;
                }
            }

            // Method 2 (Fallback): Classic GDI ChangeDisplaySettingsEx detach (dmPelsWidth=0, dmPelsHeight=0)
            var activeDisplays = EnumerateDisplays(includeInactiveVirtual: false);
            var physicalCount = activeDisplays.Count(d => !d.IsVirtual);
            if (physicalCount > 0)
            {
                bool stagedAny = false;
                foreach (var virt in activeDisplays.Where(d => d.IsVirtual))
                {
                    var detachMode = new DEVMODE
                    {
                        dmSize = (ushort)Marshal.SizeOf<DEVMODE>(),
                        dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT,
                        dmPelsWidth = 0,
                        dmPelsHeight = 0
                    };
                    if (ChangeDisplaySettingsEx(virt.DeviceName, ref detachMode, IntPtr.Zero, CDS_UPDATEREGISTRY | CDS_NORESET, IntPtr.Zero) == DISP_CHANGE_SUCCESSFUL)
                        stagedAny = true;
                }

                if (stagedAny)
                {
                    ChangeDisplaySettingsEx(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
                }
            }
        }
        catch { }

        return !HasActiveVirtualDisplay();
    }

    /// <summary>
    /// Diagnostic check used by --self-test to verify Win32 CCD struct sizes and QueryDisplayConfig behavior.
    /// </summary>
    public static (bool Ok, string Summary) RunCcdSelfTest()
    {
        int pathSize = Marshal.SizeOf<DISPLAYCONFIG_PATH_INFO>();
        int modeSize = Marshal.SizeOf<DISPLAYCONFIG_MODE_INFO>();
        bool ok = TryQueryPaths(QDC_ALL_PATHS, out var allPaths, out var allModes);
        int activeCount = allPaths.Count(p => (p.flags & DISPLAYCONFIG_PATH_ACTIVE) != 0);
        int virtualCount = allPaths.Count(IsVirtualCcdPath);
        return (ok && pathSize == 72 && modeSize == 64,
            $"CCD ok={ok}, PathSize={pathSize}B (expect 72), ModeSize={modeSize}B (expect 64), TotalPaths={allPaths.Length}, Active={activeCount}, VirtualPaths={virtualCount}, Modes={allModes.Length}");
    }

    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    private static bool TryQueryPaths(uint flags, out DISPLAYCONFIG_PATH_INFO[] paths, out DISPLAYCONFIG_MODE_INFO[] modes)
    {
        paths = Array.Empty<DISPLAYCONFIG_PATH_INFO>();
        modes = Array.Empty<DISPLAYCONFIG_MODE_INFO>();

        for (int attempt = 0; attempt < 3; attempt++)
        {
            int err = GetDisplayConfigBufferSizes(flags, out uint pathCount, out uint modeCount);
            if (err != ERROR_SUCCESS || pathCount == 0)
                return false;

            paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            modes = new DISPLAYCONFIG_MODE_INFO[modeCount];

            err = QueryDisplayConfig(flags, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero);
            if (err == ERROR_INSUFFICIENT_BUFFER)
                continue;

            if (err != ERROR_SUCCESS)
            {
                paths = Array.Empty<DISPLAYCONFIG_PATH_INFO>();
                modes = Array.Empty<DISPLAYCONFIG_MODE_INFO>();
                return false;
            }

            if (paths.Length != pathCount) Array.Resize(ref paths, (int)pathCount);
            if (modes.Length != modeCount) Array.Resize(ref modes, (int)modeCount);
            return true;
        }

        paths = Array.Empty<DISPLAYCONFIG_PATH_INFO>();
        modes = Array.Empty<DISPLAYCONFIG_MODE_INFO>();
        return false;
    }

    private static bool IsVirtualCcdPath(DISPLAYCONFIG_PATH_INFO path)
    {
        string targetName = GetTargetFriendlyName(path.targetInfo.adapterId, path.targetInfo.id);
        string adapterPath = GetAdapterDevicePath(path.sourceInfo.adapterId);
        return IsVirtualName($"{targetName} {adapterPath}");
    }

    private static string GetSourceGdiDeviceName(LUID adapterId, uint sourceId)
    {
        var info = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                adapterId = adapterId,
                id = sourceId
            }
        };
        return DisplayConfigGetDeviceInfo(ref info) == ERROR_SUCCESS ? (info.viewGdiDeviceName ?? "") : "";
    }

    private static string GetTargetFriendlyName(LUID adapterId, uint targetId)
    {
        var info = new DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                adapterId = adapterId,
                id = targetId
            }
        };
        if (DisplayConfigGetDeviceInfo(ref info) != ERROR_SUCCESS)
            return "";
        return $"{info.monitorFriendlyDeviceName} {info.monitorDevicePath}".Trim();
    }

    private static string GetAdapterDevicePath(LUID adapterId)
    {
        var info = new DISPLAYCONFIG_ADAPTER_NAME
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_ADAPTER_NAME>(),
                adapterId = adapterId,
                id = 0
            }
        };
        return DisplayConfigGetDeviceInfo(ref info) == ERROR_SUCCESS ? (info.adapterDevicePath ?? "") : "";
    }

    /// <summary>
    /// Attempts to change the desktop position (coordinates) of the specified display.
    /// Returns true if applied cleanly.
    /// </summary>
    public static bool TrySetDisplayPosition(string deviceName, int posX, int posY)
    {
        try
        {
            var mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettingsEx(deviceName, ENUM_CURRENT_SETTINGS, ref mode, 0))
                return false;

            mode.dmFields = DM_POSITION;
            mode.dmPositionX = posX;
            mode.dmPositionY = posY;

            int result = ChangeDisplaySettingsEx(deviceName, ref mode, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            return result == DISP_CHANGE_SUCCESSFUL;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Attempts to change resolution and refresh rate of the specified display (intended for Virtual Displays).
    /// Returns true if applied cleanly.
    /// </summary>
    public static bool TrySetDisplayMode(string deviceName, int width, int height, int refreshRate)
    {
        try
        {
            DEVMODE? bestMode = null;
            int bestDiff = int.MaxValue;
            int modeIndex = 0;

            while (true)
            {
                var mode = new DEVMODE { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
                if (!EnumDisplaySettingsEx(deviceName, modeIndex, ref mode, 0))
                    break;
                modeIndex++;

                if (mode.dmPelsWidth == width && mode.dmPelsHeight == height)
                {
                    int diff = Math.Abs(mode.dmDisplayFrequency - refreshRate);
                    if (diff < bestDiff)
                    {
                        bestDiff = diff;
                        bestMode = mode;
                    }
                }
            }

            if (bestMode == null)
                return false;

            var target = bestMode.Value;
            target.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;

            int result = ChangeDisplaySettingsEx(deviceName, ref target, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
            return result == DISP_CHANGE_SUCCESSFUL;
        }
        catch
        {
            return false;
        }
    }

    public static void OpenWindowsDisplaySettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:display") { UseShellExecute = true });
        }
        catch { }
    }

    public static void OpenVirtualDisplayDriverDownload()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://github.com/VirtualDrivers/Virtual-Display-Driver/releases/latest")
            {
                UseShellExecute = true
            });
        }
        catch { }
    }

    private static string TrimName(string s)
    {
        s = (s ?? "Display").Trim();
        return s.Length > 28 ? s[..25] + "..." : s;
    }

    // ---- Classic GDI Display Constants & P/Invoke ----
    private const int ERROR_SUCCESS = 0;
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint DISPLAY_DEVICE_ATTACHED_TO_DESKTOP = 0x1;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x4;
    private const int DM_POSITION = 0x20;
    private const int DM_PELSWIDTH = 0x80000;
    private const int DM_PELSHEIGHT = 0x100000;
    private const int DM_DISPLAYFREQUENCY = 0x400000;
    private const uint CDS_UPDATEREGISTRY = 0x00000001;
    private const uint CDS_NORESET = 0x10000000;
    private const int DISP_CHANGE_SUCCESSFUL = 0;

    // ---- Windows CCD (Connecting & Configuring Displays) Constants ----
    private const uint QDC_ALL_PATHS = 0x00000001;
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint DISPLAYCONFIG_PATH_ACTIVE = 0x00000001;
    private const uint DISPLAYCONFIG_PATH_MODE_IDX_INVALID = 0xFFFFFFFF;
    private const uint SDC_TOPOLOGY_EXTEND = 0x00000004;
    private const uint SDC_USE_SUPPLIED_DISPLAY_CONFIG = 0x00000020;
    private const uint SDC_APPLY = 0x00000080;
    private const uint SDC_SAVE_TO_DATABASE = 0x00000200;
    private const uint SDC_ALLOW_CHANGES = 0x00000400;
    private const int DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
    private const int DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;
    private const int DISPLAYCONFIG_DEVICE_INFO_GET_ADAPTER_NAME = 4;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsEx(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsEx(string? lpszDeviceName, IntPtr lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(
        uint numPathArrayElements,
        [In] DISPLAYCONFIG_PATH_INFO[]? pathArray,
        uint numModeInfoArrayElements,
        [In] DISPLAYCONFIG_MODE_INFO[]? modeInfoArray,
        uint flags);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(
        uint numPathArrayElements,
        IntPtr pathArray,
        uint numModeInfoArrayElements,
        IntPtr modeInfoArray,
        uint flags);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_ADAPTER_NAME requestPacket);

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO // 20 bytes
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO // 48 bytes
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO // 72 bytes
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO // 64 bytes
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        // 48-byte union payload (sourceMode / targetMode / desktopImageInfo)
        public ulong Data0;
        public ulong Data1;
        public ulong Data2;
        public ulong Data3;
        public ulong Data4;
        public ulong Data5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER // 20 bytes
    {
        public int type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_TARGET_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint flags;
        public uint outputTechnology;
        public ushort edidManufactureId;
        public ushort edidProductCodeId;
        public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string monitorDevicePath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_ADAPTER_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string adapterDevicePath;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;
        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;
        public ushort dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }
}
