using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SecondScreen.Desktop.Core;
using SecondScreen.Desktop.Display;
using SecondScreen.Desktop.Transport;
using MessageBox = System.Windows.MessageBox;

namespace SecondScreen.Desktop.UI;

public partial class MainWindow : Window
{
    private static readonly SolidColorBrush BrushVddActiveBg = CreateFrozenBrush(18, 34, 28);
    private static readonly SolidColorBrush BrushVddActiveBorder = CreateFrozenBrush(30, 74, 54);
    private static readonly SolidColorBrush BrushVddStandbyBg = CreateFrozenBrush(20, 28, 42);
    private static readonly SolidColorBrush BrushVddStandbyBorder = CreateFrozenBrush(42, 62, 94);
    private static readonly SolidColorBrush BrushVddMissingBg = CreateFrozenBrush(22, 29, 44);
    private static readonly SolidColorBrush BrushVddMissingBorder = CreateFrozenBrush(40, 53, 77);
    private static readonly SolidColorBrush BrushStatusPaused = CreateFrozenBrush(142, 150, 171);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly StreamingCoordinator _coordinator;
    private readonly DispatcherTimer _bitrateDebounceTimer;
    private bool _isLoadingUi = true;
    private bool _hasActiveVirtualDisplay;
    private bool _hasVirtualDisplayDriver;
    private bool _isStreaming;
    private readonly List<string> _displayDeviceNames = new();

    public bool AllowClose { get; set; }

    private static readonly string[] ResolutionPresets =
    [
        "Match Tablet",
        "2560x1600",
        "2560x1440",
        "1920x1200",
        "1920x1080",
        "1600x1000",
        "1280x800",
        "1280x720",
        "Match Display",
        "Custom"
    ];

    private static readonly (string Key, string Label)[] ScaleModes =
    [
        ("fit", "Fit (Keep Ratio)"),
        ("fill", "Fill (Crop)"),
        ("stretch", "Stretch")
    ];

    public MainWindow(StreamingCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;
        _bitrateDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _bitrateDebounceTimer.Tick += (_, _) =>
        {
            _bitrateDebounceTimer.Stop();
            SaveAndApplySettings();
        };
        SourceInitialized += (_, _) => EnableDarkTitleBar();

        PopulateStaticControls();
        RefreshDisplayList();
        LoadSettingsIntoUi();

        _coordinator.TelemetryUpdated += OnTelemetryUpdated;
        _coordinator.DisplaysTopologyChanged += OnDisplaysTopologyChanged;
    }

    private void OnDisplaysTopologyChanged() => Dispatcher.BeginInvoke(RefreshDisplayList);

    private void PopulateStaticControls()
    {
        ResolutionCombo.Items.Clear();
        foreach (var preset in ResolutionPresets)
            ResolutionCombo.Items.Add(preset);

        ScaleModeCombo.Items.Clear();
        foreach (var (_, label) in ScaleModes)
            ScaleModeCombo.Items.Add(label);
    }

    private void RefreshDisplayList()
    {
        bool prevLoading = _isLoadingUi;
        _isLoadingUi = true;

        _displayDeviceNames.Clear();
        DisplayCombo.Items.Clear();

        _displayDeviceNames.Add("AUTO_VIRTUAL");
        DisplayCombo.Items.Add("Auto — Extended Virtual Display (or fallback)");

        var displays = DisplayManager.EnumerateDisplays(includeInactiveVirtual: false);
        _hasActiveVirtualDisplay = false;
        foreach (var d in displays)
        {
            if (d.IsVirtual && d.IsAttached) _hasActiveVirtualDisplay = true;
            _displayDeviceNames.Add(d.DeviceName);
            DisplayCombo.Items.Add(d.DisplayLabel);
        }
        _hasVirtualDisplayDriver = _hasActiveVirtualDisplay || DisplayManager.HasVirtualDisplayDriver();

        if (!_hasActiveVirtualDisplay && _hasVirtualDisplayDriver)
        {
            _displayDeviceNames.Add("AUTO_VIRTUAL_STANDBY");
            DisplayCombo.Items.Add("Virtual Display [Standby — activates on USB plug-in]");
        }

        int selIdx = _displayDeviceNames.IndexOf(_coordinator.Settings.TargetDisplayDeviceName);
        DisplayCombo.SelectedIndex = selIdx >= 0 ? selIdx : 0;

        UpdateVirtualDisplayBanner(_hasVirtualDisplayDriver, _hasActiveVirtualDisplay, _isStreaming);
        _isLoadingUi = prevLoading;
    }

