using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using SecondScreen.Desktop.Capture;
using SecondScreen.Desktop.Display;
using SecondScreen.Desktop.Encoding;
using SecondScreen.Desktop.Protocol;
using SecondScreen.Desktop.Settings;
using SecondScreen.Desktop.Transport;

namespace SecondScreen.Desktop.Core;

public sealed class StreamTelemetry
{
    public bool IsRunning { get; init; }
    public bool IsStreamingToTablet { get; init; }
    public string StatusText { get; init; } = "Idle";
    public string TabletName { get; init; } = "No tablet connected";
    public string TabletSpecs { get; init; } = "";
    public string ActiveDisplayLabel { get; init; } = "";
    public bool IsVirtualDisplayActive { get; init; }
    public bool HasAnyVirtualDisplay { get; init; }
    public bool HasVirtualDisplayDriver { get; init; }
    public string ActiveResolution { get; init; } = "-";
    public string EncoderName { get; init; } = "-";
    public double Fps { get; init; }
    public double BitrateMbps { get; init; }
    public double EncodeMs { get; init; }
    public double RttMs { get; init; }
    public bool HasAdb { get; init; }
    public bool HasUnauthorizedDevice { get; init; }
}

public sealed class StreamingCoordinator : IDisposable
{
    private readonly AppSettings _settings;
    private readonly UsbBridgeService _usb;
    private readonly StreamServer _server;

    private CancellationTokenSource? _pipelineCts;
    private Task? _pipelineTask;
    private CancellationTokenSource? _detachCts;
    private readonly object _detachLock = new();

    private volatile bool _reconfigureRequested;
    private volatile bool _keyframeRequested;
    private volatile bool _isEnabled = true;
    private volatile bool _hadReadyUsbDevice;
    private volatile bool _cachedHasVirtualDriver;
    private long _lastDriverCheckTicks;
    private int _emittingTelemetry;

    private string _activeDisplayLabel = "";
    private bool _activeDisplayIsVirtual;
    private string _activeResolution = "-";
    private string _activeEncoderName = "-";
    private double _currentFps;
    private double _currentBitrateMbps;
    private double _currentEncodeMs;

    public AppSettings Settings => _settings;
    public UsbBridgeService Usb => _usb;
    public bool IsEnabled => _isEnabled;

    public event Action<StreamTelemetry>? TelemetryUpdated;
    public event Action? DisplaysTopologyChanged;

    private readonly System.Threading.Timer _telemetryTimer;

