using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using SensaDS5Control.Core;
using SensaDS5Control.Platform.Windows;

namespace SensaDS5Control.App;

public partial class MainWindow : Window
{
    private readonly IPlatformServices _platform = new WindowsPlatformServices();
    private readonly DirectDualSenseClient _direct = new();
    private readonly MouseMapper _mouse = new();
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _hotplugTimer;

    private TrayIcon? _trayIcon;
    private readonly DispatcherTimer _profileTimer = new() { Interval = TimeSpan.FromMilliseconds(1500) };
    private string? _lastForegroundProc;
    private bool _circTesting;
    private readonly double[] _circMaxL = new double[16];
    private readonly double[] _circMaxR = new double[16];
    private readonly bool[] _circHitL = new bool[16];
    private readonly bool[] _circHitR = new bool[16];
    private bool _startMinimized;
    private bool _reallyClosing;

    private int _uiTelemetryPending;
    private long _lastUiTelemetryMs;
    private int _hotplugBusy;
    private bool _wasMicBtn;
    private volatile bool _syncMicButton = true;
    private bool _loadingUi = true;
    private int _activeNavIndex;

    private static readonly IBrush DotGreen = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush DotGray = new SolidColorBrush(Color.Parse("#64748B"));
    private static readonly IBrush BatLowBrush = new SolidColorBrush(Color.Parse("#F87171"));
    private static readonly IBrush BatNormalBrush = new SolidColorBrush(Color.Parse("#CBD5E1"));

    public MainWindow() : this(AppSettings.Load(), false) { }

    public MainWindow(AppSettings settings, bool startMinimized = false)
    {
        _settings = settings;
        _startMinimized = startMinimized;
        InitializeComponent();
        PopulateStaticCombos();
        ApplySettingsToUi();
        _profileTimer.Tick += (_, _) => CheckForegroundProfileAutoSwitch();
        _profileTimer.Start();
        _ = CheckLatestAppReleaseAsync();
        _loadingUi = false;

        InitializeTrayIcon();
        Program.RestoreRequested += RestoreFromTray;
        Opened += (_, _) =>
        {
            if (_startMinimized)
            {
                _startMinimized = false;
                Hide();
            }
        };

        _hotplugTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _hotplugTimer.Tick += (_, _) => _ = PollDirectControllersAsync();
        _hotplugTimer.Start();

        _direct.ConnectionChanged += OnDirectConnectionChanged;
        _direct.TelemetryReceived += OnTelemetryReceived;

        UpdateMicButtonText();
        _ = PollDirectControllersAsync();
    }

    private static string GetLocalVersionString()
    {
        var v = typeof(MainWindow).Assembly.GetName().Version;
        if (v != null && (v.Major > 0 || v.Minor > 0))
            return $"{v.Major}.{v.Minor}";
        return GitHubUpdater.AppVersion;
    }