    private void LoadSettingsIntoUi()
    {
        _isLoadingUi = true;
        var s = _coordinator.Settings;

        int resIdx = Array.IndexOf(ResolutionPresets, s.ResolutionPreset);
        ResolutionCombo.SelectedIndex = resIdx >= 0 ? resIdx : 0;
        CustomWidthBox.Text = s.CustomWidth.ToString();
        CustomHeightBox.Text = s.CustomHeight.ToString();
        CustomResolutionPanel.Visibility = s.ResolutionPreset == "Custom" ? Visibility.Visible : Visibility.Collapsed;

        Fps30Radio.IsChecked = s.TargetFps == 30;
        Fps60Radio.IsChecked = s.TargetFps == 60;
        Fps90Radio.IsChecked = s.TargetFps == 90;
        Fps120Radio.IsChecked = s.TargetFps == 120;

        BitrateSlider.Value = s.BitrateMbps;
        UpdateBitrateLabel(s.BitrateMbps);

        CodecH264Radio.IsChecked = s.Codec != "hevc";
        CodecHevcRadio.IsChecked = s.Codec == "hevc";

        int scaleIdx = Array.FindIndex(ScaleModes, m => m.Key == s.ScaleMode);
        ScaleModeCombo.SelectedIndex = scaleIdx >= 0 ? scaleIdx : 0;

        AutoLaunchCheck.IsChecked = s.AutoConnectAndLaunch;
        AutoManageVirtualDisplayCheck.IsChecked = s.AutoManageVirtualDisplay;
        MatchVirtualResCheck.IsChecked = s.ApplyResolutionToVirtualDisplay;
        ShowCursorCheck.IsChecked = s.ShowCursor;
        MinimizeTrayCheck.IsChecked = s.MinimizeToTrayOnClose;
        StartWithWindowsCheck.IsChecked = s.StartWithWindows;

        _isLoadingUi = false;
    }

    private void UpdateVirtualDisplayBanner(bool hasDriver, bool isActive, bool isStreaming)
    {
        if (isActive)
        {
            VirtualDisplayTitle.Text = "Extended Virtual Monitor Active";
            VirtualDisplayDesc.Text = _coordinator.Settings.AutoManageVirtualDisplay
                ? "Second monitor is active. Automatically reverts to 1 display when you unplug the tablet."
                : "A Windows Virtual Display is active. Drag windows onto it like a real second monitor.";
            VirtualDisplayActionButton.Content = isStreaming ? "Arrange" : "Disable";
            VirtualDisplayCard.Background = BrushVddActiveBg;
            VirtualDisplayCard.BorderBrush = BrushVddActiveBorder;
        }
        else if (hasDriver)
        {
            VirtualDisplayTitle.Text = "Virtual Monitor Ready (Standby)";
            VirtualDisplayDesc.Text = _coordinator.Settings.AutoManageVirtualDisplay
                ? "Single display active. Automatically extends to 2nd monitor when your tablet plugs in."
                : "Virtual display is currently detached. Click Enable to attach it.";
            VirtualDisplayActionButton.Content = "Enable";
            VirtualDisplayCard.Background = BrushVddStandbyBg;
            VirtualDisplayCard.BorderBrush = BrushVddStandbyBorder;
        }
        else
        {
            VirtualDisplayTitle.Text = "Extend Desktop with Virtual Display Driver";
            VirtualDisplayDesc.Text = "No virtual monitor detected yet (currently mirroring). Install the open-source Virtual Display Driver for a true extended second screen.";
            VirtualDisplayActionButton.Content = "Get Driver";
            VirtualDisplayCard.Background = BrushVddMissingBg;
            VirtualDisplayCard.BorderBrush = BrushVddMissingBorder;
        }
    }

    private void OnTelemetryUpdated(StreamTelemetry t)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusTitleText.Text = t.StatusText;
            TabletSubText.Text = string.IsNullOrEmpty(t.TabletSpecs)
                ? t.TabletName
                : $"{t.TabletName} · {t.TabletSpecs}";