    public StreamingCoordinator(AppSettings settings)
    {
        _settings = settings;
        _usb = new UsbBridgeService();
        _server = new StreamServer();

        _usb.DevicesChanged += OnUsbDevicesChanged;
        _server.ClientConnected += OnClientConnected;
        _server.ClientDisconnected += OnClientDisconnected;
        _server.KeyframeRequested += () => _keyframeRequested = true;

        _telemetryTimer = new System.Threading.Timer(_ => EmitTelemetry(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Start()
    {
        _isEnabled = true;
        _server.Start(_settings.Port);
        _usb.UpdateConfig(_settings.Port, _server.SessionToken, _settings.AutoConnectAndLaunch, true);
        _usb.Start();
        _telemetryTimer.Change(0, 500);
        EmitTelemetry();
    }

    public void SetEnabled(bool enabled)
    {
        _isEnabled = enabled;
        _usb.UpdateConfig(_settings.Port, _server.SessionToken, _settings.AutoConnectAndLaunch, enabled);

        if (!enabled)
        {
            StopPipeline();
            _server.DisconnectClient();
            if (_settings.AutoManageVirtualDisplay && DisplayManager.HasActiveVirtualDisplay())
            {
                Task.Run(() =>
                {
                    SaveCurrentVirtualDisplayPositionIfChanged();
                    DisplayManager.TryDisableVirtualDisplay();
                    DisplaysTopologyChanged?.Invoke();
                    EmitTelemetry();
                });
            }
        }
        else
        {
            _usb.ResetAutoLaunch();
        }
        EmitTelemetry();
    }

    public void ApplySettings()
    {
        _settings.Save();
        _usb.UpdateConfig(_settings.Port, _server.SessionToken, _settings.AutoConnectAndLaunch, _isEnabled);
        if (!_settings.AutoManageVirtualDisplay)
            CancelPendingDetach();
        _reconfigureRequested = true;
        EmitTelemetry();
    }

    public async Task<bool> LaunchOnConnectedTabletAsync()
    {
        foreach (var dev in _usb.ConnectedDevices)
        {
            if (dev.IsReady)
                return await _usb.LaunchAppAsync(dev.Serial, _settings.Port, _server.SessionToken).ConfigureAwait(false);
        }
        return false;
    }

    public void SetVirtualDisplayEnabledManual(bool enable)
    {
        CancelPendingDetach();
        Task.Run(() =>
        {
            if (enable)
            {
                DisplayManager.TryEnableVirtualDisplay(_settings.VirtualDisplayPosX, _settings.VirtualDisplayPosY);
            }
            else
            {
                SaveCurrentVirtualDisplayPositionIfChanged();
                DisplayManager.TryDisableVirtualDisplay();
            }

            DisplaysTopologyChanged?.Invoke();
            EmitTelemetry();
        });
    }

    private void SaveCurrentVirtualDisplayPositionIfChanged()
    {
        var pos = DisplayManager.GetActiveVirtualDisplayPosition();
        if (pos.HasValue && (_settings.VirtualDisplayPosX != pos.Value.X || _settings.VirtualDisplayPosY != pos.Value.Y))
        {
            _settings.VirtualDisplayPosX = pos.Value.X;
            _settings.VirtualDisplayPosY = pos.Value.Y;
            _settings.Save();
        }
    }

    private void OnUsbDevicesChanged(List<AdbDeviceInfo> devices)
    {
        bool hasReady = devices.Any(d => d.IsReady);

        // If the USB tablet was physically unplugged while connected, tear down right away
        // instead of waiting for TCP keepalive timeout so Windows reverts to 1 display promptly.
        if (_hadReadyUsbDevice && !hasReady)
        {
            if (_server.HasClient)
            {
                StopPipeline();
                _server.DisconnectClient();
            }

            if (_settings.AutoManageVirtualDisplay && DisplayManager.HasActiveVirtualDisplay())
            {
                ScheduleVirtualDisplayDetach(delayMs: 500);
            }
        }

        _hadReadyUsbDevice = hasReady;
    }

    private void OnClientConnected(ClientHello hello)
    {
        if (!_isEnabled)
        {
            _server.DisconnectClient();
            return;
        }
        CancelPendingDetach();
        StartPipeline(hello);
        EmitTelemetry();
    }

    private void OnClientDisconnected()
    {
        StopPipeline();

        if (_settings.AutoManageVirtualDisplay && DisplayManager.HasActiveVirtualDisplay())
        {
            // Brief 1.5s grace period so screen rotation or quick reconnect doesn't flicker Windows layout
            ScheduleVirtualDisplayDetach(delayMs: 1500);
        }

        EmitTelemetry();
    }

    private void ScheduleVirtualDisplayDetach(int delayMs)
    {
        lock (_detachLock)
        {
            try { _detachCts?.Cancel(); } catch { }
            _detachCts?.Dispose();
            var cts = new CancellationTokenSource();
            _detachCts = cts;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(delayMs, cts.Token).ConfigureAwait(false);
                    if (cts.IsCancellationRequested || _server.HasClient || !_settings.AutoManageVirtualDisplay)
                        return;

                    if (DisplayManager.HasActiveVirtualDisplay())
                    {
                        SaveCurrentVirtualDisplayPositionIfChanged();
                        DisplayManager.TryDisableVirtualDisplay();
                        DisplaysTopologyChanged?.Invoke();
                        EmitTelemetry();
                    }
                }
                catch (OperationCanceledException)
                {
                    // Reconnected before grace window expired
                }
            });
        }
    }

    private void CancelPendingDetach()
    {
        lock (_detachLock)
        {
            try { _detachCts?.Cancel(); } catch { }
            _detachCts?.Dispose();
            _detachCts = null;
        }
    }

    private bool ShouldUseVirtualDisplay()
    {
        if (_settings.TargetDisplayDeviceName == "AUTO_VIRTUAL")
            return true;

        // Check if user explicitly selected a virtual display (even if currently in Standby)
        var allDisplays = DisplayManager.EnumerateDisplays(includeInactiveVirtual: true);
        var match = allDisplays.FirstOrDefault(d =>
            d.DeviceName.Equals(_settings.TargetDisplayDeviceName, StringComparison.OrdinalIgnoreCase));
        return match is { IsVirtual: true };
    }

