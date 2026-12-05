using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SecondScreen.Desktop.Core;
using SecondScreen.Desktop.Display;
using SecondScreen.Desktop.Transport;

namespace SecondScreen.Desktop.UI;

public partial class SetupWizardWindow : Window
{
    private static readonly SolidColorBrush BrushDoneBadgeBg = CreateFrozenBrush(22, 54, 40);
    private static readonly SolidColorBrush BrushGreenText = CreateFrozenBrush(74, 222, 128);
    private static readonly SolidColorBrush BrushAmberText = CreateFrozenBrush(251, 191, 36);
    private static readonly SolidColorBrush BrushOkBoxBg = CreateFrozenBrush(18, 34, 28);
    private static readonly SolidColorBrush BrushOkBoxBorder = CreateFrozenBrush(30, 74, 54);
    private static readonly SolidColorBrush BrushWarnBoxBg = CreateFrozenBrush(33, 27, 18);
    private static readonly SolidColorBrush BrushWarnBoxBorder = CreateFrozenBrush(82, 62, 28);
    private static readonly SolidColorBrush BrushInfoBoxBg = CreateFrozenBrush(22, 29, 44);
    private static readonly SolidColorBrush BrushInfoBoxBorder = CreateFrozenBrush(40, 53, 77);
    private static readonly SolidColorBrush BrushIdleBoxBg = CreateFrozenBrush(18, 23, 34);