            if (!t.IsRunning)
            {
                StatusDot.Fill = BrushStatusPaused;
                ModeBadgeText.Text = "PAUSED";
                PauseResumeButton.Content = "Resume";
            }
            else if (t.IsStreamingToTablet)
            {
                StatusDot.Fill = (SolidColorBrush)FindResource("StatusGreen");
                ModeBadgeText.Text = t.IsVirtualDisplayActive ? "EXTENDED" : "MIRROR";
                PauseResumeButton.Content = "Pause";
            }
            else if (t.HasUnauthorizedDevice)
            {
                StatusDot.Fill = (SolidColorBrush)FindResource("StatusAmber");
                ModeBadgeText.Text = "ALLOW USB";
                PauseResumeButton.Content = "Pause";
            }
            else
            {
                StatusDot.Fill = (SolidColorBrush)FindResource("AccentBlue");
                ModeBadgeText.Text = t.HasAdb ? "USB READY" : "NO ADB";
                PauseResumeButton.Content = "Pause";
            }

            if (t.IsStreamingToTablet)
            {
                StatFpsText.Text = $"{t.Fps:0.0}";
                StatLatencyText.Text = t.RttMs > 0 ? $"{t.RttMs + t.EncodeMs:0.0} ms" : $"{t.EncodeMs:0.0} ms";
                StatBitrateText.Text = $"{t.BitrateMbps:0.1} Mbps";
                StatStreamText.Text = t.ActiveResolution;
                EncoderFooterText.Text = $"Encoder: {t.EncoderName}";
            }
            else
            {
                StatFpsText.Text = "—";
                StatLatencyText.Text = "—";
                StatBitrateText.Text = "—";
                StatStreamText.Text = "Waiting";
                EncoderFooterText.Text = t.HasAdb ? "USB ADB Bridge: Active" : "USB ADB Bridge: adb.exe missing";
            }

