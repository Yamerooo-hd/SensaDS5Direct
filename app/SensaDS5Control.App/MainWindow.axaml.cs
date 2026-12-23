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
    private readonly IVirtualXboxService _xbox;
    private readonly IAudioHapticsService _audioHaptics;
    private readonly MouseMapper _mouse = new();
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _hotplugTimer;
    private readonly DispatcherTimer _gameWatchTimer;

    private TrayIcon? _trayIcon;
    private string? _lastForegroundProc;
    private uint _lastObservedPid;
    private int _samePidScanCount;
    private long _lastSamePidScanMs;
    private GameDetectionResult? _lastGameDetection;
    private uint _activeGamePid;
    private GameDetectionResult? _activeGameResult;
    private bool _triedExclusiveThisSession;
    private ModeSwitchToastWindow? _toastOverlay;
    private bool? _lastToastXbox;
    private string? _lastToastGame;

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
    private int _gameWatchBusy;
    private bool _wasMicBtn;
    private volatile bool _syncMicButton = true;
    private bool _loadingUi = true;
    private int _activeNavIndex;
    private volatile bool _wantXboxOutput;
    private long _lastAudioBarUiMs;
    private volatile XboxStickTuning _stickTuning = new(4, 0, 0, 0);
    private VirtualDriverStatus _driverStatus = new(false, false, false, null);
    private long _xboxStopHoldUntilMs;
    private long _directOfflineSinceMs;
    private bool _userDisconnected;
    private long _lastLiveStatusDumpMs;
    private int _disconnectCount;

    private static readonly IBrush DotGreen = new SolidColorBrush(Color.Parse("#22C55E"));
    private static readonly IBrush DotGray = new SolidColorBrush(Color.Parse("#64748B"));
    private static readonly IBrush BatLowBrush = new SolidColorBrush(Color.Parse("#F87171"));
    private static readonly IBrush BatNormalBrush = new SolidColorBrush(Color.Parse("#CBD5E1"));

    public MainWindow() : this(AppSettings.Load(), false) { }

    public MainWindow(AppSettings settings, bool startMinimized = false)
    {
        _settings = settings;
        _startMinimized = startMinimized;
        _xbox = _platform.CreateVirtualXboxService();
        _xbox.RumbleChanged += OnXboxRumbleChanged;
        _audioHaptics = _platform.CreateAudioHapticsService();
        _audioHaptics.HapticBlockReady += OnAudioHapticBlockReady;

        InitializeComponent();
        PopulateStaticCombos();
        ApplySettingsToUi();
        _ = RefreshDriverStatusAsync();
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

        _gameWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _gameWatchTimer.Tick += (_, _) => _ = PollForegroundGameAsync();
        _gameWatchTimer.Start();

        _direct.ConnectionChanged += OnDirectConnectionChanged;
        _direct.TelemetryReceived += OnTelemetryReceived;

        _driverStatus = _xbox.ProbeDrivers();
        UpdateMicButtonText();
        UpdateOutputModeUi();
        _ = PollDirectControllersAsync();
        _ = ApplyEffectiveOutputModeAsync();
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

        var modeDs5Item = new NativeMenuItem("Force DualSense Mode");
        modeDs5Item.Click += (_, _) => Dispatcher.UIThread.Post(() => SetGlobalOutputMode(1));
        menu.Items.Add(modeDs5Item);

        var modeXboxItem = new NativeMenuItem("Force Xbox 360 Mode");
        modeXboxItem.Click += (_, _) => Dispatcher.UIThread.Post(() => SetGlobalOutputMode(2));
        menu.Items.Add(modeXboxItem);

        var modeAutoItem = new NativeMenuItem("Auto-Switch per Game");
        modeAutoItem.Click += (_, _) => Dispatcher.UIThread.Post(() => SetGlobalOutputMode(0));
        menu.Items.Add(modeAutoItem);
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
            ToolTipText = "SensaDS5Direct — DualSense + Virtual Xbox",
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

        ImpulseModeCombo.ItemsSource = new[]
        {
            "Off (Normal Triggers)",
            "Always (On Any Rumble)",
            "Only While Trigger Pulled"
        };

        AudioHapticsModeCombo.ItemsSource = new[]
        {
            "Off (Game Rumble & Triggers Only)",
            "Games Only (0x36 HD Audio Haptics)",
            "All PC Audio (0x36 HD Audio Haptics)"
        };

        GyroActivationCombo.ItemsSource = new[]
        {
            "Hold L2 to Aim",
            "Hold L1 to Aim",
            "Always Active",
        };
        StickCurveCombo.ItemsSource = new[]
        {
            "Linear (Standard 1:1)",
            "Precision (Fine Center)",
            "Aggressive (Fast Ramp)",
        };
        ConnectionModeCombo.ItemsSource = new[]
        {
            "Auto (USB / BT)",
            "USB Wired Only",
            "PC Bluetooth Only",
        };
        SidebarOutputModeCombo.ItemsSource = new[]
        {
            "Output: Auto (Per Game)",
            "Output: DualSense",
            "Output: Xbox 360",
        };
        ProfileOutputModeCombo.ItemsSource = new[]
        {
            "Output Override: Auto (Detect)",
            "Output Override: Force DualSense",
            "Output Override: Force Xbox 360",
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
        SidebarOutputModeCombo.SelectedIndex = Math.Clamp(_settings.OutputMode, 0, 2);

        StickDeadzoneSlider.Value = Math.Clamp(_settings.StickDeadzonePct, 0, 25);
        StickDeadzoneLabel.Text = $"{Math.Clamp(_settings.StickDeadzonePct, 0, 25)}%";
        StickCurveCombo.SelectedIndex = Math.Clamp(_settings.StickCurve, 0, 2);
        UpdateStickCurveDescription(_settings.StickCurve);
        StickOuterDzSlider.Value = Math.Clamp(_settings.StickOuterDzPct, 0, 15);
        StickOuterDzLabel.Text = $"{Math.Clamp(_settings.StickOuterDzPct, 0, 15)}%";
        StickAntiDzSlider.Value = Math.Clamp(_settings.StickAntiDzPct, 0, 20);
        StickAntiDzLabel.Text = $"{Math.Clamp(_settings.StickAntiDzPct, 0, 20)}%";
        RefreshStickTuningSnapshot();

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

        int ahMode = Math.Clamp(_settings.SoundHapticsMode, 0, 2);
        int ahGain = Math.Clamp(_settings.AudioHapticsGainPct, 20, 250);
        AudioHapticsModeCombo.SelectedIndex = ahMode;
        AudioHapticsGainSlider.Value = ahGain;
        AudioHapticsGainLabel.Text = $"{ahGain}%";
        _direct.SetAudioHapticsMode(ahMode);
        _audioHaptics.SetConfig(ahMode != 0, ahGain);

        ImpulseModeCombo.SelectedIndex = Math.Clamp(_settings.ImpulseTriggerMode, 0, 2);
        ImpulseStrengthSlider.Value = Math.Clamp(_settings.ImpulseTriggerStrengthPct, 0, 100);
        ImpulseStrengthLabel.Text = $"{Math.Clamp(_settings.ImpulseTriggerStrengthPct, 0, 100)}%";
        _direct.SetImpulseConfig(_settings.ImpulseTriggerMode, _settings.ImpulseTriggerStrengthPct);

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

    private async Task RefreshDriverStatusAsync()
    {
        var st = await Task.Run(() => _xbox.ProbeDrivers());
        _driverStatus = st;
        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            string vig = st.ViGEmInstalled ? "ViGEmBus: Ready" : "ViGEmBus: Not Installed";
            string hh = st.HidHideInstalled
                ? (st.IsAdministrator ? "HidHide: Active (Admin)" : "HidHide: Installed (Admin needed to toggle)")
                : "HidHide: Optional";
            DriverStatusTxt.Text = $"{vig}\n{hh}";
        });
    }

    private void RefreshStickTuningSnapshot()
    {
        _stickTuning = new XboxStickTuning(
            _settings.StickDeadzonePct,
            _settings.StickCurve,
            _settings.StickOuterDzPct,
            _settings.StickAntiDzPct);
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

    private void OnOutputModeComboChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_loadingUi) return;
        SetGlobalOutputMode(Math.Clamp(SidebarOutputModeCombo.SelectedIndex, 0, 2));
    }

    private void OnOutputModeBtnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string s && int.TryParse(s, out int mode))
            SetGlobalOutputMode(mode);
    }

    private void SetGlobalOutputMode(int mode)
    {
        mode = Math.Clamp(mode, 0, 2);
        _settings.OutputMode = mode;
        _settings.Save();
        UpdateOutputModeUi();
        _ = ApplyEffectiveOutputModeAsync(immediateStop: true);
    }

    private void OnToggleBothPriorityClick(object? sender, RoutedEventArgs e)
    {
        _settings.PreferDualSenseWhenBoth = !_settings.PreferDualSenseWhenBoth;
        _settings.Save();
        UpdateOutputModeUi();
        _ = ApplyEffectiveOutputModeAsync(immediateStop: true);
    }

    private void UpdateOutputModeUi()
    {
        bool prev = _loadingUi;
        _loadingUi = true;
        int mode = Math.Clamp(_settings.OutputMode, 0, 2);
        SidebarOutputModeCombo.SelectedIndex = mode;

        BtnOutAuto.Classes.Remove("accent");
        BtnOutDs5.Classes.Remove("accent");
        BtnOutXbox.Classes.Remove("accent");
        if (mode == 0) BtnOutAuto.Classes.Add("accent");
        else if (mode == 1) BtnOutDs5.Classes.Add("accent");
        else BtnOutXbox.Classes.Add("accent");

        string prioShort = _settings.PreferDualSenseWhenBoth ? "DualSense" : "Xbox 360";
        SidebarPriorityBtn.Content = $"Both Supported: {prioShort}";
        BtnPriorityToggle.Content = $"If Game Supports Both: Prefer {prioShort}";
        _loadingUi = prev;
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
                long nowMs = Environment.TickCount64;
                if (_directOfflineSinceMs == 0)
                    _directOfflineSinceMs = nowMs;
                if (_direct.IsConnected)
                    _direct.Disconnect("Controller disconnected");
                if (_xbox.IsActive && nowMs - _directOfflineSinceMs >= 3500)
                    await Task.Run(() => _xbox.Stop());
                return;
            }

            _directOfflineSinceMs = 0;
            if (_userDisconnected)
                return;

            bool wantExclusive = _wantXboxOutput && !_xbox.IsPhysicalHidden && !_driverStatus.HidHideInstalled;
            bool needExclusiveSwitch = wantExclusive && !_direct.IsExclusive && !_triedExclusiveThisSession;
            if (wantExclusive && needExclusiveSwitch)
                _triedExclusiveThisSession = true;

            if (!_direct.IsConnected ||
                !string.Equals(_direct.ActiveDevicePath, directProbe.DevicePath, StringComparison.OrdinalIgnoreCase) ||
                needExclusiveSwitch)
            {
                await Task.Run(() => _direct.Connect(_platform, directProbe, wantExclusive));
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _hotplugBusy, 0);
        }
    }

    private async Task PollForegroundGameAsync()
    {
        if (Interlocked.CompareExchange(ref _gameWatchBusy, 1, 0) != 0)
            return;

        try
        {
            var fg = await Task.Run(() => _platform.GetForegroundProcessInfo());
            if (fg == null) return;

            var (pid, procName, exePath) = fg.Value;
            long now = Environment.TickCount64;
            bool pidChanged = pid != _lastObservedPid;

            // Inspect immediately when a window/game focuses, and re-check live modules at ~1.5s & ~4s for late LoadLibrary DLLs
            bool needsRescan = pidChanged ||
                (_samePidScanCount < 3 && now - _lastSamePidScanMs >= (_samePidScanCount == 1 ? 1500 : 2500));

            bool activeGameExited = _activeGamePid != 0 && !_platform.IsProcessAlive(_activeGamePid);
            if (activeGameExited)
            {
                _activeGamePid = 0;
                _activeGameResult = null;
            }

            bool pendingXboxStop = _xboxStopHoldUntilMs != 0 && now >= _xboxStopHoldUntilMs;
            if (needsRescan || activeGameExited || pendingXboxStop)
            {
                if (pidChanged)
                {
                    _lastObservedPid = pid;
                    _samePidScanCount = 0;
                }
                _samePidScanCount++;
                _lastSamePidScanMs = now;

                var det = await Task.Run(() => _platform.InspectGameSupport(pid, procName, exePath, allowLiveModuleScan: true));
                bool hasClassifiedActive = _activeGamePid != 0 && _activeGameResult != null &&
                    _activeGameResult.Classification != GameInputClassification.UnknownGame &&
                    _platform.IsProcessAlive(_activeGamePid);

                if (det.Classification != GameInputClassification.NotGame)
                {
                    if (det.Classification != GameInputClassification.UnknownGame || !hasClassifiedActive)
                    {
                        _activeGamePid = pid;
                        _activeGameResult = det;
                        _lastGameDetection = det;
                    }
                    else
                    {
                        _lastGameDetection = _activeGameResult;
                    }
                    _direct.SetAudioGameFocused(true);
                }
                else
                {
                    // Keep active game mode & ViGEm alive on Alt-Tab while game process is still running (stops USB plug/unplug chimes)
                    bool stillRunning = _activeGamePid != 0 && _platform.IsProcessAlive(_activeGamePid);
                    _lastGameDetection = stillRunning && _activeGameResult != null ? _activeGameResult : det;
                    _direct.SetAudioGameFocused(stillRunning);
                    if (!stillRunning)
                    {
                        _activeGamePid = 0;
                        _activeGameResult = null;
                    }
                }

                // Optional per-game profile auto-switch on focus
                if (_settings.AutoSwitchProfiles && !_loadingUi && !string.IsNullOrWhiteSpace(procName) &&
                    !string.Equals(procName, _lastForegroundProc, StringComparison.OrdinalIgnoreCase))
                {
                    _lastForegroundProc = procName;
                    _settings.Profiles ??= [];
                    var match = _settings.Profiles.FirstOrDefault(p =>
                        !string.IsNullOrWhiteSpace(p.ExeName) &&
                        string.Equals(p.ExeName.Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase), procName, StringComparison.OrdinalIgnoreCase));

                    if (match != null && !string.Equals(_settings.ActiveProfileName, match.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            ApplySelectedProfile(match);
                            RefreshProfileCombo();
                        });
                    }
                }

                await ApplyEffectiveOutputModeAsync();
            }
            WriteLiveStatusSnapshot();
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _gameWatchBusy, 0);
        }
    }

    private (bool WantXbox, string Reason) ResolveDesiredOutputMode()
    {
        int globalMode = Math.Clamp(_settings.OutputMode, 0, 2);
        var det = _lastGameDetection;
        if (globalMode == 1)
        {
            string hint = det != null && det.Classification != GameInputClassification.NotGame
                ? $"Manual: DualSense ({det.ProcessName} ignored — click Auto to switch per game)"
                : "Manual: DualSense (Auto-Switch paused)";
            return (false, hint);
        }
        if (globalMode == 2)
        {
            string hint = det != null && det.Classification != GameInputClassification.NotGame
                ? $"Manual: Virtual Xbox 360 ({det.ProcessName})"
                : "Manual: Virtual Xbox 360 (Auto-Switch paused)";
            return (true, hint);
        }

        if (det == null || det.Classification == GameInputClassification.NotGame)
            return (false, "Desktop / Non-Game → DualSense");

        // Manual per-game profile override always takes priority in Auto mode
        var matchProf = (_settings.Profiles ?? []).FirstOrDefault(p =>
            !string.IsNullOrWhiteSpace(p.ExeName) &&
            string.Equals(p.ExeName.Trim().Replace(".exe", "", StringComparison.OrdinalIgnoreCase), det.ProcessName, StringComparison.OrdinalIgnoreCase));
        if (matchProf != null && matchProf.PreferredOutputMode is 1 or 2)
        {
            bool x = matchProf.PreferredOutputMode == 2;
            return (x, $"Profile '{matchProf.Name}' → {(x ? "Xbox 360" : "DualSense")}");
        }

        return det.Classification switch
        {
            GameInputClassification.XboxOnly => (true, $"{det.ProcessName} ({det.Summary}) → Xbox 360"),
            GameInputClassification.DualSenseOnly => (false, $"{det.ProcessName} ({det.Summary}) → DualSense"),
            GameInputClassification.BothSupported => (
                !_settings.PreferDualSenseWhenBoth,
                $"{det.ProcessName} ({det.Summary}, Both) → {(_settings.PreferDualSenseWhenBoth ? "DualSense" : "Xbox 360")}"),
            _ => (false, $"{det.ProcessName} ({det.Summary}) → DualSense")
        };
    }

    private async Task ApplyEffectiveOutputModeAsync(bool immediateStop = false)
    {
        var (wantXbox, reason) = ResolveDesiredOutputMode();
        _wantXboxOutput = wantXbox;

        // Never spin up Virtual Xbox when no physical controller is connected (prevents focus-change plug/unplug loops while idle)
        bool shouldRunXbox = wantXbox && (_direct.IsConnected || _xbox.IsActive);
        if (wantXbox && !_direct.IsConnected && !_xbox.IsActive)
        {
            reason = $"{reason} (waiting for controller)";
        }

        string? startErr = null;
        bool activeXbox = false;

        if (shouldRunXbox)
        {
            _xboxStopHoldUntilMs = 0;
            if (!_xbox.IsActive)
            {
                activeXbox = await Task.Run(() => _xbox.TryStart(_direct.ActiveInstanceId, out startErr));
                if (!activeXbox)
                    _direct.SetGameRumble(0, 0);
                else if (!_xbox.IsPhysicalHidden && !_direct.IsExclusive)
                    _ = PollDirectControllersAsync();
            }
            else
            {
                activeXbox = true;
                if (!_xbox.IsPhysicalHidden && !string.IsNullOrWhiteSpace(_direct.ActiveInstanceId))
                    await Task.Run(() => _xbox.RefreshPhysicalDeviceHide(_direct.ActiveInstanceId));
            }
        }
        else if (_xbox.IsActive)
        {
            long nowMs = Environment.TickCount64;
            bool shouldStopNow = immediateStop || _settings.OutputMode != 0;
            if (!shouldStopNow)
            {
                if (_xboxStopHoldUntilMs == 0)
                    _xboxStopHoldUntilMs = nowMs + 3000;
                shouldStopNow = nowMs >= _xboxStopHoldUntilMs;
            }

            if (shouldStopNow)
            {
                _xboxStopHoldUntilMs = 0;
                await Task.Run(() => _xbox.Stop());
                _direct.SetGameRumble(0, 0);
                _triedExclusiveThisSession = false;
            }
            else
            {
                activeXbox = true;
            }
        }
        else
        {
            _xboxStopHoldUntilMs = 0;
        }
        WriteLiveStatusSnapshot();

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            DashControllerDiagram.SetXboxMode(activeXbox);
            TesterControllerDiagram.SetXboxMode(activeXbox);
            TesterL2Label.Text = activeXbox ? "LT" : "L2";
            TesterR2Label.Text = activeXbox ? "RT" : "R2";

            if (!string.IsNullOrWhiteSpace(startErr))
            {
                GameDetectSummaryTxt.Text = $"{reason} — {startErr}";
                AppliedStatusBadgeTxt.Text = startErr;
                HeroModePill.Text = "DualSense (ViGEm Missing)";
            }
            else
            {
                GameDetectSummaryTxt.Text = reason;
                string prefix = _direct.IsConnected
                    ? (_direct.IsBluetooth ? "BT" : "USB")
                    : "Direct";
                HeroModePill.Text = activeXbox ? $"Xbox 360 ({prefix})" : $"DualSense ({prefix})";
                TesterLayoutBadge.Text = activeXbox ? $"Xbox 360 • {prefix}" : $"DualSense • {prefix}";
            }

            var det = _lastGameDetection;
            string? curGame = det != null && det.Classification != GameInputClassification.NotGame
                ? det.ProcessName
                : null;
            bool newGameStarted = curGame != null && !string.Equals(curGame, _lastToastGame, StringComparison.OrdinalIgnoreCase);
            bool modeChanged = _lastToastXbox != null && activeXbox != _lastToastXbox.Value;
            if (newGameStarted || modeChanged)
            {
                _toastOverlay ??= new ModeSwitchToastWindow();
                string toastTitle = activeXbox ? "Xbox 360 Mode" : "DualSense Mode";
                string toastSub = curGame != null
                    ? $"{curGame} sees {(activeXbox ? "Virtual Xbox 360" : "DualSense HID")}"
                    : $"Active output: {(activeXbox ? "Virtual Xbox 360" : "DualSense HID")}";
                _toastOverlay.ShowToast(toastTitle, toastSub, activeXbox);
            }
            _lastToastXbox = activeXbox;
            _lastToastGame = curGame;
        });
    }

    private void OnXboxRumbleChanged(byte largeMotor, byte smallMotor)
    {
        if (!_xbox.IsActive) return;
        _direct.SetGameRumble(largeMotor, smallMotor);
    }

    private async void OnConnectClick(object? sender, RoutedEventArgs e)
    {
        if (_direct.IsConnected)
        {
            _userDisconnected = true;
            _direct.Disconnect("Disconnected by user");
            await Task.Run(() => _xbox.Stop());
            return;
        }

        _userDisconnected = false;
        int connMode = Math.Clamp(_settings.ConnectionMode, 0, 2);
        StatusText.Text = "Searching Controller...";
        var directProbe = await Task.Run(() => PickDirectController(connMode));
        if (directProbe != null)
        {
            bool exclusive = _wantXboxOutput && !_driverStatus.HidHideInstalled;
            if (await Task.Run(() => _direct.Connect(_platform, directProbe, exclusive)))
                return;
        }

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
        _direct.SetAudioHapticsMode(_settings.SoundHapticsMode);
        _audioHaptics.SetConfig(_settings.SoundHapticsMode != 0, _settings.AudioHapticsGainPct);
        _direct.SetImpulseConfig(_settings.ImpulseTriggerMode, _settings.ImpulseTriggerStrengthPct);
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
                AppliedStatusBadgeTxt.Text = $"Active Link: {deviceOrReason ?? modeLabel} — settings apply immediately.";
                PushSavedProfileToDirect();
                if (_settings.SoundHapticsMode != 0)
                    _audioHaptics.Start();
                _ = ApplyEffectiveOutputModeAsync();
            }
            else
            {
                _disconnectCount++;
                _audioHaptics.Stop();
                _mouse.ReleaseAllButtons(_platform);
                _direct.SetAudioSynthRumble(0, 0);
                _direct.SetGameRumble(0, 0);
                // Keep Virtual Xbox alive briefly across sub-second HID reconnects; PollDirectControllersAsync stops it after 3.5s offline.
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

        bool xboxLive = _xbox.IsActive;
        if (xboxLive)
            _xbox.Submit(s, _stickTuning);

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

        var uiSample = xboxLive ? s with { UsbMode = 1 } : s;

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
                string outLabel = xboxLive ? "Virtual Xbox 360" : "DualSense HID";
                string chgTag = uiSample.ChargingState != 0 ? " ⚡" : "";
                bool lowBat = uiSample.FullMode0x31 && uiSample.ChargingState == 0 && uiSample.BatteryPct <= 10;

                StatusDot.Fill = DotGreen;
                StatusText.Text = xboxLive ? $"Xbox 360 ({modeLabel})" : $"DualSense ({modeLabel})";
                PortBadgeTxt.Text = modeLabel;
                BatteryBadgeTxt.Text = uiSample.FullMode0x31 ? (lowBat ? $"Bat: {uiSample.BatteryPct}% LOW!" : $"Bat: {uiSample.BatteryPct}%{chgTag}") : "Short 0x01";
                BatteryBadgeTxt.Foreground = lowBat ? BatLowBrush : BatNormalBrush;
                if (_trayIcon != null)
                {
                    _trayIcon.ToolTipText = uiSample.FullMode0x31
                        ? $"SensaDS5Direct — {outLabel} ({modeLabel}) • Bat {uiSample.BatteryPct}%{(lowBat ? " (LOW!)" : chgTag)}"
                        : $"SensaDS5Direct — {outLabel} ({modeLabel}) • Short Mode";
                }
                DashLinkInfo.Text = $"Link: {modeLabel} → {outLabel} ({uiSample.BtRxHz} Hz)";
                DashBatteryInfo.Text = uiSample.FullMode0x31
                    ? $"Battery: {uiSample.BatteryPct}%{chgTag} (charging={uiSample.ChargingState})"
                    : "Battery: (waiting for 0x31 full mode)";
                DashReportMode.Text = uiSample.FullMode0x31
                    ? "Input Mode: Full 0x31 HID (Gyro + Touchpad active)"
                    : "Input Mode: Short 0x01 (Unlocking 0x31...)";
                SubStatusText.Text = $"{_direct.ActiveDeviceName ?? modeLabel} | {uiSample.BtRxHz} Hz";

                DashControllerDiagram.UpdateTelemetry(uiSample, _settings.LedR, _settings.LedG, _settings.LedB, _settings.LedOverride);
                if (_activeNavIndex == 4)
                {
                    string hhWarn = xboxLive && !_xbox.IsPhysicalHidden
                        ? $" • Excl={(_direct.IsExclusive ? "YES" : "NO (Install HidHide)")}"
                        : "";
                    HapticDiagTxt.Text = $"ViGEm Rumble In: L={_direct.LiveGameRumbleL} R={_direct.LiveGameRumbleR} ({_direct.XboxFeedbackCount} pkts) • Impulse Out: L2={_direct.LiveImpPctL}% R2={_direct.LiveImpPctR}%{hhWarn}";
                }
                WriteLiveStatusSnapshot();
                if (_activeNavIndex == 3)
                {
                    UpdateTesterPage(uiSample);
                    TesterRateTxt.Text = $"Link Rate: {modeLabel} {uiSample.BtRxHz} Hz";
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

        bool xbox = s.UsbMode == 1;
        var pressed = new List<string>(14);
        if (s.Cross) pressed.Add(xbox ? "A" : "Cross");
        if (s.Circle) pressed.Add(xbox ? "B" : "Circle");
        if (s.Square) pressed.Add(xbox ? "X" : "Square");
        if (s.Triangle) pressed.Add(xbox ? "Y" : "Triangle");
        if (s.L1) pressed.Add(xbox ? "LB" : "L1");
        if (s.R1) pressed.Add(xbox ? "RB" : "R1");
        if (s.L3) pressed.Add(xbox ? "LS" : "L3");
        if (s.R3) pressed.Add(xbox ? "RS" : "R3");
        if (s.Create) pressed.Add(xbox ? "Back" : "Create");
        if (s.Options) pressed.Add(xbox ? "Start" : "Options");
        if (s.Ps) pressed.Add(xbox ? "Guide" : "PS");
        if (s.TouchpadClick && !xbox) pressed.Add("TP-Click");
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

    private void WriteLiveStatusSnapshot()
    {
        long now = Environment.TickCount64;
        long prev = Volatile.Read(ref _lastLiveStatusDumpMs);
        if (now - prev < 500 || Interlocked.CompareExchange(ref _lastLiveStatusDumpMs, now, prev) != prev)
            return;

        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SensaDS5Direct");
            Directory.CreateDirectory(dir);
            var payload = new
            {
                TimestampUtc = DateTime.UtcNow.ToString("O"),
                IsConnected = _direct.IsConnected,
                IsBluetooth = _direct.IsBluetooth,
                IsExclusive = _direct.IsExclusive,
                BtRxHz = _direct.LiveRxHz,
                TxOk = _direct.TxOkCount,
                TxFail = _direct.TxFailCount,
                IsWave0x36 = _direct.IsWaveStreaming0x36,
                OutputModeSetting = _settings.OutputMode,
                PreferDualSenseWhenBoth = _settings.PreferDualSenseWhenBoth,
                SoundHapticsMode = _settings.SoundHapticsMode,
                WantXbox = _wantXboxOutput,
                XboxActive = _xbox.IsActive,
                PhysicalHidden = _xbox.IsPhysicalHidden,
                XboxFeedbackCount = _direct.XboxFeedbackCount,
                GameRumbleL = _direct.LiveGameRumbleL,
                GameRumbleR = _direct.LiveGameRumbleR,
                ImpPctL = _direct.LiveImpPctL,
                ImpPctR = _direct.LiveImpPctR,
                ActiveGamePid = _activeGamePid,
                ActiveGame = _activeGameResult?.ProcessName,
                DetectClassification = _lastGameDetection?.Classification.ToString(),
                DetectSummary = _lastGameDetection?.Summary,
                DisconnectCount = _disconnectCount
            };
            File.WriteAllText(
                Path.Combine(dir, "live_status.json"),
                System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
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

    private void OnDeadzoneChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (_loadingUi) return;
        int pct = Math.Clamp((int)Math.Round(StickDeadzoneSlider.Value), 0, 25);
        StickDeadzoneLabel.Text = $"{pct}%";
        _settings.StickDeadzonePct = pct;
        _settings.Save();
        RefreshStickTuningSnapshot();
    }

    private void OnResetStickDefaultsClick(object? sender, RoutedEventArgs e)
    {
        _loadingUi = true;
        StickDeadzoneSlider.Value = 4;
        StickDeadzoneLabel.Text = "4%";
        StickCurveCombo.SelectedIndex = 0;
        StickOuterDzSlider.Value = 0;
        StickOuterDzLabel.Text = "0%";
        StickAntiDzSlider.Value = 0;
        StickAntiDzLabel.Text = "0%";
        UpdateStickCurveDescription(0);
        _loadingUi = false;

        _settings.StickDeadzonePct = 4;
        _settings.StickCurve = 0;
        _settings.StickOuterDzPct = 0;
        _settings.StickAntiDzPct = 0;
        _settings.Save();
        RefreshStickTuningSnapshot();
    }

    private void UpdateStickCurveDescription(int curve)
    {
        StickCurveDescTxt.Text = curve switch
        {
            1 => "Softens tiny center movements for fine micro-aiming.",
            2 => "Ramps sensitivity faster near the edge for quick flicks.",
            _ => "1:1 raw analog output across the full range.",
        };
    }

    private void OnStickTuningChanged(object? sender, SelectionChangedEventArgs e) => ApplyStickTuning();
    private void OnStickTuningSliderChanged(object? sender, RangeBaseValueChangedEventArgs e) => ApplyStickTuning();

    private void ApplyStickTuning()
    {
        if (_loadingUi) return;
        int curve = Math.Clamp(StickCurveCombo.SelectedIndex, 0, 2);
        int outer = Math.Clamp((int)Math.Round(StickOuterDzSlider.Value), 0, 15);
        int anti = Math.Clamp((int)Math.Round(StickAntiDzSlider.Value), 0, 20);
        StickOuterDzLabel.Text = $"{outer}%";
        StickAntiDzLabel.Text = $"{anti}%";
        UpdateStickCurveDescription(curve);
        _settings.StickCurve = curve;
        _settings.StickOuterDzPct = outer;
        _settings.StickAntiDzPct = anti;
        _settings.Save();
        RefreshStickTuningSnapshot();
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

    private void OnAudioHapticsModeChanged(object? sender, SelectionChangedEventArgs e) => ApplyAudioHapticsSettings();
    private void OnAudioHapticsGainChanged(object? sender, RangeBaseValueChangedEventArgs e) => ApplyAudioHapticsSettings();

    private void ApplyAudioHapticsSettings()
    {
        if (_loadingUi) return;
        int mode = Math.Clamp(AudioHapticsModeCombo.SelectedIndex, 0, 2);
        int gain = Math.Clamp((int)Math.Round(AudioHapticsGainSlider.Value), 20, 250);
        AudioHapticsGainLabel.Text = $"{gain}%";
        _settings.SoundHapticsMode = mode;
        _settings.AudioHapticsGainPct = gain;
        _settings.Save();

        _direct.SetAudioHapticsMode(mode);
        _audioHaptics.SetConfig(mode != 0, gain);
        if (mode != 0 && _direct.IsConnected)
            _audioHaptics.Start();
        else
        {
            _audioHaptics.Stop();
            _direct.SetAudioSynthRumble(0, 0);
            AudioHapticBarL.Value = 0;
            AudioHapticBarR.Value = 0;
        }
    }

    private void OnAudioHapticBlockReady(AudioHapticBlock blk)
    {
        if (_direct.IsConnected)
            _direct.SetAudioHapticBlock(blk);

        long now = Environment.TickCount64;
        if (_activeNavIndex == 4 && now - Volatile.Read(ref _lastAudioBarUiMs) >= 40)
        {
            Volatile.Write(ref _lastAudioBarUiMs, now);
            Dispatcher.UIThread.Post(() =>
            {
                AudioHapticBarL.Value = blk.PeakL;
                AudioHapticBarR.Value = blk.PeakR;
            }, DispatcherPriority.Background);
        }
    }

    private void OnImpulseModeChanged(object? sender, SelectionChangedEventArgs e) => ApplyImpulseSettings();
    private void OnImpulseStrengthChanged(object? sender, RangeBaseValueChangedEventArgs e) => ApplyImpulseSettings();

    private void ApplyImpulseSettings()
    {
        if (_loadingUi) return;
        int mode = Math.Clamp(ImpulseModeCombo.SelectedIndex, 0, 2);
        int strength = Math.Clamp((int)Math.Round(ImpulseStrengthSlider.Value), 0, 100);
        ImpulseStrengthLabel.Text = $"{strength}%";
        _settings.ImpulseTriggerMode = mode;
        _settings.ImpulseTriggerStrengthPct = strength;
        _settings.Save();
        _direct.SetImpulseConfig(mode, strength);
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
            ProfileOutputModeCombo.SelectedIndex = Math.Clamp(prof.PreferredOutputMode, 0, 2);
        }
        else
        {
            ProfileOutputModeCombo.SelectedIndex = 0;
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
        _ = ApplyEffectiveOutputModeAsync();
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
            ProfileOutputModeCombo.SelectedIndex = Math.Clamp(prof.PreferredOutputMode, 0, 2);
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
        int profOut = Math.Clamp(ProfileOutputModeCombo.SelectedIndex, 0, 2);

        var captured = ControllerProfile.CaptureFrom(name, exe, _settings, profOut);
        int existing = _settings.Profiles.FindIndex(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0) _settings.Profiles[existing] = captured;
        else _settings.Profiles.Add(captured);

        _settings.ActiveProfileName = name;
        _settings.Save();
        RefreshProfileCombo();
        _ = ApplyEffectiveOutputModeAsync();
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
            ProfileOutputModeCombo.SelectedIndex = 0;
            _settings.Save();
            RefreshProfileCombo();
            _ = ApplyEffectiveOutputModeAsync();
        }
    }

    private void OnAutoSwitchProfileChanged(object? sender, RoutedEventArgs e)
    {
        if (_loadingUi) return;
        _settings.AutoSwitchProfiles = AutoSwitchProfileChk.IsChecked == true;
        _settings.Save();
        UpdateDashProfileSummary();
    }

    private void OnCircTestToggleClick(object? sender, RoutedEventArgs e)
    {
        _circTesting = !_circTesting;
        BtnCircStart.Content = _circTesting ? "Stop Test" : "Start Test";
        if (_circTesting && CircLResultTxt.Text?.Contains("/16", StringComparison.Ordinal) != true)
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

    private void OnTestCrispTapClick(object? s, RoutedEventArgs e) => _direct.TriggerHapticWaveTest(160, 125, 300);
    private void OnTestHapticBuzzClick(object? s, RoutedEventArgs e) => _direct.TriggerHapticWaveTest(120, 120, 900);
    private void OnTestDeepThumpClick(object? s, RoutedEventArgs e) => _direct.TriggerHapticWaveTest(55, 125, 700);
    private void OnTestRumbleLeftClick(object? s, RoutedEventArgs e) => _direct.TriggerTestPulse(0, 180, 400);
    private void OnTestRumbleRightClick(object? s, RoutedEventArgs e) => _direct.TriggerTestPulse(180, 0, 400);
    private void OnTestImpulseTriggersClick(object? s, RoutedEventArgs e)
        => _direct.TriggerImpulseTest(Math.Clamp(_settings.ImpulseTriggerStrengthPct, 25, 100), 650);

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
        _xbox.RumbleChanged -= OnXboxRumbleChanged;
        _audioHaptics.HapticBlockReady -= OnAudioHapticBlockReady;
        if (_trayIcon != null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
        }
        _hotplugTimer.Stop();
        _gameWatchTimer.Stop();
        _mouse.ReleaseAllButtons(_platform);
        _toastOverlay?.ForceClose();
        _audioHaptics.Dispose();
        _direct.Dispose();
        _xbox.Dispose();
        base.OnClosed(e);
    }
}
