using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SecondScreen.Desktop.Transport;

public sealed class AdbDeviceInfo
{
    public string Serial { get; init; } = "";
    public string State { get; init; } = ""; // "device", "unauthorized", "offline"
    public string Model { get; init; } = "";

    public bool IsReady => State.Equals("device", StringComparison.OrdinalIgnoreCase);
    public bool IsUnauthorized => State.Equals("unauthorized", StringComparison.OrdinalIgnoreCase);
    public string DisplayName => string.IsNullOrWhiteSpace(Model) ? Serial : Model.Replace('_', ' ');
}

public sealed partial class UsbBridgeService : IDisposable
{
    public const string AndroidPackageName = "com.secondscreen.app";
    public const string AndroidActivityName = "com.secondscreen.app/.MainActivity";

    [GeneratedRegex(@"^[A-Za-z0-9._:\-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeSerialRegex();

    [GeneratedRegex(@"model:([^\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex ModelRegex();

    private readonly HashSet<string> _autoLaunchedSerials = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _reversedSerials = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _cts;
    private Task? _pollTask;
    private int _activePort = 27183;
    private string _sessionToken = "";
    private bool _autoLaunchEnabled = true;
    private bool _serviceEnabled = true;

    public string? AdbPath { get; private set; }
    public List<AdbDeviceInfo> ConnectedDevices { get; private set; } = new();
    public string LastStatusMessage { get; private set; } = "Searching for USB devices...";

    public event Action<List<AdbDeviceInfo>>? DevicesChanged;
    public event Action<string>? LogMessage;

    public UsbBridgeService()
    {
        AdbPath = LocateAdb();
    }

    public void UpdateConfig(int port, string sessionToken, bool autoLaunch, bool enabled)
    {
        int clampedPort = Math.Clamp(port, 1024, 65535);
        if (_activePort != clampedPort || !string.Equals(_sessionToken, sessionToken, StringComparison.Ordinal))
        {
            _activePort = clampedPort;
            _sessionToken = sessionToken ?? "";
            _reversedSerials.Clear();
            _autoLaunchedSerials.Clear();
        }
        _autoLaunchEnabled = autoLaunch;
        _serviceEnabled = enabled;
    }

    public void Start()
    {
        Stop();
        AdbPath = LocateAdb();
        _cts = new CancellationTokenSource();
        _pollTask = Task.Run(() => PollLoopAsync(_cts.Token));
    }

    public void Stop()
    {
        try { _cts?.Cancel(); } catch { }
        try { _pollTask?.Wait(1500); } catch { }
        _cts?.Dispose();
        _cts = null;
        _pollTask = null;
    }

    private async Task PollLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (string.IsNullOrEmpty(AdbPath) || !File.Exists(AdbPath))
                {
                    AdbPath = LocateAdb();
                    if (string.IsNullOrEmpty(AdbPath))
                    {
                        LastStatusMessage = "ADB not found — place platform-tools/adb.exe in tools folder.";
                        await Task.Delay(3000, ct).ConfigureAwait(false);
                        continue;
                    }
                }

                var devices = await ListDevicesAsync(ct).ConfigureAwait(false);
                var currentSerials = new HashSet<string>(devices.Select(d => d.Serial), StringComparer.OrdinalIgnoreCase);

                // Clean up unplugged devices so replugging triggers auto-launch again
                _autoLaunchedSerials.RemoveWhere(s => !currentSerials.Contains(s));
                _reversedSerials.RemoveWhere(s => !currentSerials.Contains(s));

                ConnectedDevices = devices;
                DevicesChanged?.Invoke(devices);

                if (devices.Count == 0)
                {
                    LastStatusMessage = "Plug in your Android tablet via USB";
                }
                else
                {
                    var ready = devices.FirstOrDefault(d => d.IsReady);
                    var unauth = devices.FirstOrDefault(d => d.IsUnauthorized);

                    if (ready != null)
                    {
                        if (_serviceEnabled)
                        {
                            // Ensure adb reverse tunnel is active
                            if (!_reversedSerials.Contains(ready.Serial))
                            {
                                bool revOk = await SetupReverseTunnelAsync(ready.Serial, _activePort, ct).ConfigureAwait(false);
                                if (revOk)
                                {
                                    _reversedSerials.Add(ready.Serial);
                                    LogMessage?.Invoke($"USB tunnel ready for {ready.DisplayName} (port {_activePort})");
                                }
                            }

                            // Auto-open Android app on fresh USB plug-in
                            if (_autoLaunchEnabled && !_autoLaunchedSerials.Contains(ready.Serial))
                            {
                                _autoLaunchedSerials.Add(ready.Serial);
                                bool launched = await LaunchAppAsync(ready.Serial, _activePort, _sessionToken, ct).ConfigureAwait(false);
                                LastStatusMessage = launched
                                    ? $"Launched SecondScreen on {ready.DisplayName}"
                                    : $"Connected to {ready.DisplayName} — install the Android app to auto-open";
                            }
                            else
                            {
                                LastStatusMessage = $"USB ready: {ready.DisplayName}";
                            }
                        }
                        else
                        {
                            LastStatusMessage = $"Paused — {ready.DisplayName} detected over USB";
                        }
                    }
                    else if (unauth != null)
                    {
                        LastStatusMessage = "Tap 'Allow USB debugging' on your Android tablet";
                    }
                    else
                    {
                        LastStatusMessage = "Android device offline — reconnect USB cable";
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Ignore transient ADB poll failures
            }

            try
            {
                await Task.Delay(1200, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static bool IsValidSerial(string serial) =>
        !string.IsNullOrWhiteSpace(serial) && SafeSerialRegex().IsMatch(serial);

    public async Task<bool> SetupReverseTunnelAsync(string serial, int port, CancellationToken ct = default)
    {
        if (!IsValidSerial(serial)) return false;
        int clampedPort = Math.Clamp(port, 1024, 65535);
        string tcpSpec = $"tcp:{clampedPort}";
        var (code, _, _) = await RunAdbAsync(["-s", serial, "reverse", tcpSpec, tcpSpec], 5000, ct).ConfigureAwait(false);
        return code == 0;
    }

    public async Task<bool> LaunchAppAsync(string serial, int port, string? sessionToken = null, CancellationToken ct = default)
    {
        if (!IsValidSerial(serial)) return false;
        int clampedPort = Math.Clamp(port, 1024, 65535);
        string token = string.IsNullOrEmpty(sessionToken) ? _sessionToken : sessionToken;

        await SetupReverseTunnelAsync(serial, clampedPort, ct).ConfigureAwait(false);

        var args = new List<string>
        {
            "-s", serial,
            "shell", "am", "start",
            "-n", AndroidActivityName,
            "--ez", "auto_connect", "true",
            "--ei", "port", clampedPort.ToString()
        };
        if (!string.IsNullOrEmpty(token))
        {
            args.Add("--es");
            args.Add("token");
            args.Add(token);
        }

        var (code, stdout, stderr) = await RunAdbAsync(args, 6000, ct).ConfigureAwait(false);
        bool ok = code == 0 && !stderr.Contains("Error", StringComparison.OrdinalIgnoreCase) && !stdout.Contains("Error:", StringComparison.OrdinalIgnoreCase);
        if (ok) LogMessage?.Invoke($"Opened SecondScreen app on {serial}");
        return ok;
    }

    public async Task<bool> IsAppInstalledAsync(string serial, CancellationToken ct = default)
    {
        if (!IsValidSerial(serial)) return false;
        var (code, stdout, _) = await RunAdbAsync(["-s", serial, "shell", "pm", "path", AndroidPackageName], 4000, ct).ConfigureAwait(false);
        return code == 0 && stdout.Contains("package:", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<(bool Success, string Message)> InstallApkAsync(string apkPath, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apkPath) || !File.Exists(apkPath) ||
            !apkPath.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"APK not found at:\n{apkPath}");
        }

        var ready = ConnectedDevices.FirstOrDefault(d => d.IsReady);
        if (ready == null)
        {
            var unauth = ConnectedDevices.FirstOrDefault(d => d.IsUnauthorized);
            if (unauth != null)
                return (false, "Please accept the 'Allow USB debugging' prompt on your tablet first.");
            return (false, "No Android device detected over USB. Make sure USB Debugging is enabled on your tablet.");
        }

        if (!IsValidSerial(ready.Serial))
            return (false, "Invalid USB device serial identifier.");

        var (code, stdout, stderr) = await RunAdbAsync(["-s", ready.Serial, "install", "-r", apkPath], 60000, ct).ConfigureAwait(false);
        if (code == 0 && stdout.Contains("Success", StringComparison.OrdinalIgnoreCase))
        {
            _autoLaunchedSerials.Remove(ready.Serial);
            await LaunchAppAsync(ready.Serial, _activePort, _sessionToken, ct).ConfigureAwait(false);
            return (true, $"Installed and launched SecondScreen on {ready.DisplayName}!");
        }

        string err = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        return (false, $"Install failed: {err.Trim()}");
    }

    public void ResetAutoLaunch()
    {
        _autoLaunchedSerials.Clear();
        _reversedSerials.Clear();
    }

    private async Task<List<AdbDeviceInfo>> ListDevicesAsync(CancellationToken ct)
    {
        var result = new List<AdbDeviceInfo>();
        var (code, stdout, _) = await RunAdbAsync(["devices", "-l"], 4000, ct).ConfigureAwait(false);
        if (code != 0 || string.IsNullOrWhiteSpace(stdout))
            return result;

        var lines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (line.StartsWith("List of devices", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("*", StringComparison.Ordinal))
                continue;

            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;

            string serial = parts[0];
            if (!IsValidSerial(serial)) continue;

            string state = parts[1];
            string model = "";
            var modelMatch = ModelRegex().Match(line);
            if (modelMatch.Success)
                model = modelMatch.Groups[1].Value;

            result.Add(new AdbDeviceInfo
            {
                Serial = serial,
                State = state,
                Model = model
            });
        }
        return result;
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunAdbAsync(
        IReadOnlyList<string> args,
        int timeoutMs,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(AdbPath) || !File.Exists(AdbPath))
            return (-1, "", "adb.exe not found");

        var psi = new ProcessStartInfo
        {
            FileName = AdbPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-1, "", "Timed out");
        }

        return (proc.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    public static string? LocateAdb()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "tools", "platform-tools", "adb.exe"),
            Path.Combine(baseDir, "platform-tools", "adb.exe"),
            Path.Combine(baseDir, "adb.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools", "adb.exe")
        };

        // Walk up parent directories (helpful during dev builds inside desktop/bin/Debug/...)
        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "tools", "platform-tools", "adb.exe"));
            dir = dir.Parent;
        }

        foreach (var path in candidates)
        {
            if (File.Exists(path))
                return path;
        }

        // Check PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var entry in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(entry.Trim(), "adb.exe");
                if (File.Exists(p)) return p;
            }
            catch { }
        }

        return null;
    }

    public static string? LocateBundledApk()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new List<string>
        {
            Path.Combine(baseDir, "SecondScreen.apk"),
            Path.Combine(baseDir, "dist", "SecondScreen.apk")
        };

        var dir = new DirectoryInfo(baseDir);
        for (int i = 0; i < 6 && dir != null; i++)
        {
            candidates.Add(Path.Combine(dir.FullName, "dist", "SecondScreen.apk"));
            candidates.Add(Path.Combine(dir.FullName, "android", "app", "build", "outputs", "apk", "release", "app-release-unsigned.apk"));
            candidates.Add(Path.Combine(dir.FullName, "android", "app", "build", "outputs", "apk", "debug", "app-debug.apk"));
            dir = dir.Parent;
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    public void Dispose()
    {
        Stop();
    }
}