            if (t.HasAnyVirtualDisplay != _hasActiveVirtualDisplay ||
                t.HasVirtualDisplayDriver != _hasVirtualDisplayDriver ||
                t.IsStreamingToTablet != _isStreaming)
            {
                _hasActiveVirtualDisplay = t.HasAnyVirtualDisplay;
                _hasVirtualDisplayDriver = t.HasVirtualDisplayDriver;
                _isStreaming = t.IsStreamingToTablet;
                UpdateVirtualDisplayBanner(_hasVirtualDisplayDriver, _hasActiveVirtualDisplay, _isStreaming);
            }
        });
    }

    private void SaveAndApplySettings()
    {
        if (_isLoadingUi) return;

        var s = _coordinator.Settings;
        if (DisplayCombo.SelectedIndex >= 0 && DisplayCombo.SelectedIndex < _displayDeviceNames.Count)
        {
            var chosen = _displayDeviceNames[DisplayCombo.SelectedIndex];
            s.TargetDisplayDeviceName = chosen == "AUTO_VIRTUAL_STANDBY" ? "AUTO_VIRTUAL" : chosen;
        }

        if (ResolutionCombo.SelectedItem is string res)
            s.ResolutionPreset = res;

        if (int.TryParse(CustomWidthBox.Text, out int cw)) s.CustomWidth = cw;
        if (int.TryParse(CustomHeightBox.Text, out int ch)) s.CustomHeight = ch;

        s.BitrateMbps = (int)BitrateSlider.Value;

        if (ScaleModeCombo.SelectedIndex >= 0 && ScaleModeCombo.SelectedIndex < ScaleModes.Length)
            s.ScaleMode = ScaleModes[ScaleModeCombo.SelectedIndex].Key;

        s.AutoConnectAndLaunch = AutoLaunchCheck.IsChecked == true;
        s.AutoManageVirtualDisplay = AutoManageVirtualDisplayCheck.IsChecked == true;
        s.ApplyResolutionToVirtualDisplay = MatchVirtualResCheck.IsChecked == true;
        s.ShowCursor = ShowCursorCheck.IsChecked == true;
        s.MinimizeToTrayOnClose = MinimizeTrayCheck.IsChecked == true;
        s.StartWithWindows = StartWithWindowsCheck.IsChecked == true;

        _coordinator.ApplySettings();
        UpdateVirtualDisplayBanner(_hasVirtualDisplayDriver, _hasActiveVirtualDisplay, _isStreaming);
    }

    private void UpdateBitrateLabel(int mbps)
    {
        string tag = mbps switch
        {
            <= 10 => "Low Latency",
            <= 20 => "Balanced",
            <= 34 => "Crisp Text",
            _ => "Ultra Sharp"
        };
        BitrateLabel.Text = $"{mbps} Mbps · {tag}";
    }

    private void SettingControl_Changed(object sender, SelectionChangedEventArgs e) => SaveAndApplySettings();

    private void ResolutionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ResolutionCombo.SelectedItem is string res)
            CustomResolutionPanel.Visibility = res == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        SaveAndApplySettings();
    }

    private void ApplyCustomResolution_Click(object sender, RoutedEventArgs e) => SaveAndApplySettings();

    private void FpsRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        if (Fps30Radio.IsChecked == true) _coordinator.Settings.TargetFps = 30;
        else if (Fps60Radio.IsChecked == true) _coordinator.Settings.TargetFps = 60;
        else if (Fps90Radio.IsChecked == true) _coordinator.Settings.TargetFps = 90;
        else if (Fps120Radio.IsChecked == true) _coordinator.Settings.TargetFps = 120;
        SaveAndApplySettings();
    }

    private void CodecRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isLoadingUi) return;
        _coordinator.Settings.Codec = CodecHevcRadio.IsChecked == true ? "hevc" : "h264";
        SaveAndApplySettings();
    }

    private void BitrateSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int val = (int)e.NewValue;
        if (BitrateLabel != null) UpdateBitrateLabel(val);
        if (_isLoadingUi) return;
        _bitrateDebounceTimer.Stop();
        _bitrateDebounceTimer.Start();
    }

    private void Toggle_Changed(object sender, RoutedEventArgs e) => SaveAndApplySettings();

    private void RefreshDisplays_Click(object sender, RoutedEventArgs e) => RefreshDisplayList();

    public void ReloadSettingsFromModel()
    {
        RefreshDisplayList();
        LoadSettingsIntoUi();
    }

    private void SetupWizardButton_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is App app)
        {
            app.OpenSetupWizard();
        }
    }

    private void PauseResumeButton_Click(object sender, RoutedEventArgs e)
    {
        _coordinator.SetEnabled(!_coordinator.IsEnabled);
    }

    private async void OpenOnTabletButton_Click(object sender, RoutedEventArgs e)
    {
        OpenOnTabletButton.IsEnabled = false;
        try
        {
            bool ok = await _coordinator.LaunchOnConnectedTabletAsync();
            if (!ok)
            {
                MessageBox.Show(
                    "Could not open SecondScreen on the tablet.\n\nCheck that:\n1. Your tablet is connected via USB\n2. USB Debugging is enabled & allowed on the tablet\n3. The SecondScreen Android app is installed (click 'Install App to Tablet')",
                    "SecondScreen",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        finally
        {
            OpenOnTabletButton.IsEnabled = true;
        }
    }

    private async void InstallApkButton_Click(object sender, RoutedEventArgs e)
    {
        var apk = UsbBridgeService.LocateBundledApk();
        if (string.IsNullOrEmpty(apk))
        {
            MessageBox.Show(
                "SecondScreen.apk was not found next to the app or in the dist/ folder.",
                "Install App to Tablet",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        InstallApkButton.IsEnabled = false;
        InstallApkButton.Content = "Installing...";
        try
        {
            var (ok, msg) = await _coordinator.Usb.InstallApkAsync(apk);
            MessageBox.Show(msg, "Install App to Tablet", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        finally
        {
            InstallApkButton.Content = "Install App to Tablet";
            InstallApkButton.IsEnabled = true;
        }
    }

    private void VirtualDisplayActionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_hasActiveVirtualDisplay)
        {
            if (_isStreaming)
                DisplayManager.OpenWindowsDisplaySettings();
            else
                _coordinator.SetVirtualDisplayEnabledManual(false);
        }
        else if (_hasVirtualDisplayDriver)
        {
            _coordinator.SetVirtualDisplayEnabledManual(true);
        }
        else
        {
            DisplayManager.OpenVirtualDisplayDriverDownload();
        }
    }

    private void OpenDisplaySettings_Click(object sender, RoutedEventArgs e)
    {
        DisplayManager.OpenWindowsDisplaySettings();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose && _coordinator.Settings.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _bitrateDebounceTimer.Stop();
        _coordinator.TelemetryUpdated -= OnTelemetryUpdated;
        _coordinator.DisplaysTopologyChanged -= OnDisplaysTopologyChanged;
        base.OnClosed(e);
    }

    private void EnableDarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int useDark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref useDark, sizeof(int));
        }
        catch { }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
