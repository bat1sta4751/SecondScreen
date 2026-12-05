using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using SecondScreen.Desktop.Capture;
using SecondScreen.Desktop.Core;
using SecondScreen.Desktop.Display;
using SecondScreen.Desktop.Encoding;
using SecondScreen.Desktop.Settings;
using SecondScreen.Desktop.UI;
using Forms = System.Windows.Forms;

namespace SecondScreen.Desktop;

public partial class App : System.Windows.Application
{
    private enum TrayIconState { Idle, Streaming, Paused }

    private Mutex? _singleInstanceMutex;
    private StreamingCoordinator? _coordinator;
    private MainWindow? _mainWindow;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayToggleItem;

    // Cached tray icons + native HICON handles (prevents GDI handle leaks)
    private Icon? _iconIdle;
    private Icon? _iconStreaming;
    private Icon? _iconPaused;
    private IntPtr _hIconIdle;
    private IntPtr _hIconStreaming;
    private IntPtr _hIconPaused;
    private TrayIconState _currentTrayState = TrayIconState.Idle;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            int code = RunSelfTest();
            Shutdown(code);
            return;
        }

        _singleInstanceMutex = new Mutex(true, "SecondScreen_Desktop_SingleInstance_v1", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                "SecondScreen is already running (check your system tray).",
                "SecondScreen",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown(0);
            return;
        }

        var settings = AppSettings.Load();
        _coordinator = new StreamingCoordinator(settings);
        _coordinator.TelemetryUpdated += OnTelemetryForTray;
        _coordinator.Start();

        SetupTrayIcon();

        _mainWindow = new MainWindow(_coordinator);
        bool startMin = settings.StartMinimized || e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase));
        bool forceWizard = e.Args.Any(a => a.Equals("--setup", StringComparison.OrdinalIgnoreCase));

        if (forceWizard || (!settings.CompletedSetupWizard && !startMin))
        {
            OpenSetupWizard();
            _mainWindow.ReloadSettingsFromModel();
            _mainWindow.Show();
        }
        else if (!startMin)
        {
            _mainWindow.Show();
        }
    }

    public void OpenSetupWizard()
    {
        if (_coordinator == null) return;
        var wizard = new SetupWizardWindow(_coordinator);
        wizard.ShowDialog();
        _mainWindow?.ReloadSettingsFromModel();
    }

    private void SetupTrayIcon()
    {
        (_iconIdle, _hIconIdle) = CreateTrayIcon(Color.FromArgb(59, 130, 246));
        (_iconStreaming, _hIconStreaming) = CreateTrayIcon(Color.FromArgb(34, 197, 94));
        (_iconPaused, _hIconPaused) = CreateTrayIcon(Color.FromArgb(120, 128, 145));

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open SecondScreen", null, (_, _) => ShowMainWindow());
        menu.Items.Add("Open App on Tablet", null, async (_, _) =>
        {
            if (_coordinator != null)
                await _coordinator.LaunchOnConnectedTabletAsync();
        });
        _trayToggleItem = new Forms.ToolStripMenuItem("Pause Streaming", null, (_, _) =>
        {
            if (_coordinator != null)
                _coordinator.SetEnabled(!_coordinator.IsEnabled);
        });
        menu.Items.Add(_trayToggleItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Setup Wizard...", null, (_, _) => Dispatcher.BeginInvoke(OpenSetupWizard));
        menu.Items.Add("Windows Display Settings", null, (_, _) => DisplayManager.OpenWindowsDisplaySettings());
        menu.Items.Add("Quit", null, (_, _) => QuitApplication());

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _iconIdle,
            Text = "SecondScreen — Waiting for USB tablet",
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.DoubleClick += (_, _) => ShowMainWindow();
    }

    private void OnTelemetryForTray(StreamTelemetry t)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_trayIcon == null) return;

            var nextState = !t.IsRunning
                ? TrayIconState.Paused
                : (t.IsStreamingToTablet ? TrayIconState.Streaming : TrayIconState.Idle);

            if (nextState != _currentTrayState)
            {
                _currentTrayState = nextState;
                _trayIcon.Icon = nextState switch
                {
                    TrayIconState.Streaming => _iconStreaming,
                    TrayIconState.Paused => _iconPaused,
                    _ => _iconIdle
                };
            }

            string tip = t.IsStreamingToTablet
                ? $"SecondScreen — {t.TabletName} ({t.Fps:0}fps)"
                : $"SecondScreen — {t.StatusText}";
            if (tip.Length > 63) tip = tip[..63];
            if (_trayIcon.Text != tip)
                _trayIcon.Text = tip;

            if (_trayToggleItem != null)
            {
                string toggleLabel = t.IsRunning ? "Pause Streaming" : "Resume Streaming";
                if (_trayToggleItem.Text != toggleLabel)
                    _trayToggleItem.Text = toggleLabel;
            }
        });
    }

    public void ShowMainWindow()
    {
        if (_mainWindow == null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();
    }

    public void QuitApplication()
    {
        if (_mainWindow != null)
        {
            _mainWindow.AllowClose = true;
            _mainWindow.Close();
        }
        Shutdown(0);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        _iconIdle?.Dispose();
        _iconStreaming?.Dispose();
        _iconPaused?.Dispose();
        if (_hIconIdle != IntPtr.Zero) DestroyIcon(_hIconIdle);
        if (_hIconStreaming != IntPtr.Zero) DestroyIcon(_hIconStreaming);
        if (_hIconPaused != IntPtr.Zero) DestroyIcon(_hIconPaused);

        _coordinator?.Dispose();
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private static (Icon Icon, IntPtr Handle) CreateTrayIcon(Color accent)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        using var bodyBrush = new SolidBrush(Color.FromArgb(24, 28, 40));
        using var borderPen = new Pen(accent, 2.6f);
        g.FillRectangle(bodyBrush, 3, 6, 26, 17);
        g.DrawRectangle(borderPen, 3, 6, 26, 17);

        using var standPen = new Pen(accent, 2.5f);
        g.DrawLine(standPen, 16, 23, 16, 27);
        g.DrawLine(standPen, 10, 27, 22, 27);

        using var dotBrush = new SolidBrush(accent);
        g.FillEllipse(dotBrush, 13, 12, 6, 6);

        IntPtr hIcon = bmp.GetHicon();
        return (Icon.FromHandle(hIcon), hIcon);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static int RunSelfTest()
    {
        try
        {
            var displays = DisplayManager.EnumerateDisplays(includeInactiveVirtual: false);
            Console.WriteLine($"[SelfTest] Active displays detected: {displays.Count}");
            foreach (var d in displays)
                Console.WriteLine($"  - {d.DisplayLabel}");

            var (ccdOk, ccdSummary) = DisplayManager.RunCcdSelfTest();
            Console.WriteLine($"[SelfTest] {ccdSummary}");
            if (!ccdOk) return 4;

            using var encoder = new MediaFoundationEncoder();
            bool encOk = encoder.Initialize(1280, 720, 60, 10, "h264");
            Console.WriteLine($"[SelfTest] H.264 Encoder init={encOk}, Name={encoder.EncoderName}, Hardware={encoder.IsHardware}");
            if (!encOk) return 2;

            byte[] bgra = new byte[1280 * 720 * 4];
            byte[] nv12 = new byte[1280 * 720 * 3 / 2];
            for (int i = 0; i < bgra.Length; i += 4)
            {
                bgra[i] = 180;     // B
                bgra[i + 1] = 120; // G
                bgra[i + 2] = 60;  // R
                bgra[i + 3] = 255; // A
            }
            DxgiScreenCapturer.ConvertBgraToNv12(bgra, 1280, 720, nv12, 1280, 720, null, null);
            Console.WriteLine($"[SelfTest] BGRA->NV12 ok: Y[0]={nv12[0]}, U[0]={nv12[1280 * 720]}, V[0]={nv12[1280 * 720 + 1]}");

            var frames = new List<EncodedFrame>(4);
            int encodedTotal = 0;
            int totalBytes = 0;
            for (int i = 0; i < 10; i++)
            {
                nv12[i * 100] = (byte)(i * 20);
                encoder.EncodeNv12(nv12, i * 16667L, i == 0, frames);
                foreach (var f in frames)
                {
                    encodedTotal++;
                    totalBytes += f.Length;
                    f.ReturnBuffer();
                }
            }
            Console.WriteLine($"[SelfTest] Encoded {encodedTotal} packets, total {totalBytes} bytes.");
            return encodedTotal > 0 ? 0 : 3;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SelfTest] FAILED: {ex}");
            return 1;
        }
    }
}