    private void StartPipeline(ClientHello hello)
    {
        StopPipeline();
        _pipelineCts = new CancellationTokenSource();
        var ct = _pipelineCts.Token;
        _pipelineTask = Task.Factory.StartNew(
            () => CaptureEncodeLoop(hello, ct),
            ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    private void StopPipeline()
    {
        try { _pipelineCts?.Cancel(); } catch { }
        try { _pipelineTask?.Wait(1500); } catch { }
        _pipelineCts?.Dispose();
        _pipelineCts = null;
        _pipelineTask = null;
        _currentFps = 0;
        _currentBitrateMbps = 0;
        _currentEncodeMs = 0;
    }

    public void RefreshVirtualDriverCache()
    {
        _cachedHasVirtualDriver = DisplayManager.HasVirtualDisplayDriver();
        _lastDriverCheckTicks = Environment.TickCount64;
        EmitTelemetry();
    }

    private void CaptureEncodeLoop(ClientHello hello, CancellationToken ct)
    {
        // Request 1ms Windows timer granularity only while actively streaming for smooth 60/90/120 FPS pacing
        timeBeginPeriod(1);
        try
        {
            RunCaptureEncodeLoop(hello, ct);
        }
        finally
        {
            timeEndPeriod(1);
        }
    }

    private void RunCaptureEncodeLoop(ClientHello hello, CancellationToken ct)
    {
        using var capturer = new DxgiScreenCapturer();
        using var encoder = new MediaFoundationEncoder();

        int framesInWindow = 0;
        var statsWatch = Stopwatch.StartNew();
        double encodeMsAcc = 0;

        while (!ct.IsCancellationRequested && _server.HasClient)
        {
            _reconfigureRequested = false;

            // Auto-enable virtual display when tablet connects if a Virtual Display Driver is in Standby
            if (_settings.AutoManageVirtualDisplay &&
                ShouldUseVirtualDisplay() &&
                !DisplayManager.HasActiveVirtualDisplay() &&
                DisplayManager.HasVirtualDisplayDriver())
            {
                if (DisplayManager.TryEnableVirtualDisplay(_settings.VirtualDisplayPosX, _settings.VirtualDisplayPosY))
                {
                    // Allow Windows DWM & DXGI time to initialize the newly extended monitor
                    Thread.Sleep(450);
                    DisplaysTopologyChanged?.Invoke();
                    EmitTelemetry();
                }
            }

            var display = DisplayManager.SelectDisplay(_settings.TargetDisplayDeviceName, out _);
            if (display == null)
            {
                Thread.Sleep(500);
                continue;
            }

            var (targetW, targetH) = _settings.ResolveTargetResolution(hello.Width, hello.Height, display.Width, display.Height);
            int targetFps = _settings.TargetFps;
            int bitrateMbps = _settings.BitrateMbps;
            string requestedCodec = (_settings.Codec == "hevc" && hello.SupportsHevc) ? "hevc" : "h264";

            // If streaming a virtual display, optionally switch the virtual monitor's native mode to match
            if (display.IsVirtual && _settings.ApplyResolutionToVirtualDisplay &&
                (display.Width != targetW || display.Height != targetH || display.RefreshRate != targetFps))
            {
                if (DisplayManager.TrySetDisplayMode(display.DeviceName, targetW, targetH, targetFps))
                {
                    Thread.Sleep(250);
                }
            }

            if (!capturer.Initialize(display.DeviceName))
            {
                Thread.Sleep(400);
                continue;
            }

            if (!encoder.Initialize(targetW, targetH, targetFps, bitrateMbps, requestedCodec))
            {
                Thread.Sleep(500);
                continue;
            }

            _activeDisplayLabel = display.DisplayLabel;
            _activeDisplayIsVirtual = display.IsVirtual;
            if (display.IsVirtual)
                SaveCurrentVirtualDisplayPositionIfChanged();
            _activeResolution = $"{targetW}×{targetH} @ {targetFps}fps";
            _activeEncoderName = encoder.EncoderName;

            _server.SendStreamConfig(new StreamConfigPacket
            {
                Codec = encoder.ActiveCodec,
                Width = targetW,
                Height = targetH,
                Fps = targetFps,
                BitrateKbps = bitrateMbps * 1000,
                ScaleMode = _settings.ScaleMode,
                EncoderName = encoder.EncoderName
            });

            byte[] nv12Buffer = new byte[targetW * targetH * 3 / 2];
            var encodedFrames = new List<EncodedFrame>(4);
            double frameIntervalMs = 1000.0 / targetFps;
            var frameWatch = Stopwatch.StartNew();
            var nextFrameTimeMs = 0.0;
            bool needFirstFrame = true;
            int idleCounter = 0;

            while (!ct.IsCancellationRequested && _server.HasClient && !_reconfigureRequested)
            {
                double nowMs = frameWatch.Elapsed.TotalMilliseconds;
                double waitMs = nextFrameTimeMs - nowMs;
                if (waitMs > 1.5)
                {
                    Thread.Sleep((int)(waitMs - 1.0));
                }
                while (frameWatch.Elapsed.TotalMilliseconds < nextFrameTimeMs && !ct.IsCancellationRequested)
                {
                    Thread.SpinWait(40);
                }

                nextFrameTimeMs = Math.Max(nextFrameTimeMs + frameIntervalMs, frameWatch.Elapsed.TotalMilliseconds);

                bool forceKey = needFirstFrame || _keyframeRequested;
                if (_keyframeRequested) _keyframeRequested = false;

                bool forceOutput = forceKey || (++idleCounter >= Math.Max(2, targetFps / 15));

                int capTimeout = Math.Max(2, (int)(frameIntervalMs * 0.6));
                int capStatus = capturer.CaptureToNv12(nv12Buffer, targetW, targetH, capTimeout, _settings.ShowCursor, forceOutput);
                if (capStatus < 0)
                {
                    break;
                }
                if (capStatus == 0)
                    continue;

                idleCounter = 0;
                long tsUs = StreamServer.GetTimestampUs();
                var encStart = Stopwatch.GetTimestamp();

                encoder.EncodeNv12(nv12Buffer, tsUs, forceKey, encodedFrames);

                double encMs = (Stopwatch.GetTimestamp() - encStart) * 1000.0 / Stopwatch.Frequency;
                encodeMsAcc += encMs;

                foreach (var ef in encodedFrames)
                {
                    _server.SendVideoFrame(ef.Buffer, ef.Length, ef.IsKeyframe, ef.TimestampUs, ef.IsPooled);
                    framesInWindow++;
                    needFirstFrame = false;
                }

                if (statsWatch.ElapsedMilliseconds >= 1000)
                {
                    double secs = statsWatch.Elapsed.TotalSeconds;
                    _currentFps = framesInWindow / secs;
                    _currentBitrateMbps = (_server.BytesSentSinceReset * 8.0) / (secs * 1_000_000.0);
                    _currentEncodeMs = framesInWindow > 0 ? (encodeMsAcc / framesInWindow) : 0;

                    framesInWindow = 0;
                    encodeMsAcc = 0;
                    statsWatch.Restart();
                }
            }
        }
    }

    private void EmitTelemetry()
    {
        if (Interlocked.Exchange(ref _emittingTelemetry, 1) != 0)
            return;

        try
        {
            var hello = _server.ConnectedClientInfo;
            bool hasClient = _server.HasClient && hello != null;
            bool hasActiveVirtual = DisplayManager.HasActiveVirtualDisplay();

            // Avoid querying 300+ CCD paths twice per second when idle — refresh driver presence every 8s or when active
            long nowTicks = Environment.TickCount64;
            if (hasActiveVirtual)
            {
                _cachedHasVirtualDriver = true;
                _lastDriverCheckTicks = nowTicks;
            }
            else if (nowTicks - _lastDriverCheckTicks > 8000 || _lastDriverCheckTicks == 0)
            {
                _cachedHasVirtualDriver = DisplayManager.HasVirtualDisplayDriver();
                _lastDriverCheckTicks = nowTicks;
            }
            bool hasVirtualDriver = hasActiveVirtual || _cachedHasVirtualDriver;
            bool hasUnauth = _usb.ConnectedDevices.Exists(d => d.IsUnauthorized);

            string status;
            if (!_isEnabled)
                status = "Paused";
            else if (hasClient)
                status = _activeDisplayIsVirtual ? "Streaming Extended Display" : "Streaming Display";
            else
                status = _usb.LastStatusMessage;

            TelemetryUpdated?.Invoke(new StreamTelemetry
            {
                IsRunning = _isEnabled,
                IsStreamingToTablet = hasClient,
                StatusText = status,
                TabletName = hasClient ? hello!.Model : (_usb.ConnectedDevices.Count > 0 ? _usb.ConnectedDevices[0].DisplayName : "No tablet plugged in"),
                TabletSpecs = hasClient ? $"{hello!.Width}×{hello.Height} · {hello.RefreshRate}Hz" : "",
                ActiveDisplayLabel = _activeDisplayLabel,
                IsVirtualDisplayActive = _activeDisplayIsVirtual,
                HasAnyVirtualDisplay = hasActiveVirtual,
                HasVirtualDisplayDriver = hasVirtualDriver,
                ActiveResolution = hasClient ? _activeResolution : "-",
                EncoderName = hasClient ? _activeEncoderName : "-",
                Fps = _currentFps,
                BitrateMbps = _currentBitrateMbps,
                EncodeMs = _currentEncodeMs,
                RttMs = _server.RttMs,
                HasAdb = !string.IsNullOrEmpty(_usb.AdbPath),
                HasUnauthorizedDevice = hasUnauth
            });
        }
        finally
        {
            Volatile.Write(ref _emittingTelemetry, 0);
        }
    }

    public void Dispose()
    {
        CancelPendingDetach();
        _telemetryTimer.Dispose();
        StopPipeline();
        _usb.Dispose();
        _server.Dispose();

        // Cleanly revert Windows back to physical display(s) on app exit
        if (_settings.AutoManageVirtualDisplay && DisplayManager.HasActiveVirtualDisplay())
        {
            SaveCurrentVirtualDisplayPositionIfChanged();
            DisplayManager.TryDisableVirtualDisplay();
        }
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);
}