    private void InitializeTrayIcon()
    {
        var menu = new NativeMenu();

        var openItem = new NativeMenuItem("Open SensaDS5Direct");
        openItem.Click += (_, _) => RestoreFromTray();
        menu.Items.Add(openItem);
        menu.Items.Add(new NativeMenuItemSeparator());

        var exitItem = new NativeMenuItem("Quit SensaDS5Direct");
        exitItem.Click += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            _reallyClosing = true;
            Close();
        });
        menu.Items.Add(exitItem);

        _trayIcon = new TrayIcon
        {
            Icon = Icon,
            ToolTipText = "SensaDS5Direct — DualSense USB & Bluetooth",
            Menu = menu,
            IsVisible = true
        };
        _trayIcon.Clicked += (_, _) => RestoreFromTray();

        if (Application.Current != null)
        {
            TrayIcon.SetIcons(Application.Current, new TrayIcons { _trayIcon });
        }
    }

    private void RestoreFromTray()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_reallyClosing) return;
            if (!IsVisible)
                Show();
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            Topmost = true;
            Activate();
            Topmost = false;
        }, DispatcherPriority.Send);
    }

    private void OnNavClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tagStr && int.TryParse(tagStr, out int idx))
            SelectNavPage(idx);
    }

    private void SelectNavPage(int idx)
    {
        _activeNavIndex = idx;
        Control[] pages = [Page0, Page1, Page2, Page3, Page4, Page5, Page6];
        Button[] navBtns = [NavDashBtn, NavInputBtn, NavProfilesBtn, NavTesterBtn, NavHapticsBtn, NavTriggersBtn, NavLightingBtn];
        for (int i = 0; i < pages.Length; i++)
        {
            pages[i].IsVisible = i == idx;
            if (i == idx) navBtns[i].Classes.Add("active");
            else navBtns[i].Classes.Remove("active");
        }
    }

    private void PopulateStaticCombos()
    {
        string[] triggerPresets =
        [
            "Follow Game (Auto)",
            "Off",
            "Continuous Resistance",
            "Section / Gun Breakpoint",
            "Weapon (Gun Snap)",
            "Vibration (Rapid Fire)",
            "Bow (Progressive Tension)"
        ];
        LeftTrigCombo.ItemsSource = triggerPresets;
        RightTrigCombo.ItemsSource = triggerPresets;

        GyroActivationCombo.ItemsSource = new[]
        {
            "Hold L2 to Aim",
            "Hold L1 to Aim",
            "Always Active",
        };
        ConnectionModeCombo.ItemsSource = new[]
        {
            "Auto (USB / BT)",
            "USB Wired Only",
            "PC Bluetooth Only",
        };
        RefreshProfileCombo();
        SidebarThemeCombo.ItemsSource = ThemeManager.Presets.Select(t => t.DisplayName).ToArray();
    }

    private void ApplySettingsToUi()
    {
        int themeIdx = ThemeManager.Presets.ToList()
            .FindIndex(t => string.Equals(t.Id, _settings.ThemeId, StringComparison.OrdinalIgnoreCase));
        SidebarThemeCombo.SelectedIndex = themeIdx >= 0 ? themeIdx : 0;
        ConnectionModeCombo.SelectedIndex = Math.Clamp(_settings.ConnectionMode, 0, 2);

        TouchMouseChk.IsChecked = _settings.TouchpadMouse;
        QuickTouchMouseBtn.IsChecked = _settings.TouchpadMouse;
        QuickTouchMouseBtn.Content = _settings.TouchpadMouse ? "Touchpad Mouse: ON" : "Touchpad Mouse: OFF";
        TouchSensSlider.Value = _settings.TouchpadSens;
        TouchSensLabel.Text = $"{_settings.TouchpadSens:0.0}x";

        GyroMouseChk.IsChecked = _settings.GyroMouse;
        GyroSensSlider.Value = _settings.GyroSens;
        GyroSensLabel.Text = $"{_settings.GyroSens:0.000}";
        GyroInvertYChk.IsChecked = _settings.GyroInvertY;
        GyroActivationCombo.SelectedIndex = Math.Clamp(_settings.GyroActivationMode, 0, 2);
        TouchTapChk.IsChecked = _settings.TouchpadTapToClick;
        _mouse.GyroInvertY = _settings.GyroInvertY;
        _mouse.GyroActivationMode = Math.Clamp(_settings.GyroActivationMode, 0, 2);
        _mouse.GyroOnlyOnL2 = _mouse.GyroActivationMode == 0;
        _mouse.TouchpadTapToClick = _settings.TouchpadTapToClick;
        AutoSwitchProfileChk.IsChecked = _settings.AutoSwitchProfiles;
        UpdateDashProfileSummary();

        SpeakerVolSlider.Value = _settings.SpeakerVolumePct;
        SpeakerVolLabel.Text = $"{_settings.SpeakerVolumePct}%";
        SpeakerGainSlider.Value = _settings.SpeakerGain;
        SpeakerGainLabel.Text = $"{_settings.SpeakerGain} / 7";

        LeftTrigCombo.SelectedIndex = (int)_settings.LeftTriggerKind;
        LStartSlider.Value = _settings.LeftStart;
        LEndSlider.Value = _settings.LeftEnd;
        LForceSlider.Value = _settings.LeftForce;
        LFreqSlider.Value = Math.Clamp((int)_settings.LeftFreq, 5, 60);

        RightTrigCombo.SelectedIndex = (int)_settings.RightTriggerKind;
        RStartSlider.Value = _settings.RightStart;
        REndSlider.Value = _settings.RightEnd;
        RForceSlider.Value = _settings.RightForce;
        RFreqSlider.Value = Math.Clamp((int)_settings.RightFreq, 5, 60);

        UpdateTriggerSliderLabels();

        LedRSlider.Value = _settings.LedR;
        LedGSlider.Value = _settings.LedG;
        LedBSlider.Value = _settings.LedB;
        UpdateLedPreview();

        _syncMicButton = _settings.SyncControllerMicButton;
        SyncMicBtnChk.IsChecked = _syncMicButton;

        MinToTrayChk.IsChecked = _settings.MinimizeToTray;
        StartWithWinChk.IsChecked = _platform.GetStartWithWindows();

        _mouse.TouchpadMouseEnabled = _settings.TouchpadMouse;
        _mouse.TouchpadSensitivity = _settings.TouchpadSens;
        _mouse.GyroMouseEnabled = _settings.GyroMouse;
        _mouse.GyroSensitivity = _settings.GyroSens;
    }

    private void OnThemeComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        int idx = SidebarThemeCombo.SelectedIndex;
        if (idx < 0 || idx >= ThemeManager.Presets.Count) return;
        ApplyThemeById(ThemeManager.Presets[idx].Id);
    }

    private void OnThemePresetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string id)
            ApplyThemeById(id);
    }

    private void ApplyThemeById(string id)
    {
        ThemeManager.Apply(id);
        _settings.ThemeId = id;
        _settings.Save();

        bool prev = _loadingUi;
        _loadingUi = true;
        int idx = ThemeManager.Presets.ToList()
            .FindIndex(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0) SidebarThemeCombo.SelectedIndex = idx;
        _loadingUi = prev;
    }

    private void OnAppBehaviorChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _settings.MinimizeToTray = MinToTrayChk.IsChecked == true;
        bool wantStartup = StartWithWinChk.IsChecked == true;
        _settings.StartWithWindows = wantStartup;
        _platform.SetStartWithWindows(wantStartup, startMinimized: true);
        _settings.Save();
    }

    private void OnConnectionModeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        int mode = Math.Clamp(ConnectionModeCombo.SelectedIndex, 0, 2);
        _settings.ConnectionMode = mode;
        _settings.Save();

        if (_direct.IsConnected && ((mode == 1 && _direct.IsBluetooth) || (mode == 2 && !_direct.IsBluetooth)))
            _direct.Disconnect("Switching connection mode");

        _ = PollDirectControllersAsync();
    }

    private void OnOpenBluetoothSettingsClick(object? sender, RoutedEventArgs e) => _platform.OpenBluetoothSettings();
    private void OnOpenSoundSettingsClick(object? sender, RoutedEventArgs e) => _platform.OpenSoundSettings();

    private DirectControllerProbe? PickDirectController(int mode)
    {
        var list = _platform.ProbeDirectControllers();
        if (list.Count == 0) return null;
        return mode switch
        {
            1 => list.FirstOrDefault(p => !p.IsBluetooth),
            2 => list.FirstOrDefault(p => p.IsBluetooth),
            _ => list.FirstOrDefault(p => !p.IsBluetooth) ?? list.FirstOrDefault()
        };
    }

    private async Task PollDirectControllersAsync()
    {
        if (Interlocked.CompareExchange(ref _hotplugBusy, 1, 0) != 0)
            return;

        try
        {
            int connMode = Math.Clamp(_settings.ConnectionMode, 0, 2);
            var directProbe = await Task.Run(() => PickDirectController(connMode));
            if (directProbe == null)
            {
                if (_direct.IsConnected)
                    _direct.Disconnect("Controller disconnected");
                return;
            }

            if (!_direct.IsConnected ||
                !string.Equals(_direct.ActiveDevicePath, directProbe.DevicePath, StringComparison.OrdinalIgnoreCase))
            {
                await Task.Run(() => _direct.Connect(_platform, directProbe));
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _hotplugBusy, 0);
        }
    }

    private async void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        if (_direct.IsConnected)
        {
            _direct.Disconnect("Disconnected by user");
            return;
        }

        int connMode = Math.Clamp(_settings.ConnectionMode, 0, 2);
        StatusText.Text = "Searching Controller...";
        var directProbe = await Task.Run(() => PickDirectController(connMode));
        if (directProbe != null && await Task.Run(() => _direct.Connect(_platform, directProbe)))
            return;

        StatusText.Text = "No Controller Found";
        SubStatusText.Text = connMode switch
        {
            1 => "Plug controller via USB-C cable (or switch mode to Auto / PC Bluetooth)",
            2 => "Connect controller in Windows Bluetooth settings (click BT button)",
            _ => "Plug USB-C cable or connect controller in Windows Bluetooth settings"
        };
        StatusDot.Fill = DotGray;
    }

    private void SetConnectButton(bool connected)
    {
        ConnectBtn.Classes.Remove("danger");
        ConnectBtn.Classes.Remove("accent");
        ConnectBtn.Content = connected ? "Disconnect" : "Connect";
        ConnectBtn.Classes.Add(connected ? "danger" : "accent");
    }

    private void PushSavedProfileToDirect()
    {
        _direct.SetSpeakerVolume(_settings.SpeakerVolumePct);
        _direct.SetSpeakerGain(_settings.SpeakerGain);
        _direct.SetMicLed(_settings.MicLedMode);
        if (_settings.LedOverride) _direct.SetLed(_settings.LedR, _settings.LedG, _settings.LedB);
        else _direct.SetLedAuto();
        _direct.SetTrigger("l", _settings.LeftTriggerKind, _settings.LeftStart, _settings.LeftEnd, _settings.LeftForce, _settings.LeftFreq);
        _direct.SetTrigger("r", _settings.RightTriggerKind, _settings.RightStart, _settings.RightEnd, _settings.RightForce, _settings.RightFreq);
    }

    private void OnDirectConnectionChanged(bool connected, string? deviceOrReason)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (connected)
            {
                string modeLabel = _direct.IsBluetooth ? "PC Bluetooth" : "USB Wired";
                SetConnectButton(connected: true);
                StatusDot.Fill = DotGreen;
                StatusText.Text = $"Connected ({modeLabel})";
                SubStatusText.Text = deviceOrReason ?? modeLabel;
                PortBadgeTxt.Text = modeLabel;
                HeroModePill.Text = modeLabel;
                TesterLayoutBadge.Text = $"Direct • {modeLabel}";
                AppliedStatusBadgeTxt.Text = $"Active Link: {deviceOrReason ?? modeLabel} — settings apply immediately.";
                PushSavedProfileToDirect();
            }
            else
            {
                _mouse.ReleaseAllButtons(_platform);
                SetConnectButton(connected: false);
                StatusDot.Fill = DotGray;
                StatusText.Text = "Disconnected";
                SubStatusText.Text = string.IsNullOrEmpty(deviceOrReason)
                    ? "Plug USB-C cable or connect controller via PC Bluetooth..."
                    : deviceOrReason;
                PortBadgeTxt.Text = "Link: Offline";
                BatteryBadgeTxt.Text = "Bat: --";
                BatteryBadgeTxt.Foreground = BatNormalBrush;
                HeroModePill.Text = "Direct: Offline";
                TesterLayoutBadge.Text = "Direct • Offline";
                DashLinkInfo.Text = "Link: Disconnected";
                DashBatteryInfo.Text = "Battery: --";
                DashReportMode.Text = "Input Mode: --";
                TesterRateTxt.Text = "Link Rate: -- Hz";
                if (_trayIcon != null) _trayIcon.ToolTipText = "SensaDS5Direct — Offline";
                ResetTelemetryMeters();
                DashControllerDiagram.ResetDisconnected();
                TesterControllerDiagram.ResetDisconnected();
            }
        });
    }

    private void ResetTelemetryMeters()
    {
        L2Bar.Value = 0;
        R2Bar.Value = 0;
        ButtonsActiveTxt.Text = "Pressed: (none)";
    }

    private void OnTelemetryReceived(TelemetrySample s)
    {
        if (s.BtControllerReady)
            _mouse.Process(s, _platform);
        else
            _mouse.ReleaseAllButtons(_platform);

        bool micPressedEdge = s.BtControllerReady && _syncMicButton && s.MicMuteBtn && !_wasMicBtn;
        _wasMicBtn = s.BtControllerReady && s.MicMuteBtn;

        long nowMs = Environment.TickCount64;
        if (!micPressedEdge && nowMs - Volatile.Read(ref _lastUiTelemetryMs) < 33)
            return;

        if (!micPressedEdge)
        {
            if (Interlocked.Exchange(ref _uiTelemetryPending, 1) != 0)
                return;
        }
        else
        {
            Interlocked.Exchange(ref _uiTelemetryPending, 1);
        }

        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                Volatile.Write(ref _lastUiTelemetryMs, Environment.TickCount64);
                if (!_direct.IsConnected) return;

                if (micPressedEdge)
                {
                    bool nextMute = !_platform.GetSystemMicMuted();
                    _platform.SetSystemMicMuted(nextMute);
                    _settings.MicLedMode = (byte)(nextMute ? 1 : 0);
                    _settings.Save();
                    _direct.SetMicLed(_settings.MicLedMode);
                    UpdateMicButtonText();
                }

                string modeLabel = _direct.IsBluetooth ? "PC Bluetooth" : "USB Wired";
                string chgTag = s.ChargingState != 0 ? " ⚡" : "";
                bool lowBat = s.FullMode0x31 && s.ChargingState == 0 && s.BatteryPct <= 10;

                StatusDot.Fill = DotGreen;
                StatusText.Text = $"Connected ({modeLabel})";
                PortBadgeTxt.Text = modeLabel;
                BatteryBadgeTxt.Text = s.FullMode0x31 ? (lowBat ? $"Bat: {s.BatteryPct}% LOW!" : $"Bat: {s.BatteryPct}%{chgTag}") : "Short 0x01";
                BatteryBadgeTxt.Foreground = lowBat ? BatLowBrush : BatNormalBrush;
                if (_trayIcon != null)
                {
                    _trayIcon.ToolTipText = s.FullMode0x31
                        ? $"SensaDS5Direct — {modeLabel} • Bat {s.BatteryPct}%{(lowBat ? " (LOW!)" : chgTag)}"
                        : $"SensaDS5Direct — {modeLabel} • Short Mode";
                }
                DashLinkInfo.Text = $"Link: {modeLabel} ({s.BtRxHz} Hz)";
                DashBatteryInfo.Text = s.FullMode0x31
                    ? $"Battery: {s.BatteryPct}%{chgTag} (charging={s.ChargingState})"
                    : "Battery: (waiting for 0x31 full mode)";
                DashReportMode.Text = s.FullMode0x31
                    ? "Input Mode: Full 0x31 HID (Gyro + Touchpad active)"
                    : "Input Mode: Short 0x01 (Unlocking 0x31...)";
                SubStatusText.Text = $"{_direct.ActiveDeviceName ?? modeLabel} | {s.BtRxHz} Hz";

                DashControllerDiagram.UpdateTelemetry(s, _settings.LedR, _settings.LedG, _settings.LedB, _settings.LedOverride);
                if (_activeNavIndex == 3)
                {
                    UpdateTesterPage(s);
                    TesterRateTxt.Text = $"Link Rate: {modeLabel} {s.BtRxHz} Hz";
                }
            }
            finally
            {
                Interlocked.Exchange(ref _uiTelemetryPending, 0);
            }
        }, DispatcherPriority.Background);
    }

    private void UpdateTesterPage(TelemetrySample s)
    {
        TesterControllerDiagram.UpdateTelemetry(s, _settings.LedR, _settings.LedG, _settings.LedB, _settings.LedOverride);

        Canvas.SetLeft(LeftStickDot, (s.Lx / 255.0) * 92 + 3);
        Canvas.SetTop(LeftStickDot, (s.Ly / 255.0) * 92 + 3);
        LeftStickTxt.Text = $"{s.Lx}, {s.Ly}";

        Canvas.SetLeft(RightStickDot, (s.Rx / 255.0) * 92 + 3);
        Canvas.SetTop(RightStickDot, (s.Ry / 255.0) * 92 + 3);
        RightStickTxt.Text = $"{s.Rx}, {s.Ry}";

        L2Bar.Value = s.L2;
        R2Bar.Value = s.R2;

        var pressed = new List<string>(14);
        if (s.Cross) pressed.Add("Cross");
        if (s.Circle) pressed.Add("Circle");
        if (s.Square) pressed.Add("Square");
        if (s.Triangle) pressed.Add("Triangle");
        if (s.L1) pressed.Add("L1");
        if (s.R1) pressed.Add("R1");
        if (s.L3) pressed.Add("L3");
        if (s.R3) pressed.Add("R3");
        if (s.Create) pressed.Add("Create");
        if (s.Options) pressed.Add("Options");
        if (s.Ps) pressed.Add("PS");
        if (s.TouchpadClick) pressed.Add("TP-Click");
        if (s.MicMuteBtn) pressed.Add("Mic");
        if (s.DPad != 8) pressed.Add($"DPad({s.DPad})");

        ButtonsActiveTxt.Text = pressed.Count > 0 ? "Pressed: " + string.Join(", ", pressed) : "Pressed: (none)";
        RawBytesTxt.Text = $"Raw Btn Bytes: {s.Btn0:X2} {s.Btn1:X2} {s.Btn2:X2} {s.Btn3:X2}";
        GyroTxt.Text = $"Gyro  (X,Y,Z): {s.GyroX,6}, {s.GyroY,6}, {s.GyroZ,6}";
        AccelTxt.Text = $"Accel (X,Y,Z): {s.AccelX,6}, {s.AccelY,6}, {s.AccelZ,6}";
        RecordCircularitySample(s);

        Touch0Dot.IsVisible = s.Touch0Down;
        if (s.Touch0Down)
        {
            Canvas.SetLeft(Touch0Dot, Math.Clamp(s.Touch0X / 1920.0 * 194, 0, 194));
            Canvas.SetTop(Touch0Dot, Math.Clamp(s.Touch0Y / 1080.0 * 94, 0, 94));
        }
        Touch1Dot.IsVisible = s.Touch1Down;
        if (s.Touch1Down)
        {
            Canvas.SetLeft(Touch1Dot, Math.Clamp(s.Touch1X / 1920.0 * 194, 0, 194));
            Canvas.SetTop(Touch1Dot, Math.Clamp(s.Touch1Y / 1080.0 * 94, 0, 94));
        }
        TouchTxt.Text = $"Touch 0: {(s.Touch0Down ? $"{s.Touch0X},{s.Touch0Y}" : "--")} | Touch 1: {(s.Touch1Down ? $"{s.Touch1X},{s.Touch1Y}" : "--")}";
    }

    private void OnQuickTouchMouseClick(object? sender, RoutedEventArgs e)
    {
        bool on = QuickTouchMouseBtn.IsChecked == true;
        TouchMouseChk.IsChecked = on;
        QuickTouchMouseBtn.Content = on ? "Touchpad Mouse: ON" : "Touchpad Mouse: OFF";
        _mouse.TouchpadMouseEnabled = on;
        _settings.TouchpadMouse = on;
        _settings.Save();
    }

    private void OnMouseSettingsChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        bool tm = TouchMouseChk.IsChecked == true;
        QuickTouchMouseBtn.IsChecked = tm;
        QuickTouchMouseBtn.Content = tm ? "Touchpad Mouse: ON" : "Touchpad Mouse: OFF";
        _mouse.TouchpadMouseEnabled = tm;
        _mouse.TouchpadSensitivity = TouchSensSlider.Value;
        TouchSensLabel.Text = $"{TouchSensSlider.Value:0.0}x";

        _mouse.GyroMouseEnabled = GyroMouseChk.IsChecked == true;
        _mouse.GyroActivationMode = Math.Clamp(GyroActivationCombo.SelectedIndex, 0, 2);
        _mouse.GyroOnlyOnL2 = _mouse.GyroActivationMode == 0;
        _mouse.GyroInvertY = GyroInvertYChk.IsChecked == true;
        _mouse.TouchpadTapToClick = TouchTapChk.IsChecked == true;
        _settings.GyroActivationMode = _mouse.GyroActivationMode;
        _settings.GyroOnlyOnL2 = _mouse.GyroOnlyOnL2;
        _settings.GyroInvertY = _mouse.GyroInvertY;
        _settings.TouchpadTapToClick = _mouse.TouchpadTapToClick;
        _mouse.GyroSensitivity = GyroSensSlider.Value;
        GyroSensLabel.Text = $"{GyroSensSlider.Value:0.000}";

        _settings.TouchpadMouse = tm;
        _settings.TouchpadSens = TouchSensSlider.Value;
        _settings.GyroMouse = _mouse.GyroMouseEnabled;
        _settings.GyroSens = GyroSensSlider.Value;
        _settings.Save();
    }

    private void OnGyroActivationChanged(object? sender, SelectionChangedEventArgs e) => OnMouseSettingsChanged(sender, e);
    private void OnCalibrateGyroClick(object? sender, RoutedEventArgs e) => _mouse.StartGyroCalibration();

    private void OnToggleMicMuteClick(object? sender, RoutedEventArgs e)
    {
        bool muted = !_platform.GetSystemMicMuted();
        _platform.SetSystemMicMuted(muted);
        _settings.MicLedMode = (byte)(muted ? 1 : 0);
        _settings.Save();
        _direct.SetMicLed(_settings.MicLedMode);
        UpdateMicButtonText();
    }

    private void OnSyncMicChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _syncMicButton = SyncMicBtnChk.IsChecked == true;
        _settings.SyncControllerMicButton = _syncMicButton;
        _settings.Save();
    }

    private void UpdateMicButtonText()
    {
        bool m = _platform.GetSystemMicMuted();
        QuickMicMuteBtn.Content = m ? "Mic: MUTED" : "Mic: Unmuted";
        MicMuteTabBtn.Content = m ? "Windows Mic: MUTED (Click to Unmute)" : "Windows Mic: Unmuted (Click to Mute)";
    }

    private void OnMicLedOffClick(object? s, RoutedEventArgs e) => SetMicLed(0);
    private void OnMicLedSolidClick(object? s, RoutedEventArgs e) => SetMicLed(1);
    private void OnMicLedPulseClick(object? s, RoutedEventArgs e) => SetMicLed(2);

    private void SetMicLed(byte mode)
    {
        _settings.MicLedMode = mode;
        _settings.Save();
        _direct.SetMicLed(mode);
        AppliedStatusBadgeTxt.Text = $"Mic LED applied ({mode}).";
    }

    private void OnSpeakerVolChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loadingUi) return;
        int val = Math.Clamp((int)Math.Round(SpeakerVolSlider.Value), 0, 100);
        SpeakerVolLabel.Text = $"{val}%";
        _settings.SpeakerVolumePct = val;
        _settings.Save();
        _direct.SetSpeakerVolume(val);
    }

    private void OnSpeakerGainChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loadingUi) return;
        int val = Math.Clamp((int)Math.Round(SpeakerGainSlider.Value), 1, 7);
        SpeakerGainLabel.Text = $"{val} / 7";
        _settings.SpeakerGain = val;
        _settings.Save();
        _direct.SetSpeakerGain(val);
    }

    private void OnJumpInputClick(object? sender, RoutedEventArgs e) => SelectNavPage(1);
    private void OnJumpProfilesClick(object? sender, RoutedEventArgs e) => SelectNavPage(2);
    private void OnJumpTesterClick(object? sender, RoutedEventArgs e) => SelectNavPage(3);

    private void UpdateDashProfileSummary()
    {
        var prof = string.IsNullOrWhiteSpace(_settings.ActiveProfileName) ? "Default" : _settings.ActiveProfileName;
        DashProfileSummaryTxt.Text = $"Profile: {prof} • Auto-Switch {(_settings.AutoSwitchProfiles ? "ON" : "OFF")}";
    }

    private void RefreshProfileCombo()
    {
        _settings.Profiles ??= [];
        bool prev = _loadingUi;
        _loadingUi = true;
        var items = new List<string> { "(Custom / Unlinked)" };
        foreach (var p in _settings.Profiles) items.Add(p.Name);
        ProfileCombo.ItemsSource = items;
        int sel = 0;
        if (!string.IsNullOrWhiteSpace(_settings.ActiveProfileName))
        {
            int idx = _settings.Profiles.FindIndex(p => string.Equals(p.Name, _settings.ActiveProfileName, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) sel = idx + 1;
        }
        ProfileCombo.SelectedIndex = sel;
        if (sel > 0)
        {
            var prof = _settings.Profiles[sel - 1];
            ProfileNameBox.Text = prof.Name;
            ProfileExeBox.Text = prof.ExeName;
        }
        _loadingUi = prev;
        UpdateDashProfileSummary();
    }

    private void ApplySelectedProfile(ControllerProfile profile)
    {
        profile.ApplyTo(_settings);
        _settings.Save();
        ApplySettingsToUi();
        if (_direct.IsConnected)
        {
            PushSavedProfileToDirect();
            AppliedStatusBadgeTxt.Text = $"Active Profile '{profile.Name}' applied.";
        }
    }

    private void OnProfileSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        _settings.Profiles ??= [];
        int idx = ProfileCombo.SelectedIndex - 1;
        if (idx >= 0 && idx < _settings.Profiles.Count)
        {
            var prof = _settings.Profiles[idx];
            ProfileNameBox.Text = prof.Name;
            ProfileExeBox.Text = prof.ExeName;
            ApplySelectedProfile(prof);
        }
    }

    private void OnSaveProfileClick(object? sender, RoutedEventArgs e)
    {
        _settings.Profiles ??= [];
        string name = (ProfileNameBox.Text ?? "").Trim();
        if (string.IsNullOrEmpty(name))
            name = $"Profile {_settings.Profiles.Count + 1}";
        string exe = (ProfileExeBox.Text ?? "").Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase);

        var captured = ControllerProfile.CaptureFrom(name, exe, _settings);
        int existing = _settings.Profiles.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) _settings.Profiles[existing] = captured;
        else _settings.Profiles.Add(captured);

        _settings.ActiveProfileName = name;
        _settings.Save();
        RefreshProfileCombo();
    }

    private void OnDeleteProfileClick(object? sender, RoutedEventArgs e)
    {
        _settings.Profiles ??= [];
        int idx = ProfileCombo.SelectedIndex - 1;
        if (idx >= 0 && idx < _settings.Profiles.Count)
        {
            _settings.Profiles.RemoveAt(idx);
            _settings.ActiveProfileName = "Default";
            ProfileNameBox.Text = "";
            ProfileExeBox.Text = "";
            _settings.Save();
            RefreshProfileCombo();
        }
    }

    private void OnAutoSwitchProfileChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _settings.AutoSwitchProfiles = AutoSwitchProfileChk.IsChecked == true;
        _settings.Save();
        UpdateDashProfileSummary();
    }

    private void CheckForegroundProfileAutoSwitch()
    {
        if (!_settings.AutoSwitchProfiles || _loadingUi) return;
        _settings.Profiles ??= [];
        if (_settings.Profiles.Count == 0) return;

        string? proc = _platform.GetForegroundProcessName();
        if (string.IsNullOrWhiteSpace(proc) ||
            string.Equals(proc, "SensaDS5Direct", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(proc, _lastForegroundProc, StringComparison.OrdinalIgnoreCase))
            return;

        _lastForegroundProc = proc;
        var match = _settings.Profiles.FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(p.ExeName) &&
            string.Equals(p.ExeName.Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase), proc, StringComparison.OrdinalIgnoreCase));

        if (match != null && !string.Equals(_settings.ActiveProfileName, match.Name, StringComparison.OrdinalIgnoreCase))
        {
            ApplySelectedProfile(match);
            RefreshProfileCombo();
        }
    }

    private void OnCircTestToggleClick(object? sender, RoutedEventArgs e)
    {
        _circTesting = !_circTesting;
        BtnCircStart.Content = _circTesting ? "Stop Test" : "Start Test";
        if (_circTesting && !CircLResultTxt.Text.Contains("/16", StringComparison.Ordinal))
            ResetCircularityBuffers();
    }

    private void OnCircResetClick(object? sender, RoutedEventArgs e) => ResetCircularityBuffers();

    private void ResetCircularityBuffers()
    {
        Array.Clear(_circMaxL);
        Array.Clear(_circMaxR);
        Array.Clear(_circHitL);
        Array.Clear(_circHitR);
        CircLResultTxt.Text = "Left Stick Avg Error: -- (0/16 sectors)";
        CircRResultTxt.Text = "Right Stick Avg Error: -- (0/16 sectors)";
    }

    private void RecordCircularitySample(TelemetrySample s)
    {
        if (!_circTesting) return;
        UpdateCircularityAxis(s.Lx, s.Ly, _circMaxL, _circHitL, "Left", CircLResultTxt);
        UpdateCircularityAxis(s.Rx, s.Ry, _circMaxR, _circHitR, "Right", CircRResultTxt);
    }

    private static void UpdateCircularityAxis(byte rawX, byte rawY, double[] maxR, bool[] hit, string label, TextBlock txt)
    {
        double nx = (rawX - 127.5) / 127.5;
        double ny = (rawY - 127.5) / 127.5;
        double r = Math.Sqrt(nx * nx + ny * ny);
        if (r >= 0.65)
        {
            double ang = Math.Atan2(ny, nx);
            if (ang < 0) ang += Math.PI * 2.0;
            int sec = Math.Clamp((int)(ang / (Math.PI * 2.0) * 16.0), 0, 15);
            hit[sec] = true;
            if (r > maxR[sec]) maxR[sec] = r;
        }
        int hits = 0;
        double sumErr = 0;
        for (int i = 0; i < 16; i++)
        {
            if (hit[i])
            {
                hits++;
                sumErr += Math.Abs(maxR[i] - 1.0) * 100.0;
            }
        }
        txt.Text = hits > 0
            ? $"{label} Stick Avg Error: {(sumErr / hits):0.0}% ({hits}/16 sectors)"
            : $"{label} Stick Avg Error: -- (0/16 sectors)";
    }

    private async Task CheckLatestAppReleaseAsync()
    {
        string localStr = GetLocalVersionString();
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(6) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SensaDS5Direct");
            using var resp = await http.GetAsync("https://api.github.com/repos/Yamerooo-hd/SensaDS5Direct/releases/latest");
            if (!resp.IsSuccessStatusCode)
            {
                await Dispatcher.UIThread.InvokeAsync(() => AppReleaseBadgeTxt.Text = $"v{localStr} • Ready");
                return;
            }
            var json = await resp.Content.ReadAsStringAsync();
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tag_name", out var tagEl)) return;
            var tag = (tagEl.GetString() ?? "").Trim();
            var remoteStr = tag.TrimStart('v', 'V');
            bool newer = Version.TryParse(remoteStr, out var rv) && Version.TryParse(localStr, out var lv) && rv > lv;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                AppReleaseBadgeTxt.Text = newer ? $"Update {tag} Available" : $"v{localStr} • Latest";
                AppReleaseBadgeTxt.Foreground = newer ? Brush.Parse("#F59E0B") : Brush.Parse("#38BDF8");
            });
        }
        catch
        {
            await Dispatcher.UIThread.InvokeAsync(() => AppReleaseBadgeTxt.Text = $"v{localStr}");
        }
    }

    private async void OnUpdateFromReleaseClick(object? sender, RoutedEventArgs e)
    {
        BtnUpdateLatestRelease.IsEnabled = false;
        UpdaterStatusTxt.Text = "Checking latest GitHub release...";
        try
        {
            var (exeBytes, tagName, errorHint) = await GitHubUpdater.DownloadLatestReleaseExeBytesAsync(CancellationToken.None);
            if (exeBytes == null)
            {
                UpdaterStatusTxt.Text = errorHint ?? "No release build available yet.";
                return;
            }
            var currentExe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(currentExe) || !currentExe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                UpdaterStatusTxt.Text = $"Latest release {tagName} ready — self-update applies to packaged SensaDS5Direct.exe.";
                return;
            }
            UpdaterStatusTxt.Text = $"Installing release {tagName}...";
            var staged = Path.Combine(Path.GetTempPath(), "SensaDS5Direct.exe.new");
            await File.WriteAllBytesAsync(staged, exeBytes);
            var bat = Path.Combine(Path.GetTempPath(), "sensads5direct_update.cmd");
            await File.WriteAllTextAsync(bat, $"@echo off\r\nping -n 2 127.0.0.1 >nul\r\nmove /y \"{staged}\" \"{currentExe}\"\r\nstart \"\" \"{currentExe}\"\r\n");
            bool needsAdmin = currentExe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c \"{bat}\"")
            {
                CreateNoWindow = !needsAdmin,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                UseShellExecute = needsAdmin,
                Verb = needsAdmin ? "runas" : ""
            });
            _reallyClosing = true;
            Close();
        }
        catch (Exception ex)
        {
            UpdaterStatusTxt.Text = $"Release update failed: {ex.Message}";
        }
        finally
        {
            BtnUpdateLatestRelease.IsEnabled = true;
        }
    }

    private void OnTestQuickPulseClick(object? s, RoutedEventArgs e) => _direct.TriggerTestPulse(180, 180, 220);
    private void OnTestMediumBuzzClick(object? s, RoutedEventArgs e) => _direct.TriggerTestPulse(140, 140, 650);
    private void OnTestHeavyThumpClick(object? s, RoutedEventArgs e) => _direct.TriggerTestPulse(220, 220, 500);
    private void OnTestRumbleLeftClick(object? s, RoutedEventArgs e) => _direct.TriggerTestPulse(0, 180, 400);
    private void OnTestRumbleRightClick(object? s, RoutedEventArgs e) => _direct.TriggerTestPulse(180, 0, 400);
    private void OnTestImpulseTriggersClick(object? s, RoutedEventArgs e) => _direct.TriggerImpulseTest(85, 650);

    private void OnTriggerSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loadingUi) return;
        UpdateTriggerSliderLabels();
    }

    private void UpdateTriggerSliderLabels()
    {
        LStartValTxt.Text = $"{(int)Math.Round(LStartSlider.Value)}";
        LEndValTxt.Text = $"{(int)Math.Round(LEndSlider.Value)}";
        LForceValTxt.Text = $"{(int)Math.Round(LForceSlider.Value)}";
        LFreqValTxt.Text = $"{(int)Math.Round(LFreqSlider.Value)} Hz";

        RStartValTxt.Text = $"{(int)Math.Round(RStartSlider.Value)}";
        REndValTxt.Text = $"{(int)Math.Round(REndSlider.Value)}";
        RForceValTxt.Text = $"{(int)Math.Round(RForceSlider.Value)}";
        RFreqValTxt.Text = $"{(int)Math.Round(RFreqSlider.Value)} Hz";
    }

    private void OnApplyLeftTriggerClick(object? s, RoutedEventArgs e)
    {
        _settings.LeftTriggerKind = (TriggerPresetKind)Math.Max(0, LeftTrigCombo.SelectedIndex);
        _settings.LeftStart = (byte)LStartSlider.Value;
        _settings.LeftEnd = (byte)LEndSlider.Value;
        _settings.LeftForce = (byte)LForceSlider.Value;
        _settings.LeftFreq = (byte)LFreqSlider.Value;
        _settings.Save();
        _direct.SetTrigger("l", _settings.LeftTriggerKind, _settings.LeftStart, _settings.LeftEnd, _settings.LeftForce, _settings.LeftFreq);
        AppliedStatusBadgeTxt.Text = "Applied L2 adaptive trigger preset.";
    }

    private void OnAutoLeftTriggerClick(object? s, RoutedEventArgs e)
    {
        LeftTrigCombo.SelectedIndex = 0;
        OnApplyLeftTriggerClick(s, e);
    }

    private void OnApplyRightTriggerClick(object? s, RoutedEventArgs e)
    {
        _settings.RightTriggerKind = (TriggerPresetKind)Math.Max(0, RightTrigCombo.SelectedIndex);
        _settings.RightStart = (byte)RStartSlider.Value;
        _settings.RightEnd = (byte)REndSlider.Value;
        _settings.RightForce = (byte)RForceSlider.Value;
        _settings.RightFreq = (byte)RFreqSlider.Value;
        _settings.Save();
        _direct.SetTrigger("r", _settings.RightTriggerKind, _settings.RightStart, _settings.RightEnd, _settings.RightForce, _settings.RightFreq);
        AppliedStatusBadgeTxt.Text = "Applied R2 adaptive trigger preset.";
    }

    private void OnAutoRightTriggerClick(object? s, RoutedEventArgs e)
    {
        RightTrigCombo.SelectedIndex = 0;
        OnApplyRightTriggerClick(s, e);
    }

    private void OnLedSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loadingUi) return;
        UpdateLedPreview();
    }

    private void UpdateLedPreview()
    {
        byte r = (byte)LedRSlider.Value, g = (byte)LedGSlider.Value, b = (byte)LedBSlider.Value;
        LedPreviewBox.Background = new SolidColorBrush(Color.FromRgb(r, g, b));
        LedHexTxt.Text = $"#{r:X2}{g:X2}{b:X2}";
    }

    private void ApplyLed(byte r, byte g, byte b)
    {
        LedRSlider.Value = r; LedGSlider.Value = g; LedBSlider.Value = b;
        UpdateLedPreview();
        _settings.LedOverride = true;
        _settings.LedR = r; _settings.LedG = g; _settings.LedB = b;
        _settings.Save();
        _direct.SetLed(r, g, b);
        AppliedStatusBadgeTxt.Text = $"Applied Lightbar RGB #{r:X2}{g:X2}{b:X2}.";
    }

    private void OnApplyLedClick(object? s, RoutedEventArgs e) => ApplyLed((byte)LedRSlider.Value, (byte)LedGSlider.Value, (byte)LedBSlider.Value);
    private void OnAutoLedClick(object? s, RoutedEventArgs e)
    {
        _settings.LedOverride = false;
        _settings.Save();
        _direct.SetLedAuto();
        AppliedStatusBadgeTxt.Text = "Lightbar reset to Follow Game (Auto).";
    }
    private void OnPresetPsBlueClick(object? s, RoutedEventArgs e) => ApplyLed(0, 67, 220);
    private void OnPresetCyanClick(object? s, RoutedEventArgs e) => ApplyLed(0, 180, 255);
    private void OnPresetRedClick(object? s, RoutedEventArgs e) => ApplyLed(255, 20, 20);
    private void OnPresetGreenClick(object? s, RoutedEventArgs e) => ApplyLed(0, 255, 60);
    private void OnPresetPurpleClick(object? s, RoutedEventArgs e) => ApplyLed(170, 0, 255);
    private void OnPresetAmberClick(object? s, RoutedEventArgs e) => ApplyLed(255, 165, 0);

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_reallyClosing && _settings.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        Program.RestoreRequested -= RestoreFromTray;
        if (_trayIcon != null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
        }
        _hotplugTimer.Stop();
        _profileTimer.Stop();
        _mouse.ReleaseAllButtons(_platform);
        _direct.Dispose();
        base.OnClosed(e);
    }
}