    private static SolidColorBrush CreateFrozenBrush(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private readonly StreamingCoordinator _coordinator;
    private readonly DispatcherTimer _liveTimer;
    private int _step;
    private string? _lastCheckedSerial;
    private bool _appConfirmedInstalled;

    public SetupWizardWindow(StreamingCoordinator coordinator)
    {
        InitializeComponent();
        _coordinator = coordinator;
        SourceInitialized += (_, _) => EnableDarkTitleBar();

        LoadCurrentSettings();

        _liveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _liveTimer.Tick += async (_, _) => await RefreshLiveStepStatusAsync();
        _liveTimer.Start();

        UpdateStepUi();
        _ = RefreshLiveStepStatusAsync();
    }

    private void LoadCurrentSettings()
    {
        var s = _coordinator.Settings;
        ModeExtendedRadio.IsChecked = s.TargetDisplayDeviceName == "AUTO_VIRTUAL" || DisplayManager.HasVirtualDisplayDriver();
        ModeMirrorRadio.IsChecked = !ModeExtendedRadio.IsChecked;

        WizFps30.IsChecked = s.TargetFps == 30;
        WizFps60.IsChecked = s.TargetFps == 60;
        WizFps90.IsChecked = s.TargetFps == 90;
        WizFps120.IsChecked = s.TargetFps == 120;

        if (s.BitrateMbps <= 12) WizQualFast.IsChecked = true;
        else if (s.BitrateMbps <= 22) WizQualBalanced.IsChecked = true;
        else WizQualCrisp.IsChecked = true;

        WizAutoLaunchCheck.IsChecked = s.AutoConnectAndLaunch;
        WizAutoRevertCheck.IsChecked = s.AutoManageVirtualDisplay;
        WizStartWindowsCheck.IsChecked = s.StartWithWindows;
    }

    private void UpdateStepUi()
    {
        StepPanel0.Visibility = _step == 0 ? Visibility.Visible : Visibility.Collapsed;
        StepPanel1.Visibility = _step == 1 ? Visibility.Visible : Visibility.Collapsed;
        StepPanel2.Visibility = _step == 2 ? Visibility.Visible : Visibility.Collapsed;
        StepPanel3.Visibility = _step == 3 ? Visibility.Visible : Visibility.Collapsed;

        var badges = new[] { StepBadge0, StepBadge1, StepBadge2, StepBadge3 };
        var labels = new[] { StepLabel0, StepLabel1, StepLabel2, StepLabel3 };
        var accent = (SolidColorBrush)FindResource("AccentBlue");
        var bgInput = (SolidColorBrush)FindResource("BgInput");
        var textSec = (SolidColorBrush)FindResource("TextSecondary");

        for (int i = 0; i < 4; i++)
        {
            if (i == _step)
            {
                badges[i].Background = accent;
                labels[i].Foreground = System.Windows.Media.Brushes.White;
            }
            else if (i < _step)
            {
                badges[i].Background = BrushDoneBadgeBg;
                labels[i].Foreground = BrushGreenText;
            }
            else
            {
                badges[i].Background = bgInput;
                labels[i].Foreground = textSec;
            }
        }

        BackBtn.Visibility = _step > 0 ? Visibility.Visible : Visibility.Collapsed;
        NextBtn.Content = _step == 3 ? "Finish & Launch" : "Next →";
    }

    private async Task RefreshLiveStepStatusAsync()
    {
        if (_step == 0)
        {
            RefreshVddStatus();
        }
        else if (_step == 1)
        {
            RefreshUsbDetectionUi();
        }
        else if (_step == 2)
        {
            await RefreshApkStatusAsync();
        }
    }

    private void RefreshVddStatus()
    {
        bool extendedSelected = ModeExtendedRadio.IsChecked == true;
        VddStatusBox.Visibility = extendedSelected ? Visibility.Visible : Visibility.Collapsed;
        if (!extendedSelected) return;

        bool hasVdd = DisplayManager.HasVirtualDisplayDriver();
        if (hasVdd)
        {
            VddStatusTitle.Text = "✓ Virtual Display Driver detected";
            VddStatusTitle.Foreground = BrushGreenText;
            VddStatusSub.Text = "Extended desktop mode is ready to use.";
            VddStatusBox.Background = BrushOkBoxBg;
            VddStatusBox.BorderBrush = BrushOkBoxBorder;
            VddDownloadBtn.Visibility = Visibility.Collapsed;
        }
        else
        {
            VddStatusTitle.Text = "Virtual Display Driver not installed yet";
            VddStatusTitle.Foreground = BrushAmberText;
            VddStatusSub.Text = "Install the open-source Windows Virtual Display Driver, then click ↻ (or continue to mirror until installed).";
            VddStatusBox.Background = BrushWarnBoxBg;
            VddStatusBox.BorderBrush = BrushWarnBoxBorder;
            VddDownloadBtn.Visibility = Visibility.Visible;
        }
    }

    private void RefreshUsbDetectionUi()
    {
        var devices = _coordinator.Usb.ConnectedDevices;
        var ready = devices.FirstOrDefault(d => d.IsReady);
        var unauth = devices.FirstOrDefault(d => d.IsUnauthorized);

        if (ready != null)
        {
            UsbDetectDot.Fill = (SolidColorBrush)FindResource("StatusGreen");
            UsbDetectTitle.Text = $"✓ Detected: {ready.DisplayName}";
            UsbDetectSub.Text = "USB connection authorized and ready. Click Next to check/install the tablet app.";
            UsbDetectBox.Background = BrushOkBoxBg;
            UsbDetectBox.BorderBrush = BrushOkBoxBorder;
        }
        else if (unauth != null)
        {
            UsbDetectDot.Fill = (SolidColorBrush)FindResource("StatusAmber");
            UsbDetectTitle.Text = "Tablet detected — tap 'Allow USB debugging'";
            UsbDetectSub.Text = "Look at your tablet screen, check 'Always allow from this computer', and tap Allow.";
            UsbDetectBox.Background = BrushWarnBoxBg;
            UsbDetectBox.BorderBrush = BrushWarnBoxBorder;
        }
        else
        {
            UsbDetectDot.Fill = (SolidColorBrush)FindResource("AccentBlue");
            UsbDetectTitle.Text = "Waiting for Android tablet over USB...";
            UsbDetectSub.Text = "Plug in your USB cable. You can also click Next to finish setup now and plug in later.";
            UsbDetectBox.Background = BrushInfoBoxBg;
            UsbDetectBox.BorderBrush = BrushInfoBoxBorder;
        }
    }

    private async Task RefreshApkStatusAsync()
    {
        var ready = _coordinator.Usb.ConnectedDevices.FirstOrDefault(d => d.IsReady);
        if (ready == null)
        {
            _lastCheckedSerial = null;
            _appConfirmedInstalled = false;
            ApkStatusTitle.Text = "No USB tablet connected right now";
            ApkStatusTitle.Foreground = (SolidColorBrush)FindResource("TextPrimary");
            ApkStatusSub.Text = "Plug in your tablet via USB to install with one click, or click 'Show APK File' to copy SecondScreen.apk manually.";
            ApkStatusBox.Background = BrushIdleBoxBg;
            ApkStatusBox.BorderBrush = (SolidColorBrush)FindResource("BorderSubtle");
            WizardInstallApkBtn.IsEnabled = false;
            WizardInstallApkBtn.Content = "Install App to Tablet";
            return;
        }

        if (_lastCheckedSerial != ready.Serial)
        {
            _lastCheckedSerial = ready.Serial;
            _appConfirmedInstalled = await _coordinator.Usb.IsAppInstalledAsync(ready.Serial);
        }

        WizardInstallApkBtn.IsEnabled = true;
        if (_appConfirmedInstalled)
        {
            ApkStatusTitle.Text = $"✓ SecondScreen app installed on {ready.DisplayName}";
            ApkStatusTitle.Foreground = BrushGreenText;
            ApkStatusSub.Text = "Your tablet is ready! Click Next to finish, or reinstall if you want to update the APK.";
            ApkStatusBox.Background = BrushOkBoxBg;
            ApkStatusBox.BorderBrush = BrushOkBoxBorder;
            WizardInstallApkBtn.Content = "Reinstall / Update APK";
        }
        else
        {
            ApkStatusTitle.Text = $"Ready to install on {ready.DisplayName}";
            ApkStatusTitle.Foreground = (SolidColorBrush)FindResource("TextPrimary");
            ApkStatusSub.Text = "Click below to automatically push and open SecondScreen.apk over USB.";
            ApkStatusBox.Background = BrushInfoBoxBg;
            ApkStatusBox.BorderBrush = BrushInfoBoxBorder;
            WizardInstallApkBtn.Content = "Install App to Tablet";
        }
    }

    private void DisplayModeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) RefreshVddStatus();
    }

    private void VddDownloadBtn_Click(object sender, RoutedEventArgs e)
    {
        DisplayManager.OpenVirtualDisplayDriverDownload();
    }

    private void VddRecheckBtn_Click(object sender, RoutedEventArgs e)
    {
        _coordinator.RefreshVirtualDriverCache();
        RefreshVddStatus();
    }

    private async void WizardInstallApkBtn_Click(object sender, RoutedEventArgs e)
    {
        var apk = UsbBridgeService.LocateBundledApk();
        if (string.IsNullOrEmpty(apk))
        {
            ApkResultNote.Text = "SecondScreen.apk was not found next to the app.";
            return;
        }

        WizardInstallApkBtn.IsEnabled = false;
        WizardInstallApkBtn.Content = "Installing...";
        ApkResultNote.Text = "Installing SecondScreen.apk over USB...";
        try
        {
            var (ok, msg) = await _coordinator.Usb.InstallApkAsync(apk);
            ApkResultNote.Text = msg;
            if (ok)
            {
                _appConfirmedInstalled = true;
                _lastCheckedSerial = null;
                await RefreshApkStatusAsync();
            }
        }
        finally
        {
            WizardInstallApkBtn.IsEnabled = true;
        }
    }

    private void WizardOpenApkFolderBtn_Click(object sender, RoutedEventArgs e)
    {
        var apk = UsbBridgeService.LocateBundledApk();
        if (!string.IsNullOrEmpty(apk) && File.Exists(apk))
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add($"/select,{Path.GetFullPath(apk)}");
            Process.Start(psi);
        }
    }

    private void BackBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_step > 0)
        {
            _step--;
            UpdateStepUi();
            _ = RefreshLiveStepStatusAsync();
        }
    }

    private async void NextBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_step < 3)
        {
            _step++;
            UpdateStepUi();
            await RefreshLiveStepStatusAsync();
            return;
        }

        // Save wizard choices and finish
        var s = _coordinator.Settings;
        if (ModeMirrorRadio.IsChecked == true)
        {
            var primary = DisplayManager.EnumerateDisplays(false).FirstOrDefault(d => d.IsPrimary);
            s.TargetDisplayDeviceName = primary?.DeviceName ?? "AUTO_VIRTUAL";
        }
        else
        {
            s.TargetDisplayDeviceName = "AUTO_VIRTUAL";
        }

        if (WizFps30.IsChecked == true) s.TargetFps = 30;
        else if (WizFps90.IsChecked == true) s.TargetFps = 90;
        else if (WizFps120.IsChecked == true) s.TargetFps = 120;
        else s.TargetFps = 60;

        if (WizQualFast.IsChecked == true) s.BitrateMbps = 10;
        else if (WizQualCrisp.IsChecked == true) s.BitrateMbps = 28;
        else s.BitrateMbps = 18;

        s.AutoConnectAndLaunch = WizAutoLaunchCheck.IsChecked == true;
        s.AutoManageVirtualDisplay = WizAutoRevertCheck.IsChecked == true;
        s.StartWithWindows = WizStartWindowsCheck.IsChecked == true;
        s.CompletedSetupWizard = true;

        _coordinator.ApplySettings();
        if (s.AutoConnectAndLaunch)
        {
            _ = _coordinator.LaunchOnConnectedTabletAsync();
        }

        DialogResult = true;
        Close();
    }

    private void SkipWizardBtn_Click(object sender, RoutedEventArgs e)
    {
        _coordinator.Settings.CompletedSetupWizard = true;
        _coordinator.Settings.Save();
        DialogResult = false;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _liveTimer.Stop();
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
