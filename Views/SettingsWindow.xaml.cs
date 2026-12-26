using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Ellipse = System.Windows.Shapes.Ellipse;
using ShapePath = System.Windows.Shapes.Path;
using CryoTray.Models;
using CryoTray.Services;
using Microsoft.Win32;

namespace CryoTray.Views
{
    public partial class SettingsWindow : Window
    {
        private bool _isBinding = true;
        private bool _isClosed;
        private bool _isUpdatingKeepAwakeCombo;
        private bool _updateBusy;
        private bool _rollbackVerifyBusy;
        private ReleaseInfo? _availableUpdate;
        private CancellationTokenSource? _updateCancellation;
        private string _updateStatusKey = "Settings_UpdateDefault";
        private object?[] _updateStatusArgs = Array.Empty<object?>();
        private string? _updateStatusLiteral;
        private string _updateButtonKey = "Settings_CheckUpdates";
        private string _hotkeyModifiers = "Ctrl+Shift";
        private string _hotkeyKey = "C";
        private string _ramHotkeyModifiers = "Ctrl+Alt";
        private string _overlayHotkeyModifiers = "Ctrl+Shift";
        private string _overlayHotkeyKey = "O";
        private string _ramHotkeyKey = "M";
        private string _coolingOnFrameColor = App.DefaultCoolingOnFrameColor;
        private string _coolingOffFrameColor = App.DefaultCoolingOffFrameColor;
        private string _ramBadgeColor = AppSettings.DefaultRamTrayBadgeColor;
        private readonly List<DiskDriveControlRow> _diskDriveRows = new();
        private readonly Dictionary<string, TextBox> _fanAliasBoxes = new(StringComparer.OrdinalIgnoreCase);
        private readonly DispatcherTimer _gpuSliderApplyTimer;
        private readonly List<SettingsSearchItem> _settingsSearchIndex = new();
        internal IReadOnlyList<SettingsSearchItem> SettingsSearchIndex => _settingsSearchIndex;
        private IReadOnlyList<SettingsSearchItem> _settingsSearchResults = Array.Empty<SettingsSearchItem>();
        private bool _settingsSearchPopupOpenPending;
        private IDisposable? _telemetryLease;
        private int _startupSyncGeneration;
        private bool _startupCheckboxTouched;
        private int _rollbackScanGeneration;
        private int _downloadCacheScanGeneration;
        private int _runningAppsGeneration;
        private string? _cachedRollbackPath;
        private long _cachedRollbackSizeBytes;

        private sealed class DiskDriveControlRow
        {
            public required string Key { get; init; }
            public required CheckBox VisibleCheckBox { get; init; }
            public required CheckBox GraphCheckBox { get; init; }
            public required ComboBox TimeframeCombo { get; init; }
            public required Grid GraphSubRow { get; init; }
        }

        private static Brush WhitelistTextBrush => ThemeService.GetBrush("TextPrimaryBrush");
        private static Brush HotkeyDefaultBorderBrush => ThemeService.GetBrush("InputBorderBrush");
        private static Brush HotkeyActiveBorderBrush => ThemeService.GetBrush("AccentBrush");
        private static Brush HotkeyHintBrush => ThemeService.GetBrush("TextMutedBrush");
        private static Brush HotkeyWarningBrush => ThemeService.GetBrush("CoolingOffTextBrush");


        public bool OpenAboutOnLoad { get; set; }
        public bool OpenAutopilotOnLoad { get; set; }
        public bool OpenMemoryOnLoad { get; set; }
        public ReleaseInfo? PendingUpdate { get; set; }
        public bool PendingUpdateInstall { get; set; }

        public void SelectAboutTab()
        {
            TabAbout.IsChecked = true;
        }

        public void SelectAutopilotTab()
        {
            TabAutopilot.IsChecked = true;
        }

        public void SelectMemoryTab()
        {
            TabMemory.IsChecked = true;
        }

        public SettingsWindow()
        {
            InitializeComponent();
            RefreshCachedBoostPeakUi();
            TextScaleService.Attach(this);
            _gpuSliderApplyTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(350)
            };
            _gpuSliderApplyTimer.Tick += GpuSliderApplyTimer_Tick;
            LocalizationService.Instance.ApplyWindow(this);
            Loaded += SettingsWindow_Loaded;
            Activated += SettingsWindow_Activated;
            PreviewKeyDown += SettingsWindow_PreviewKeyDown;
            Closed += SettingsWindow_Closed;
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
            ThemeService.ThemeChanged += OnThemeChanged;
            UpdateStatusService.Instance.Changed += OnUpdateStatusChanged;
            ActivityLogService.Instance.Changed += OnActivityChanged;
            KeepAwakeService.Instance.StatusChanged += OnKeepAwakeStatusChanged;
            TimerResolutionService.Instance.StatusChanged += OnTimerResolutionStatusChanged;
            StandbyPurgeService.Instance.StatusChanged += OnStandbyPurgeStatusChanged;
        }

        private void SettingsWindow_Closed(object? sender, EventArgs e)
        {
            _isClosed = true;
            _startupSyncGeneration++;
            _rollbackScanGeneration++;
            _downloadCacheScanGeneration++;
            _runningAppsGeneration++;
            MemoryTrimService.Instance.ScheduleTrim(TimeSpan.FromMilliseconds(500));
            Activated -= SettingsWindow_Activated;
            PreviewKeyDown -= SettingsWindow_PreviewKeyDown;
            HardwareMonitorService.Instance.TelemetryUpdated -= OnSettingsTelemetryUpdated;
            SettingsService.Instance.SettingsChanged -= OnExternalSettingsChanged;
            GpuPowerControlService.Instance.StateChanged -= OnGpuPowerStateChanged;
            DownloadTimerService.Instance.StatusChanged -= OnDownloadTimerStatusChanged;
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            ThemeService.ThemeChanged -= OnThemeChanged;
            UpdateStatusService.Instance.Changed -= OnUpdateStatusChanged;
            ActivityLogService.Instance.Changed -= OnActivityChanged;
            KeepAwakeService.Instance.StatusChanged -= OnKeepAwakeStatusChanged;
            TimerResolutionService.Instance.StatusChanged -= OnTimerResolutionStatusChanged;
            StandbyPurgeService.Instance.StatusChanged -= OnStandbyPurgeStatusChanged;
            _gpuSliderApplyTimer.Stop();
            _updateCancellation?.Cancel();
            _updateCancellation?.Dispose();
            _updateCancellation = null;
            _telemetryLease?.Dispose();
            _telemetryLease = null;
            Content = null;
            DataContext = null;
        }

        private void SettingsWindow_Activated(object? sender, EventArgs e)
        {
            RefreshPawnIoBanner();
        }

        private void SettingsWindow_Loaded(object sender, RoutedEventArgs e)
        {
            MemoryTrimService.Instance.PauseForInteraction(TimeSpan.FromSeconds(1.5));
            MemoryTrimService.Instance.ScheduleTrim(MemoryTrimService.LoadedDelay);
            LoadSettingsIntoUI(isInitialLoad: true);
            if (OpenAboutOnLoad)
            {
                TabAbout.IsChecked = true;
            }
            else if (OpenAutopilotOnLoad)
            {
                TabAutopilot.IsChecked = true;
            }
            else if (OpenMemoryOnLoad)
            {
                TabMemory.IsChecked = true;
            }

            ApplyLocalizedText(skipLoadedControls: true);
            RefreshPawnIoBanner();
            RefreshRollbackUi();
            _telemetryLease = TelemetryDemandTracker.Instance.Acquire(
                "SettingsWindow", TelemetryDemand.Settings);
            HardwareMonitorService.Instance.TelemetryUpdated += OnSettingsTelemetryUpdated;
            SettingsService.Instance.SettingsChanged += OnExternalSettingsChanged;
            GpuPowerControlService.Instance.StateChanged += OnGpuPowerStateChanged;
            DownloadTimerService.Instance.StatusChanged += OnDownloadTimerStatusChanged;
            SyncKeepAwakeComboFromService();
            RefreshKeepAwakeUi();
            LoadAutoEcoIdleUi();
            RefreshTimerResolutionUi();
            UpdateMemoryOverview();
            RefreshAutoPurgeStatus();
            _ = GpuPowerControlService.Instance.RefreshAsync();
            _isBinding = false;

            if (PendingUpdate != null)
            {
                var pending = PendingUpdate;
                bool install = PendingUpdateInstall;
                PendingUpdate = null;
                PendingUpdateInstall = false;
                if (install)
                {
                    BeginUpdateInstall(pending);
                }
                else
                {
                    ShowAvailableUpdate(pending);
                }
            }
        }

        private void OnSettingsTelemetryUpdated(HardwareSnapshot _)
        {
            if (_isClosed || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosed)
                {
                    return;
                }

                if ((PanelView != null && PanelView.Visibility == Visibility.Visible) ||
                    (PanelMemory != null && PanelMemory.Visibility == Visibility.Visible))
                {
                    UpdateTrayBadgeSampleTexts();
                }

                if (PanelMemory != null && PanelMemory.Visibility == Visibility.Visible)
                {
                    UpdateMemoryOverview();
                    RefreshAutoPurgeStatus();
                }

                if (PanelCpu != null && PanelCpu.Visibility == Visibility.Visible)
                {
                    RefreshCachedBoostPeakUi();
                }

                if (PanelAutopilot != null && PanelAutopilot.Visibility == Visibility.Visible)
                {
                    RefreshTimerResolutionUi();
                }

                if (PanelGeneral != null && PanelGeneral.Visibility == Visibility.Visible)
                {
                    RefreshKeepAwakeUi();
                }

                if (PanelGpu != null && PanelGpu.Visibility == Visibility.Visible)
                {
                    UpdateGpuPowerTelemetryUi();
                }
            }));
        }

        private void OnExternalSettingsChanged()
        {
            if (_isClosed)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosed)
                {
                    return;
                }

                var s = SettingsService.Instance.Current;
                bool previous = _isBinding;
                _isBinding = true;
                try
                {
                    SyncProfileSelectorsFromSettings(s);
                    if (ChkSyncCpuTrayColor != null && ChkSyncCpuTrayColor.IsChecked != s.SyncCpuTrayBadgeColor)
                    {
                        ChkSyncCpuTrayColor.IsChecked = s.SyncCpuTrayBadgeColor;
                    }
                    if (ChkOverlayClickThrough != null && ChkOverlayClickThrough.IsChecked != s.OverlayClickThrough)
                    {
                        ChkOverlayClickThrough.IsChecked = s.OverlayClickThrough;
                    }
                    if (ChkShowGpuDetails != null && ChkShowGpuDetails.IsChecked != s.ShowGpuDetails)
                    {
                        ChkShowGpuDetails.IsChecked = s.ShowGpuDetails;
                    }
                    if (ChkShowGpuDetailsView != null && ChkShowGpuDetailsView.IsChecked != s.ShowGpuDetails)
                    {
                        ChkShowGpuDetailsView.IsChecked = s.ShowGpuDetails;
                    }
                    if (ChkRamFreeWorkingSets != null && ChkRamFreeWorkingSets.IsChecked != s.RamFreeWorkingSets)
                    {
                        ChkRamFreeWorkingSets.IsChecked = s.RamFreeWorkingSets;
                    }
                    if (ChkDisableAllNotifications != null &&
                        ChkDisableAllNotifications.IsChecked != s.DisableAllNotifications)
                    {
                        ChkDisableAllNotifications.IsChecked = s.DisableAllNotifications;
                    }
                    if (ChkRamClearStandby != null && ChkRamClearStandby.IsChecked != s.RamClearStandby)
                    {
                        ChkRamClearStandby.IsChecked = s.RamClearStandby;
                    }
                    if (CmbCpuGraphTimeframe != null && ReadSelectedTimeframeMinutes(CmbCpuGraphTimeframe) != s.CpuGraphTimeframeMinutes)
                    {
                        SelectTimeframeCombo(CmbCpuGraphTimeframe, s.CpuGraphTimeframeMinutes);
                    }
                    if (ChkDownloadTimerEnabled != null &&
                        (ChkDownloadTimerEnabled.IsChecked == true) != s.DownloadTimerEnabled)
                    {
                        ChkDownloadTimerEnabled.IsChecked = s.DownloadTimerEnabled;
                    }
                    if (ChkKeepAwakeAllowDisplayOff != null &&
                        ChkKeepAwakeAllowDisplayOff.IsChecked != s.KeepAwakeAllowDisplayOff)
                    {
                        ChkKeepAwakeAllowDisplayOff.IsChecked = s.KeepAwakeAllowDisplayOff;
                    }
                    if (ChkAutoStandbyPurge != null &&
                        (ChkAutoStandbyPurge.IsChecked == true) != s.AutoStandbyPurgeEnabled)
                    {
                        ChkAutoStandbyPurge.IsChecked = s.AutoStandbyPurgeEnabled;
                    }
                    if (ChkAutoBgTrimDuringGames != null &&
                        (ChkAutoBgTrimDuringGames.IsChecked == true) != s.AutoBackgroundTrimDuringGamesEnabled)
                    {
                        ChkAutoBgTrimDuringGames.IsChecked = s.AutoBackgroundTrimDuringGamesEnabled;
                if (ChkAutoPauseBgTrimInGameReady != null)
                {
                    ChkAutoPauseBgTrimInGameReady.IsChecked = s.AutoPauseBgTrimInGameReady;
                }
                    }
                    if (CmbTimerMode != null)
                    {
                        SelectComboByTag(CmbTimerMode, TimerResolutionService.ParseMode(s.TimerResolutionMode) switch
                        {
                            TimerResolutionMode.AutopilotOnly => "AutopilotOnly",
                            TimerResolutionMode.AlwaysOn => "AlwaysOn",
                            _ => "Off"
                        });
                    }
                    if (CmbTimerTarget != null)
                    {
                        SelectComboByTag(
                            CmbTimerTarget,
                            TimerResolutionService.NormalizeTarget(s.TimerResolutionHundredNs)
                                .ToString(CultureInfo.InvariantCulture));
                    }
                    if (ChkTimerPauseOnBattery != null &&
                        ChkTimerPauseOnBattery.IsChecked != s.TimerResolutionPauseOnBattery)
                    {
                        ChkTimerPauseOnBattery.IsChecked = s.TimerResolutionPauseOnBattery;
                    }
                    if (ChkAutoPurgeDuringGames != null &&
                        ChkAutoPurgeDuringGames.IsChecked != s.AllowAutoPurgeDuringGames)
                    {
                        ChkAutoPurgeDuringGames.IsChecked = s.AllowAutoPurgeDuringGames;
                    }
                    if (SldAutoPurgeFree != null)
                    {
                        SldAutoPurgeFree.Value = Math.Clamp(s.AutoPurgeFreeRamThresholdMb, 512, 8192);
                    }
                    if (SldAutoPurgeStandby != null)
                    {
                        SldAutoPurgeStandby.Value = Math.Clamp(s.AutoPurgeStandbyThresholdMb, 1024, 32768);
                    }
                    if (SldAutoPurgeCooldown != null)
                    {
                        SldAutoPurgeCooldown.Value = Math.Clamp(s.AutoPurgeCooldownMinutes, 1, 60);
                    }
                    RefreshSleepTimeoutsUi(s);
                }
                finally
                {
                    _isBinding = previous;
                }

                UpdateNotificationControlStates();
                UpdateTrayBadgeSampleTexts();
            }));
        }

        private void SyncProfileSelectorsFromSettings(AppSettings settings)
        {
            if (CmbCoolingProfile != null)
            {
                var coolingChoice = CmbCoolingProfile.Items
                    .OfType<PowerProfileChoice>()
                    .FirstOrDefault(choice => string.Equals(
                        choice.Key,
                        settings.PreferredCoolingProfile,
                        StringComparison.OrdinalIgnoreCase));
                if (coolingChoice != null && !ReferenceEquals(CmbCoolingProfile.SelectedItem, coolingChoice))
                {
                    CmbCoolingProfile.SelectedItem = coolingChoice;
                }
                UpdateProfileDescription(TxtCoolingProfileDesc, CmbCoolingProfile.SelectedItem as PowerProfileChoice);
            }

            if (CmbGamingProfile != null)
            {
                var gamingChoice = CmbGamingProfile.Items
                    .OfType<PowerProfileChoice>()
                    .FirstOrDefault(choice => string.Equals(
                        choice.Key,
                        settings.PreferredGamingProfile,
                        StringComparison.OrdinalIgnoreCase));
                if (gamingChoice != null && !ReferenceEquals(CmbGamingProfile.SelectedItem, gamingChoice))
                {
                    CmbGamingProfile.SelectedItem = gamingChoice;
                }
                UpdateProfileDescription(TxtGamingProfileDesc, CmbGamingProfile.SelectedItem as PowerProfileChoice);
            }
        }

        private void LoadSettingsIntoUI(bool isInitialLoad = false)
        {
            var s = SettingsService.Instance.Current;

            LoadPowerProfiles(s, refreshManageProfiles: !isInitialLoad || ManageProfilesToggle?.IsChecked == true);

            // Language
            CmbLanguage.SelectedIndex = s.Language == "العربية" ? 1 : 0;

            // Theme
            CmbTheme.SelectedIndex = s.Theme == "Light" ? 1 : s.Theme == "System" ? 2 : 0;
            string seasonalMode = SeasonalThemeService.NormalizeMode(s.SeasonalThemeMode);
            foreach (object obj in CmbSeasonalTheme.Items)
            {
                if (obj is ComboBoxItem item && string.Equals(item.Tag as string, seasonalMode, StringComparison.OrdinalIgnoreCase))
                {
                    CmbSeasonalTheme.SelectedItem = item;
                    break;
                }
            }
            UpdateSeasonalActiveHint(seasonalMode);

            // Temperature Units
            CmbTempUnits.SelectedIndex = s.TemperatureUnit == "Fahrenheit" ? 1 : 0;

            // Checkboxes
            ChkShowComputerName.IsChecked = s.ShowComputerName;
            _startupCheckboxTouched = false;
            ChkLaunchStartup.IsChecked = s.LaunchOnStartup;
            VerifyStartupTaskAsync(s.LaunchOnStartup);
            ChkLaunchBackground.IsChecked = s.LaunchInBackground;
            ChkEnableCoolingOnLaunch.IsChecked = s.EnableCoolingOnLaunch;
            ChkEnableCoolingOnBattery.IsChecked = s.EnableCoolingOnBattery;
            ChkDisableCoolingOnExit.IsChecked = s.DisableCoolingModeOnExit;
            ChkPinToTaskbar.IsChecked = s.PinToTaskbar;
            ChkAlwaysOnTop.IsChecked = s.AlwaysOnTop;
            ChkHideOnFocusLoss.IsChecked = s.HideOnFocusLoss;
            ChkEnableLiveTelemetryStream.IsChecked = s.EnableLiveTelemetryStream;
            string liveMode = string.Equals(s.LiveTelemetryStreamMode, "JsonFile", StringComparison.OrdinalIgnoreCase)
                ? "JsonFile"
                : "SharedMemory";
            foreach (ComboBoxItem item in CmbLiveTelemetryMode.Items)
            {
                if (item.Tag as string == liveMode)
                {
                    CmbLiveTelemetryMode.SelectedItem = item;
                    break;
                }
            }
            CmbLiveTelemetryMode.IsEnabled = s.EnableLiveTelemetryStream;
            ChkKeepAwakeAllowDisplayOff.IsChecked = s.KeepAwakeAllowDisplayOff;

            ChkUseHotkey.IsChecked = s.UseHotkey;
            _hotkeyKey = string.IsNullOrWhiteSpace(s.HotkeyKey) ? "C" : s.HotkeyKey.Trim();
            _hotkeyModifiers = string.IsNullOrWhiteSpace(s.HotkeyKey) ? "Ctrl+Shift" : (s.HotkeyModifiers ?? "");
            TxtHotkeyShortcut.Text = GlobalHotkeyService.FormatShortcutDisplay(_hotkeyModifiers, _hotkeyKey);
            TxtHotkeyShortcut.IsEnabled = s.UseHotkey;
            ChkDisableAllNotifications.IsChecked = s.DisableAllNotifications;
            ChkQuietHours.IsChecked = s.QuietHoursEnabled;
            TxtQuietStart.Text = QuietHoursService.FormatTime(s.QuietHoursStartMinutes);
            TxtQuietEnd.Text = QuietHoursService.FormatTime(s.QuietHoursEndMinutes);
            PnlQuietHours.IsEnabled = s.QuietHoursEnabled;
            ChkLowDiskAlert.IsChecked = s.LowDiskSpaceAlertEnabled;
            ChkMemoryPressureAlert.IsChecked = s.MemoryPressureAlertEnabled;
            ChkBatteryWearAlert.IsChecked = s.BatteryWearAlertEnabled;
            SldBatteryWearThreshold.Value = Math.Clamp(s.BatteryWearAlertThresholdPercent, 5, 50);
            TxtBatteryWearThreshold.Text = $"{(int)Math.Round(SldBatteryWearThreshold.Value)}%";
            PnlBatteryWearThreshold.IsEnabled = s.BatteryWearAlertEnabled;
            ChkMuteTemperatureAlerts.IsChecked = s.MuteTemperatureAlerts;
            if (ChkAutoMuteAlertsInFullscreen != null)
            {
                ChkAutoMuteAlertsInFullscreen.IsChecked = s.AutoMuteAlertsInFullscreen;
            }
            ChkFanHealthAlerts.IsChecked = s.FanHealthAlertsEnabled;
            ChkGpuDeltaAlerts.IsChecked = s.GpuDeltaAlertsEnabled;
            SldGpuDeltaThreshold.Value = Math.Clamp(s.GpuHotspotDeltaThresholdCelsius, 15, 40);
            ChkStorageHealthAlerts.IsChecked = s.StorageHealthAlertsEnabled;
            ChkSensorDropoutLog.IsChecked = s.SensorDropoutLogEnabled;
            ChkPowerPlanDriftNotice.IsChecked = s.PowerPlanDriftNoticeEnabled;
            ChkShowBatteryStatus.IsChecked = s.ShowBatteryStatus;
            PnlBatterySetting.Visibility = BatteryTelemetryService.Read().HasBattery
                ? Visibility.Visible
                : Visibility.Collapsed;
            ChkAutomaticUpdates.IsChecked = s.AutomaticUpdateChecks;
            ChkAutoInstallUpdates.IsChecked = s.AutoInstallUpdates;
            ChkSaveRollbackOnUpdate.IsChecked = s.SaveRollbackOnUpdate;
            SelectComboByTag(CmbUpdateChannel, s.UpdateChannel);
            UpdateNotificationControlStates();

            // View, Overlay, CPU, and GPU tabs
            _ramBadgeColor = App.NormalizeHexColor(App.ResolveFrameColor(
                s.RamTrayBadgeColor, AppSettings.DefaultRamTrayBadgeColor));
            ChkShowRamBadge.IsChecked = s.ShowRamBadge;
            RdoRamBlackDigits.IsChecked = !s.RamTrayWhiteDigits;
            RdoRamWhiteDigits.IsChecked = s.RamTrayWhiteDigits;
            ChkShowGpuBadge.IsChecked = s.ShowGpuBadge;
            SelectTrayBadgeMetric(CmbGpuBadgeMetric, s.GpuTrayBadgeMetric);
            RdoGpuBlackDigits.IsChecked = !s.GpuTrayWhiteDigits;
            RdoGpuWhiteDigits.IsChecked = s.GpuTrayWhiteDigits;
            ChkShowCpuBadge.IsChecked = s.ShowCpuBadge;
            SelectTrayBadgeMetric(CmbCpuBadgeMetric, s.CpuTrayBadgeMetric);
            RdoCpuBlackDigits.IsChecked = !s.CpuTrayWhiteDigits;
            RdoCpuWhiteDigits.IsChecked = s.CpuTrayWhiteDigits;
            ChkSyncCpuTrayColor.IsChecked = s.SyncCpuTrayBadgeColor;
            ChkMergeTrayIcons.IsChecked = s.MergeTrayIcons;
            _coolingOnFrameColor = App.NormalizeHexColor(App.ResolveFrameColor(s.CoolingOnFrameColor, App.DefaultCoolingOnFrameColor));
            _coolingOffFrameColor = App.NormalizeHexColor(App.ResolveFrameColor(s.CoolingOffFrameColor, App.DefaultCoolingOffFrameColor));
            UpdateFrameColorSwatchesUi();
            UpdateTrayBadgeSampleTexts();
            ChkAnchorToTray.IsChecked = s.AnchorToTray;
            ChkShowRamRow.IsChecked = s.ShowRamRow;
            ChkShowHeroCard.IsChecked = s.ShowHeroCard;
            ChkShowCoolingModeRow.IsChecked = s.ShowCoolingModeRow;
            ChkShowAppBorder.IsChecked = s.ShowAppBorder;
            ChkShowQuickActionsRow.IsChecked = s.ShowQuickActionsRow;
            ChkShowGpuRow.IsChecked = s.ShowGpuRow;
            ChkShowActiveUtilityBar.IsChecked = s.ShowActiveUtilityBar;
            ChkShowOverlayRow.IsChecked = s.ShowOverlayRow;
            if (ChkQuickShowGameReady != null) ChkQuickShowGameReady.IsChecked = s.ShowQuickGameReady;
            if (ChkQuickShowAutoBoost != null) ChkQuickShowAutoBoost.IsChecked = s.ShowQuickAutoBoost;
            if (ChkQuickShowKeepAwake != null) ChkQuickShowKeepAwake.IsChecked = s.ShowQuickKeepAwake;
            if (ChkQuickShowOverlayView != null) ChkQuickShowOverlayView.IsChecked = s.ShowOverlayRow;
            ChkOverlayClickThrough.IsChecked = s.OverlayClickThrough;
            if (ChkOverlayShowBorder != null) ChkOverlayShowBorder.IsChecked = s.OverlayShowBorder;
            if (CmbOverlayStyle != null)
            {
                string st = string.Equals(s.OverlayStyle, "Compact", StringComparison.OrdinalIgnoreCase) ? "Compact" : "Detailed";
                foreach (object obj in CmbOverlayStyle.Items)
                {
                    if (obj is ComboBoxItem ci && string.Equals(ci.Tag as string, st, StringComparison.OrdinalIgnoreCase))
                    {
                        CmbOverlayStyle.SelectedItem = ci;
                        break;
                    }
                }
            }
            if (CmbOverlayPosition != null)
            {
                string pos = string.IsNullOrWhiteSpace(s.OverlayPosition) ? "TopRight" : s.OverlayPosition;
                foreach (object obj in CmbOverlayPosition.Items)
                {
                    if (obj is ComboBoxItem ci && string.Equals(ci.Tag as string, pos, StringComparison.OrdinalIgnoreCase))
                    {
                        CmbOverlayPosition.SelectedItem = ci;
                        break;
                    }
                }
            }
            if (ChkOverlayShowVram != null) ChkOverlayShowVram.IsChecked = s.OverlayShowVram;
            if (ChkOverlayShowPagefile != null) ChkOverlayShowPagefile.IsChecked = s.OverlayShowPagefile;
            if (ChkOverlayShowNet != null) ChkOverlayShowNet.IsChecked = s.OverlayShowNet;
            if (ChkOverlayShowSsd != null) ChkOverlayShowSsd.IsChecked = s.OverlayShowSsd;
            if (ChkOverlayShowCores != null) ChkOverlayShowCores.IsChecked = s.OverlayShowCores;
            if (ChkOverlayShowFreed != null) ChkOverlayShowFreed.IsChecked = s.OverlayShowFreed;
            UpdateOverlayToggleButtonText(s.OverlayEnabled);
            _overlayHotkeyModifiers = string.IsNullOrWhiteSpace(s.OverlayHotkeyKey) ? "Ctrl+Shift" : (s.OverlayHotkeyModifiers ?? "");
            _overlayHotkeyKey = string.IsNullOrWhiteSpace(s.OverlayHotkeyKey) ? "O" : s.OverlayHotkeyKey;
            if (ChkUseOverlayHotkey != null) ChkUseOverlayHotkey.IsChecked = s.UseOverlayHotkey;
            if (TxtOverlayHotkeyShortcut != null)
            {
                TxtOverlayHotkeyShortcut.Text = GlobalHotkeyService.FormatShortcutDisplay(_overlayHotkeyModifiers, _overlayHotkeyKey);
                TxtOverlayHotkeyShortcut.IsEnabled = s.UseOverlayHotkey;
            }
            if (BtnOverlayHotkeyDefault != null) BtnOverlayHotkeyDefault.IsEnabled = s.UseOverlayHotkey;
            RefreshOverlayHotkeyFeedback();
            ChkOverlayCpuTemp.IsChecked = s.OverlayShowCpuTemp;
            ChkOverlayCpuLoad.IsChecked = s.OverlayShowCpuLoad;
            ChkOverlayCpuPower.IsChecked = s.OverlayShowCpuPower;
            ChkOverlayCpuClock.IsChecked = s.OverlayShowCpuClock;
            ChkOverlayGpuTemp.IsChecked = s.OverlayShowGpuTemp;
            ChkOverlayGpuLoad.IsChecked = s.OverlayShowGpuLoad;
            ChkOverlayGpuPower.IsChecked = s.OverlayShowGpuPower;
            ChkOverlayShowRam.IsChecked = s.OverlayShowRam;
            if (ChkOverlayShowBottleneckAlert != null) ChkOverlayShowBottleneckAlert.IsChecked = s.OverlayShowBottleneckAlert;
            SldOverlayOpacity.Value = Math.Clamp(s.OverlayOpacityPercent, 0, 100);
            TxtOverlayOpacity.Text = $"{(int)Math.Round(SldOverlayOpacity.Value)}%";
            ChkShowCpuPower.IsChecked = s.ShowCpuPower;
            ChkShowGpuPower.IsChecked = s.ShowGpuPower;
            ChkShowGpuLoad.IsChecked = s.ShowGpuLoad;
            ChkShowGpuTemp.IsChecked = s.ShowGpuTemp;
            ChkShowGpuName.IsChecked = s.ShowGpuName;
            ChkShowGpuHotspot.IsChecked = s.ShowGpuHotspot;
            ChkShowGpuVram.IsChecked = s.ShowGpuVram;
            ChkShowGpuFan.IsChecked = s.ShowGpuFan;
            ChkShowGpuDetails.IsChecked = s.ShowGpuDetails;
            SelectGpuGraphMetric(s.GpuGraphMetric);
            ChkShowFanSpeeds.IsChecked = s.ShowFanSpeeds;
            SyncDashboardVisibilityCheckboxes();
            SelectComboByTag(CmbLayoutPreset, DashboardLayoutPresets.Normalize(s.DashboardLayoutPreset));

            // CPU Tab - Display & Cooling Controls
            ChkShowCpuClock.IsChecked = s.ShowCpuClock;
            ChkShowCpuBaseSpeed.IsChecked = s.ShowCpuBaseSpeed;
            ChkShowCpuLoad.IsChecked = s.ShowCpuLoad;
            if (!isInitialLoad)
            {
                RefreshCachedBoostPeakUi();
            }
            ChkLimitWatch.IsChecked = s.LimitWatchEnabled;
            ChkShowCpuGraph.IsChecked = s.ShowCpuGraph;
            SelectTimeframeCombo(CmbCpuGraphTimeframe, s.CpuGraphTimeframeMinutes);
            RdoCpuGraphLarge.IsChecked = !s.CpuGraphSmall;
            RdoCpuGraphSmall.IsChecked = s.CpuGraphSmall;
            UpdateCpuDisplayControlStates();

            CmbPerfBoostMode.SelectedIndex = s.PerfBoostMode == 1 ? 1 : 0;
            SldThrottle.Value = s.MaxCpuThrottlePercent;
            TxtThrottleVal.Text = $"{s.MaxCpuThrottlePercent}%";
            RefreshSleepTimeoutsUi(s);

            // Memory Tab
            ChkRamFreeWorkingSets.IsChecked = s.RamFreeWorkingSets;
            ChkRamClearStandby.IsChecked = s.RamClearStandby;
            ChkRamClearClipboard.IsChecked = s.RamClearClipboard;
            ChkRamShowNotification.IsChecked = s.RamShowNotification;
            ChkAutoRamEnabled.IsChecked = s.AutoRamOptimizeEnabled;
            SldAutoRamThreshold.Value = Math.Clamp(s.AutoRamThresholdPercent, 10, 50);
            TxtAutoRamThreshold.Text = $"{(int)SldAutoRamThreshold.Value}%";
            ChkAutoRamCpuIdle.IsChecked = s.AutoRamCpuIdleOnly;
            SelectAutoRamInterval(s.AutoRamIntervalHours);
            UpdateMemoryRuleControlStates();

            ChkAutoStandbyPurge.IsChecked = s.AutoStandbyPurgeEnabled;
            if (ChkAutoBgTrimDuringGames != null)
            {
                ChkAutoBgTrimDuringGames.IsChecked = s.AutoBackgroundTrimDuringGamesEnabled;
                if (ChkAutoPauseBgTrimInGameReady != null)
                {
                    ChkAutoPauseBgTrimInGameReady.IsChecked = s.AutoPauseBgTrimInGameReady;
                }
            }
            if (ChkAutoProtectLauncherVoice != null)
            {
                ChkAutoProtectLauncherVoice.IsChecked = s.AutoProtectGameLauncherAndVoice;
            }
            ChkAutoPurgeDuringGames.IsChecked = s.AllowAutoPurgeDuringGames;
            SldAutoPurgeFree.Value = Math.Clamp(s.AutoPurgeFreeRamThresholdMb, 512, 8192);
            SldAutoPurgeStandby.Value = Math.Clamp(s.AutoPurgeStandbyThresholdMb, 1024, 32768);
            SldAutoPurgeCooldown.Value = Math.Clamp(s.AutoPurgeCooldownMinutes, 1, 60);
            if (ChkThermalShieldEnabled != null) ChkThermalShieldEnabled.IsChecked = s.AutoThermalShieldEnabled;
            if (SldThermalShieldCpu != null) SldThermalShieldCpu.Value = Math.Clamp(s.AutoThermalShieldCpuTempC, 70, 100);
            if (SldThermalShieldGpu != null) SldThermalShieldGpu.Value = Math.Clamp(s.AutoThermalShieldGpuTempC, 65, 95);
            if (SldThermalShieldSustain != null) SldThermalShieldSustain.Value = Math.Clamp(s.AutoThermalShieldSustainSeconds, 5, 120);
            UpdateThermalShieldLabels();
            UpdateAutoPurgeControls();

            ChkUseRamHotkey.IsChecked = s.UseRamHotkey;
            _ramHotkeyKey = string.IsNullOrWhiteSpace(s.RamHotkeyKey) ? "M" : s.RamHotkeyKey.Trim();
            _ramHotkeyModifiers = string.IsNullOrWhiteSpace(s.RamHotkeyKey) ? "Ctrl+Alt" : (s.RamHotkeyModifiers ?? "");
            TxtRamHotkeyShortcut.Text = GlobalHotkeyService.FormatShortcutDisplay(_ramHotkeyModifiers, _ramHotkeyKey);
            TxtRamHotkeyShortcut.IsEnabled = s.UseRamHotkey;

            ChkAutopilotEnabled.IsChecked = s.AutopilotEnabled;
            ChkAutopilotFullscreen.IsChecked = s.AutopilotPauseOnFullscreen;
            ChkAutopilotForegroundOnly.IsChecked = s.AutopilotForegroundOnly;
            SelectComboByTag(CmbTimerMode, TimerResolutionService.ParseMode(s.TimerResolutionMode) switch
            {
                TimerResolutionMode.AutopilotOnly => "AutopilotOnly",
                TimerResolutionMode.AlwaysOn => "AlwaysOn",
                _ => "Off"
            });
            SelectComboByTag(
                CmbTimerTarget,
                TimerResolutionService.NormalizeTarget(s.TimerResolutionHundredNs)
                    .ToString(CultureInfo.InvariantCulture));
            ChkTimerPauseOnBattery.IsChecked = s.TimerResolutionPauseOnBattery;
            RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();

            ChkGpuPowerEnabled.IsChecked = s.GpuPowerControlEnabled;
            ChkGpuReapplyOnStartup.IsChecked = s.GpuReapplyPowerLimitOnStartup;
            ChkDownloadTimerEnabled.IsChecked = s.DownloadTimerEnabled;
            SelectComboByTag(CmbDownloadTimerAction, s.DownloadTimerAction);
            SelectComboByTag(CmbDownloadTimerThreshold, s.DownloadTimerThresholdKbps.ToString(CultureInfo.InvariantCulture));
            SelectComboByTag(CmbDownloadTimerQuiet, s.DownloadTimerQuietMinutes.ToString(CultureInfo.InvariantCulture));
            ChkDownloadTimerDiskGuard.IsChecked = s.DownloadTimerDiskGuard;
            ChkDownloadTimerWaitForStart.IsChecked = s.DownloadTimerWaitForStart;
            UpdateDownloadTimerUi(DownloadTimerService.Instance.CurrentStatus);
            UpdateGpuPowerUi(GpuPowerControlService.Instance.State);

            // CPU, disk, and GPU alert thresholds
            SldCpuThreshold.Value = s.HighTempThresholdCpu;
            ChkShowDiskTemp.IsChecked = s.ShowDiskTemp;
            SldDiskThreshold.Value = s.HighTempThresholdDisk;
            SldGpuThreshold.Value = s.HighTempThresholdGpu;
            LoadGpuOptions();
            RefreshDiskDriveList();
            RefreshFanAliasList();
            UpdateDiskControlStates();
            RefreshHotkeyFeedback();
            RefreshRamHotkeyFeedback();
            UpdateThresholdLabels();

            RefreshLastCheckedText();
            var appUpdate = (System.Windows.Application.Current as App)?.AvailableUpdate;
            if (appUpdate != null)
            {
                _availableUpdate = appUpdate;
                SetUpdateState("Settings_Available", "Settings_DownloadInstall", appUpdate.Version);
                SetUpdateNotes(appUpdate.ReleaseNotes);
            }
            else
            {
                ApplyStoredUpdateStatus();
            }
        }

        private void VerifyStartupTaskAsync(bool launchOnStartup)
        {
            int generation = ++_startupSyncGeneration;
            _ = Task.Run(() =>
            {
                bool taskConfigured = StartupTaskService.IsStartupConfigured();
                if (launchOnStartup && !taskConfigured)
                {
                    StartupTaskService.EnsureSynchronized(true);
                    taskConfigured = StartupTaskService.IsStartupConfigured();
                }

                return taskConfigured;
            }).ContinueWith(task =>
            {
                if (task.IsFaulted || task.IsCanceled)
                {
                    return;
                }

                bool taskConfigured = task.Result;
                if (_isClosed || Dispatcher.HasShutdownStarted)
                {
                    return;
                }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isClosed || generation != _startupSyncGeneration || _startupCheckboxTouched)
                    {
                        return;
                    }

                    if (launchOnStartup && !taskConfigured && ChkLaunchStartup != null)
                    {
                        SettingsService.Instance.Current.LaunchOnStartup = false;
                        bool previousBinding = _isBinding;
                        _isBinding = true;
                        try
                        {
                            ChkLaunchStartup.IsChecked = false;
                        }
                        finally
                        {
                            _isBinding = previousBinding;
                        }
                    }
                }));
            }, TaskScheduler.Default);
        }

        private void ApplyLocalizedText(bool skipLoadedControls = false)
        {
            TxtAboutVersion.Text = LocalizationService.Format("Settings_AboutVersion", UpdateService.CurrentVersion);
            ApplyUpdateState();
            RefreshDownloadCacheUi();
            RefreshActivityUi();

            if (!skipLoadedControls)
            {
                UpdateThresholdLabels();
                UpdateTrayBadgeSampleTexts();
                RefreshLastCheckedText();
                RefreshCachedBoostPeakUi();
                RefreshSleepTimeoutsUi(SettingsService.Instance.Current);
                RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
                RefreshDiskDriveListSafely();
                RefreshFanAliasListSafely();
                RefreshHotkeyFeedback();
                RefreshRamHotkeyFeedback();
                UpdateGpuPowerUi(GpuPowerControlService.Instance.State);
                UpdateDownloadTimerUi(DownloadTimerService.Instance.CurrentStatus);
            }

            RebuildSettingsSearchIndex();
            UpdateSettingsSearchResults();
        }

        internal void RebuildSettingsSearchIndex()
        {
            _settingsSearchIndex.Clear();
            AddSearchItems(PanelGeneral, "Settings_TabGeneral");
            AddSearchItems(PanelView, "Settings_TabView");
            AddSearchItems(PanelOverlay, "Settings_TabOverlay");
            AddSearchItems(PanelCpu, "Settings_TabCpu");
            AddSearchItems(PanelMemory, "Settings_TabMemory");
            AddSearchItems(PanelDisk, "Settings_TabDisk");
            AddSearchItems(PanelGpu, "Settings_TabGpu");
            AddSearchItems(PanelAutopilot, "Settings_TabAutopilot");
            AddSearchItems(PanelAbout, "Settings_TabAbout");
        }

        private void AddSearchItems(DependencyObject root, string tabKey)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is FrameworkElement element &&
                    (element.Visibility != Visibility.Visible ||
                     element.Name is "PnlFanAliases" or "PnlDiskDrives" or
                     "PnlAutopilotWhitelist" or "PnlBgTrimExclusions" or "PnlActivity" or "PnlSettingsSearchResults" or
                     "PnlBuiltInProfileVisibility" or "PnlExternalPowerProfiles" or
                     "PnlFanNamesContent" or "PnlManageProfilesContent" or
                     "PnlSleepTimeoutsContent" or "PnlActivityContent"))
                {
                    continue;
                }

                if (child is TextBlock text &&
                    !string.IsNullOrWhiteSpace(text.Text))
                {
                    AddSearchItem(text.Text, text, tabKey, text.Name);
                }
                else if (child is ContentControl content)
                {
                    if (content.Content is string label &&
                        !string.IsNullOrWhiteSpace(label))
                    {
                        AddSearchItem(label, content, tabKey, content.Name);
                        continue;
                    }

                    if (VisualTreeHelper.GetChildrenCount(content) == 0 &&
                        content.Content is DependencyObject contentRoot)
                    {
                        AddSearchItems(contentRoot, tabKey);
                        continue;
                    }
                }

                AddSearchItems(child, tabKey);
            }
        }

        private void AddSearchItem(string title, FrameworkElement target, string tabKey, string name)
        {
            string keywords = GetSearchKeywords(title, tabKey, name);
            _settingsSearchIndex.Add(new SettingsSearchItem
            {
                Title = title.Trim(),
                Keywords = keywords,
                TabKey = tabKey,
                Target = target
            });
        }

        private static string GetSearchKeywords(string title, string tabKey, string name)
        {
            string lower = title.ToLowerInvariant();
            var words = new List<string> { lower, tabKey.ToLowerInvariant() };

            if (name.Contains("UpdateChannel", StringComparison.OrdinalIgnoreCase) ||
                lower.Contains("channel"))
            {
                words.Add("channel release stable preview update");
            }
            if (name.Contains("Rollback", StringComparison.OrdinalIgnoreCase) ||
                lower.Contains("rollback") || lower.Contains("restore previous"))
            {
                words.Add("rollback restore previous backup readiness");
            }
            if (name.Contains("Autopilot", StringComparison.OrdinalIgnoreCase) ||
                lower.Contains("game mode") || lower.Contains("autopilot"))
            {
                words.Add("game mode automation profile per app fullscreen");
            }
            if (name.Contains("Overlay", StringComparison.OrdinalIgnoreCase) ||
                lower.Contains("overlay"))
            {
                words.Add("overlay click through opacity");
            }
            if (name.Contains("Battery", StringComparison.OrdinalIgnoreCase) ||
                lower.Contains("battery"))
            {
                words.Add("battery power status");
            }
            if (name.Contains("ManageProfiles", StringComparison.OrdinalIgnoreCase))
            {
                words.Add("hide show all eco work legacy custom windows plan import pin power");
            }
            if (name.Contains("CachedBoostPeak", StringComparison.OrdinalIgnoreCase))
            {
                words.Add("boost peak cache clear ghz pbo overclock reset");
            }
            if (name.Contains("SleepTimeouts", StringComparison.OrdinalIgnoreCase))
            {
                words.Add("sleep display screen timeout idle monitor turn off never plugged battery power");
            }
            if (name.Contains("StartupManager", StringComparison.OrdinalIgnoreCase) ||
                name.Contains("LaunchStartup", StringComparison.OrdinalIgnoreCase))
            {
                words.Add("startup boot delay cryoboot autorun disable enable manager");
            }

            return string.Join(" ", words);
        }

        private void SettingsWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.F || Keyboard.Modifiers != ModifierKeys.Control)
            {
                return;
            }

            if (Keyboard.FocusedElement is TextBox
                { Name: "TxtHotkeyShortcut" or "TxtRamHotkeyShortcut" })
            {
                return;
            }

            TxtSettingsSearch.Focus();
            TxtSettingsSearch.SelectAll();
            e.Handled = true;
        }

        private void TxtSettingsSearch_TextChanged(object sender, TextChangedEventArgs e)
        {
            bool hasText = !string.IsNullOrEmpty(TxtSettingsSearch.Text);
            if (TxtSettingsSearchPlaceholder != null)
            {
                TxtSettingsSearchPlaceholder.Visibility =
                    string.IsNullOrWhiteSpace(TxtSettingsSearch.Text)
                        ? Visibility.Visible
                        : Visibility.Collapsed;
            }

            if (BtnClearSettingsSearch != null)
            {
                BtnClearSettingsSearch.Visibility = hasText
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            UpdateSettingsSearchResults();
        }

        private void BtnClearSettingsSearch_Click(object sender, RoutedEventArgs e)
        {
            TxtSettingsSearch.Text = "";
            TxtSettingsSearch.Focus();
        }

        private void TxtSettingsSearch_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Escape:
                    if (!string.IsNullOrEmpty(TxtSettingsSearch.Text))
                    {
                        TxtSettingsSearch.Text = "";
                    }
                    else
                    {
                        SettingsSearchPopup.IsOpen = false;
                    }

                    e.Handled = true;
                    break;
                case Key.Down:
                    MoveSettingsSearchSelection(1);
                    e.Handled = true;
                    break;
                case Key.Up:
                    MoveSettingsSearchSelection(-1);
                    e.Handled = true;
                    break;
                case Key.Enter:
                    OpenSelectedSettingsSearchResult();
                    e.Handled = true;
                    break;
            }
        }

        private void SyncSettingsSearchPopupDirection()
        {
            FlowDirection direction = FlowDirection;
            if (SettingsSearchPopup.Child is FrameworkElement popupContent)
            {
                popupContent.FlowDirection = direction;
            }

            TextAlignment alignment = direction == FlowDirection.RightToLeft
                ? TextAlignment.Right
                : TextAlignment.Left;
            if (TxtSettingsSearchSummary != null)
            {
                TxtSettingsSearchSummary.TextAlignment = alignment;
            }

            if (TxtSettingsSearchKeyboardHint != null)
            {
                TxtSettingsSearchKeyboardHint.TextAlignment = alignment;
            }

        }

        private void MoveSettingsSearchSelection(int direction)
        {
            int count = LstSettingsSearchResults.Items.Count;
            if (count == 0)
            {
                return;
            }

            bool wasOpen = SettingsSearchPopup.IsOpen;
            if (!wasOpen)
            {
                ScheduleSettingsSearchPopupOpen();
            }

            int current = LstSettingsSearchResults.SelectedIndex;
            int next = wasOpen && current >= 0
                ? Math.Clamp(current + direction, 0, count - 1)
                : 0;
            LstSettingsSearchResults.SelectedIndex = next;
            LstSettingsSearchResults.ScrollIntoView(LstSettingsSearchResults.Items[next]);
        }

        private void OpenSelectedSettingsSearchResult()
        {
            int count = LstSettingsSearchResults.Items.Count;
            if (count == 0)
            {
                return;
            }

            int index = Math.Clamp(LstSettingsSearchResults.SelectedIndex, 0, count - 1);
            if (LstSettingsSearchResults.Items[index] is ListBoxItem
                { Tag: SettingsSearchItem item })
            {
                NavigateToSetting(item);
            }
        }

        private void UpdateSettingsSearchResults()
        {
            if (TxtSettingsSearch == null ||
                LstSettingsSearchResults == null ||
                TxtSettingsSearchSummary == null ||
                TxtSettingsSearchKeyboardHint == null ||
                PnlSettingsSearchEmpty == null ||
                SettingsSearchPopup == null)
            {
                return;
            }

            bool wasOpen = SettingsSearchPopup.IsOpen;
            SyncSettingsSearchPopupDirection();
            string query = TxtSettingsSearch.Text.Trim();
            bool hasQuery = query.Length > 0;
            LstSettingsSearchResults.Items.Clear();
            _settingsSearchResults = SettingsSearchMatcher.Rank(
                _settingsSearchIndex, query);

            bool hasResults = _settingsSearchResults.Count > 0;
            TxtSettingsSearchSummary.Visibility = hasResults
                ? Visibility.Visible
                : Visibility.Collapsed;
            LstSettingsSearchResults.Visibility = hasResults
                ? Visibility.Visible
                : Visibility.Collapsed;
            PnlSettingsSearchEmpty.Visibility = hasQuery && !hasResults
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (hasResults)
            {
                TxtSettingsSearchSummary.Text = _settingsSearchResults.Count == 1
                    ? LocalizationService.Get("Settings_SearchResultOne")
                    : LocalizationService.Format(
                        "Settings_SearchResultMany", _settingsSearchResults.Count);

                for (int i = 0; i < _settingsSearchResults.Count; i++)
                {
                    SettingsSearchItem item = _settingsSearchResults[i];
                    var row = new ListBoxItem
                    {
                        Content = CreateSettingsSearchResultContent(item, query),
                        Tag = item,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch
                    };
                    AutomationProperties.SetName(
                        row,
                        LocalizationService.Format(
                            "Settings_SearchResultAutomation",
                            item.Title,
                            LocalizationService.Get(item.TabKey)));

                    int index = i;
                    row.MouseEnter += (_, _) =>
                    {
                        if (LstSettingsSearchResults.SelectedIndex != index)
                        {
                            LstSettingsSearchResults.SelectedIndex = index;
                        }
                    };
                    row.PreviewMouseLeftButtonUp += SettingsSearchResult_PreviewMouseLeftButtonUp;
                    LstSettingsSearchResults.Items.Add(row);
                }

                LstSettingsSearchResults.SelectedIndex = 0;
                LstSettingsSearchResults.ScrollIntoView(LstSettingsSearchResults.Items[0]);
            }

            if (!hasQuery)
            {
                SettingsSearchPopup.IsOpen = false;
                return;
            }

            if (wasOpen)
            {
                SettingsSearchPopup.IsOpen = true;
            }
            else
            {
                ScheduleSettingsSearchPopupOpen();
            }
        }

        private void ScheduleSettingsSearchPopupOpen()
        {
            if (_settingsSearchPopupOpenPending)
            {
                return;
            }

            _settingsSearchPopupOpenPending = true;
            Dispatcher.BeginInvoke(
                new Action(() =>
                {
                    _settingsSearchPopupOpenPending = false;
                    if (SettingsSearchPopup == null ||
                        SettingsSearchPopup.IsOpen ||
                        string.IsNullOrWhiteSpace(TxtSettingsSearch.Text) ||
                        !TxtSettingsSearch.IsKeyboardFocusWithin)
                    {
                        return;
                    }

                    // Measure the popup content once with its final height before
                    // showing it so the opening frame already contains the result
                    // rows instead of a summary-only surface.
                    if (SettingsSearchPopup.Child is FrameworkElement content)
                    {
                        double width = double.IsNaN(content.Width) || content.Width <= 0
                            ? 300
                            : content.Width;
                        double maxHeight = double.IsNaN(content.MaxHeight) || content.MaxHeight <= 0
                            ? 380
                            : content.MaxHeight;
                        content.Measure(new Size(width, maxHeight));
                    }

                    SettingsSearchPopup.IsOpen = true;
                }),
                DispatcherPriority.Loaded);
        }

        private FrameworkElement CreateSettingsSearchResultContent(
            SettingsSearchItem item,
            string query)
        {
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var iconHost = new Border
            {
                Width = 30,
                Height = 30,
                Background = ThemeService.GetBrush("PanelAltBackgroundBrush"),
                CornerRadius = new CornerRadius(4),
                VerticalAlignment = VerticalAlignment.Center,
                Child = CreateSettingsSectionIcon(item.TabKey)
            };
            Grid.SetColumn(iconHost, 0);
            grid.Children.Add(iconHost);

            TextBlock title = CreateSettingsSearchTitle(item.Title, query);
            title.Margin = new Thickness(10, 0, 8, 0);
            title.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(title, 1);
            grid.Children.Add(title);

            var section = new TextBlock
            {
                Text = LocalizationService.Get(item.TabKey),
                Foreground = ThemeService.GetBrush("TextTertiaryBrush"),
                FontSize = 10.5,
                MaxWidth = 68,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = TextAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(section, 2);
            grid.Children.Add(section);

            return grid;
        }

        private UIElement CreateSettingsSectionIcon(string tabKey)
        {
            var icon = new Grid { Width = 16, Height = 16 };
            Brush brush = ThemeService.GetBrush("AccentTextBrush");
            if (tabKey == "Settings_TabGeneral")
            {
                icon.Children.Add(new Ellipse
                {
                    Width = 8,
                    Height = 8,
                    Stroke = brush,
                    StrokeThickness = 1.3,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
                icon.Children.Add(new Ellipse
                {
                    Width = 2.5,
                    Height = 2.5,
                    Fill = brush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                });
            }

            Geometry? data = GetSettingsSectionIcon(tabKey);
            if (data != null)
            {
                icon.Children.Add(new ShapePath
                {
                    Data = data,
                    Stroke = brush,
                    StrokeThickness = 1.15,
                    Width = 16,
                    Height = 16,
                    Stretch = Stretch.Uniform
                });
            }

            return icon;
        }

        private Geometry? GetSettingsSectionIcon(string tabKey)
        {
            return tabKey switch
            {
                "Settings_TabGeneral" => PathTabGeneral.Data,
                "Settings_TabView" => PathTabView.Data,
                "Settings_TabOverlay" => PathTabOverlay.Data,
                "Settings_TabCpu" => PathTabCpu.Data,
                "Settings_TabMemory" => PathTabMemory.Data,
                "Settings_TabDisk" => PathTabDisk.Data,
                "Settings_TabGpu" => PathTabGpu.Data,
                "Settings_TabAutopilot" => PathTabAutopilot.Data,
                "Settings_TabAbout" => PathTabAbout.Data,
                _ => null
            };
        }

        private static TextBlock CreateSettingsSearchTitle(string title, string query)
        {
            var block = new TextBlock
            {
                Foreground = ThemeService.GetBrush("TextPrimaryBrush"),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };

            List<(int Start, int Length)> ranges = GetSettingsSearchMatchRanges(title, query);
            if (ranges.Count == 0)
            {
                block.Text = title;
                return block;
            }

            Brush highlight = ThemeService.GetBrush("SearchMatchBrush");
            int cursor = 0;
            foreach ((int start, int length) in ranges)
            {
                if (start > cursor)
                {
                    block.Inlines.Add(new Run(title[cursor..start]));
                }

                block.Inlines.Add(new Run(title.Substring(start, length))
                {
                    Foreground = highlight
                });
                cursor = start + length;
            }

            if (cursor < title.Length)
            {
                block.Inlines.Add(new Run(title[cursor..]));
            }

            return block;
        }

        private static List<(int Start, int Length)> GetSettingsSearchMatchRanges(
            string title,
            string query)
        {
            var ranges = new List<(int Start, int Length)>();
            foreach (string token in query.Split(
                ' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int index = 0;
                while (index < title.Length &&
                       (index = title.IndexOf(token, index, StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    ranges.Add((index, token.Length));
                    index += Math.Max(1, token.Length);
                }
            }

            if (ranges.Count == 0)
            {
                return ranges;
            }

            ranges.Sort((left, right) => left.Start.CompareTo(right.Start));
            var merged = new List<(int Start, int Length)>();
            foreach ((int start, int length) in ranges)
            {
                if (merged.Count > 0 &&
                    start <= merged[^1].Start + merged[^1].Length)
                {
                    (int previousStart, int previousLength) = merged[^1];
                    int end = Math.Max(previousStart + previousLength, start + length);
                    merged[^1] = (previousStart, end - previousStart);
                }
                else
                {
                    merged.Add((start, length));
                }
            }

            return merged;
        }

        private void SettingsSearchResult_PreviewMouseLeftButtonUp(
            object sender,
            MouseButtonEventArgs e)
        {
            if (sender is ListBoxItem { Tag: SettingsSearchItem item })
            {
                NavigateToSetting(item);
                e.Handled = true;
            }
        }

        private void NavigateToSetting(SettingsSearchItem item)
        {
            SettingsSearchPopup.IsOpen = false;
            TxtSettingsSearch.Text = "";

            RadioButton? tab = item.TabKey switch
            {
                "Settings_TabGeneral" => TabGeneral,
                "Settings_TabView" => TabView,
                "Settings_TabOverlay" => TabOverlay,
                "Settings_TabCpu" => TabCpu,
                "Settings_TabMemory" => TabMemory,
                "Settings_TabDisk" => TabDisk,
                "Settings_TabGpu" => TabGpu,
                "Settings_TabAutopilot" => TabAutopilot,
                "Settings_TabAbout" => TabAbout,
                _ => null
            };
            if (tab != null)
            {
                tab.IsChecked = true;
            }

            if (item.Target is not FrameworkElement target)
            {
                return;
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
            {
                if (_isClosed)
                {
                    return;
                }

                target.BringIntoView();
                FindFocusableTarget(target)?.Focus();
            }));
        }

        internal static Control? FindFocusableTarget(FrameworkElement target)
        {
            if (target is Control control &&
                control.Focusable && control.IsEnabled && target.Visibility == Visibility.Visible)
            {
                return control;
            }

            DependencyObject? current = target;
            for (int depth = 0; depth < 6 && current != null; depth++)
            {
                current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current);
                if (current is Control parentControl &&
                    parentControl is not ScrollViewer &&
                    parentControl is not Window &&
                    parentControl.Focusable && parentControl.IsEnabled &&
                    parentControl.Visibility == Visibility.Visible)
                {
                    return parentControl;
                }

                if (current is DependencyObject parent)
                {
                    Control? found = FindFocusableDescendant(parent);
                    if (found != null)
                    {
                        return found;
                    }
                }
            }

            return null;
        }

        private static Control? FindFocusableDescendant(DependencyObject root)
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(root, i);
                if (child is Control control &&
                    control.Focusable && control.IsEnabled &&
                    control.Visibility == Visibility.Visible)
                {
                    return control;
                }

                Control? nested = FindFocusableDescendant(child);
                if (nested != null)
                {
                    return nested;
                }
            }

            return null;
        }

        private void OnLanguageChanged()
        {
            LocalizationService.Instance.ApplyWindow(this);
            RefreshPowerProfileChoices();
            RefreshActivityUi();
            RefreshGpuOptionsSafely();
            ApplyLocalizedText();
            RefreshPawnIoBanner();
            RefreshRollbackUi();
        }

        private void RefreshPowerProfileChoices()
        {
            bool previousBinding = _isBinding;
            _isBinding = true;
            try
            {
                var settings = SettingsService.Instance.Current;
                LoadPowerProfiles(settings);
                RefreshManageProfilesUi(settings);
                UpdateTrayBadgeSampleTexts();
            }
            finally
            {
                _isBinding = previousBinding;
            }
        }

        private void RefreshGpuOptionsSafely()
        {
            bool previousBinding = _isBinding;
            _isBinding = true;
            try
            {
                LoadGpuOptions();
            }
            finally
            {
                _isBinding = previousBinding;
            }
        }

        private void RefreshPawnIoBanner()
        {
            if (PawnIoSettingsBanner == null || _isClosed)
            {
                return;
            }

            PawnIoSettingsBanner.Visibility = HardwareMonitorService.IsPawnIoInstalled()
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void BtnInstallPawnIo_Click(object sender, RoutedEventArgs e)
        {
            HardwareMonitorService.InstallOrOpenPawnIo();
        }

        private void UpdateThresholdLabels()
        {
            if (TxtCpuThreshold == null || TxtDiskThreshold == null || TxtGpuThreshold == null ||
                SldCpuThreshold == null || SldDiskThreshold == null || SldGpuThreshold == null)
            {
                return;
            }

            TxtCpuThreshold.Text = FormatThreshold((int)SldCpuThreshold.Value);
            TxtDiskThreshold.Text = FormatThreshold((int)SldDiskThreshold.Value);
            TxtGpuThreshold.Text = FormatThreshold((int)SldGpuThreshold.Value);
            if (TxtGpuDeltaThreshold != null && SldGpuDeltaThreshold != null)
            {
                TxtGpuDeltaThreshold.Text = FormatTemperatureDelta((int)SldGpuDeltaThreshold.Value);
            }
        }

        private static string FormatTemperatureDelta(int celsius)
        {
            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            int value = isFahrenheit ? (int)Math.Round(celsius * 9 / 5.0) : celsius;
            return $"{value}°{(isFahrenheit ? "F" : "C")}";
        }

        private void SelectGpuGraphMetric(string? metric)
        {
            string normalized = metric switch
            {
                "Power" => "Power",
                "Load" => "Load",
                _ => "Temperature"
            };

            for (int i = 0; i < CmbGpuGraphMetric.Items.Count; i++)
            {
                if (CmbGpuGraphMetric.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, normalized, StringComparison.OrdinalIgnoreCase))
                {
                    CmbGpuGraphMetric.SelectedIndex = i;
                    return;
                }
            }

            CmbGpuGraphMetric.SelectedIndex = 0;
        }

        private string ReadGpuGraphMetric()
        {
            return CmbGpuGraphMetric.SelectedItem is ComboBoxItem item && item.Tag is string tag
                ? tag
                : "Temperature";
        }

        private static string FormatThreshold(int celsius)
        {
            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            int value = isFahrenheit ? (int)Math.Round((celsius * 9 / 5.0) + 32) : celsius;
            return $"{value}°{(isFahrenheit ? "F" : "C")}";
        }

        private static Brush CreateFrozenBrush(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private void RefreshAutopilotWhitelist()
        {
            if (PnlAutopilotWhitelist == null || TxtAutopilotEmpty == null ||
                TxtAutopilotCount == null)
            {
                return;
            }

            PnlAutopilotWhitelist.Children.Clear();
            var whitelist = SettingsService.Instance.Current.AutopilotWhitelist ??
                new List<string>();
            var entries = whitelist
                .Where(entry => !string.IsNullOrWhiteSpace(entry))
                .ToList();
            var baseChoices = entries.Count > 0
                ? PowerProfiles.GetVisibleMenuProfiles(SettingsService.Instance.Current)
                    .Select(CreateProfileChoice)
                    .ToList()
                : new List<PowerProfileChoice>();

            foreach (string entry in entries)
            {
                var row = new Border
                {
                    Background = ThemeService.GetBrush("CardBackgroundBrush"),
                    BorderBrush = ThemeService.GetBrush("BorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(8, 5, 4, 5)
                };

                var rowGrid = new Grid();
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star)
                });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = GridLength.Auto
                });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = GridLength.Auto
                });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = GridLength.Auto
                });

                var nameText = new TextBlock
                {
                    Text = entry,
                    Foreground = WhitelistTextBrush,
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = entry,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                Grid.SetColumn(nameText, 0);

                string selectedKey = AutopilotService.ResolveProfileKey(
                    entry,
                    SettingsService.Instance.Current.AutopilotAppProfiles,
                    SettingsService.Instance.Current.PreferredGamingProfile,
                    SettingsService.Instance.Current);
                var profileChoices = new List<PowerProfileChoice>(baseChoices);
                if (!profileChoices.Any(choice =>
                        string.Equals(choice.Key, selectedKey, StringComparison.OrdinalIgnoreCase)))
                {
                    var fallbackProfile = PowerProfiles.Resolve(selectedKey, SettingsService.Instance.Current);
                    if (fallbackProfile != null)
                    {
                        profileChoices.Add(CreateProfileChoice(fallbackProfile));
                    }
                }
                var profileCombo = new ComboBox
                {
                    ItemsSource = profileChoices,
                    DisplayMemberPath = nameof(PowerProfileChoice.DisplayName),
                    SelectedItem = profileChoices.FirstOrDefault(choice =>
                        string.Equals(choice.Key, selectedKey, StringComparison.OrdinalIgnoreCase))
                        ?? profileChoices.FirstOrDefault(),
                    Tag = entry,
                    Width = 132,
                    Height = 26,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetName(
                    profileCombo,
                    LocalizationService.Format("Settings_AutopilotAppProfileAutomation", entry));
                profileCombo.SelectionChanged += AutopilotProfileCombo_SelectionChanged;
                Grid.SetColumn(profileCombo, 1);

                var actionsButton = new Button
                {
                    Content = LocalizationService.Get("Settings_AutopilotActions"),
                    Tag = entry,
                    Style = (Style)FindResource("SettingsFooterButton"),
                    Padding = new Thickness(8, 3, 8, 3),
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = LocalizationService.Get("Settings_AutopilotActionsTooltip")
                };
                AutomationProperties.SetName(
                    actionsButton,
                    LocalizationService.Format("Settings_AutopilotActionsAutomation", entry));
                actionsButton.Click += BtnAutopilotActions_Click;
                Grid.SetColumn(actionsButton, 2);

                var removeButton = new Button
                {
                    Content = "×",
                    Tag = entry,
                    Style = (Style)FindResource("AutopilotRemoveButton"),
                    ToolTip = LocalizationService.Get("Settings_AutopilotRemove")
                };
                AutomationProperties.SetName(
                    removeButton,
                    LocalizationService.Format("Settings_AutopilotRemoveAutomation", entry));
                removeButton.Click += BtnRemoveAutopilotApp_Click;
                Grid.SetColumn(removeButton, 3);

                rowGrid.Children.Add(nameText);
                rowGrid.Children.Add(profileCombo);
                rowGrid.Children.Add(actionsButton);
                rowGrid.Children.Add(removeButton);
                row.Child = rowGrid;
                PnlAutopilotWhitelist.Children.Add(row);
            }

            TxtAutopilotEmpty.Visibility = entries.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            TxtAutopilotCount.Text = entries.Count.ToString();
        }

        private void BtnAutopilotActions_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string entry })
            {
                return;
            }

            string processName = Path.GetFileNameWithoutExtension(entry.Trim());
            var settings = SettingsService.Instance.Current;
            settings.AutopilotAppActions ??= new Dictionary<string, AutopilotAppActionSetting>();
            settings.AutopilotAppActions.TryGetValue(processName, out AutopilotAppActionSetting? current);
            var dialog = new AutopilotActionsWindow(entry, current) { Owner = this };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            if (dialog.Result.HasAny)
            {
                settings.AutopilotAppActions[processName] = dialog.Result;
            }
            else
            {
                settings.AutopilotAppActions.Remove(processName);
            }

            SettingsService.Instance.Save();
        }

        private void BtnRemoveAutopilotApp_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string entry })
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            string processName = Path.GetFileNameWithoutExtension(entry.Trim());
            settings.AutopilotWhitelist ??= new List<string>();
            settings.AutopilotWhitelist.RemoveAll(existing =>
                string.Equals(existing, entry, StringComparison.OrdinalIgnoreCase));
            settings.AutopilotAppProfiles?.Remove(processName);
            settings.AutopilotAppActions?.Remove(processName);
            SettingsService.Instance.Save();
            RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
        }

        private void AutopilotProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isBinding || sender is not ComboBox
                {
                    Tag: string entry,
                    SelectedItem: PowerProfileChoice choice
                })
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            settings.AutopilotAppProfiles ??= new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);
            settings.AutopilotAppProfiles[Path.GetFileNameWithoutExtension(entry.Trim())] = choice.Key;
            SettingsService.Instance.Save();
        }

        private void BtnAddRunningApp_Click(object sender, RoutedEventArgs e)
        {
            if (CmbRunningApps.SelectedItem is RunningAppOption runningApp)
            {
                AddAutopilotApp(runningApp.ProcessName);
            }
        }

        private void BtnBrowseAutopilotApp_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = LocalizationService.Get("Settings_AutopilotBrowseTitle"),
                Filter = LocalizationService.Get("Common_ExeFilter"),
                CheckFileExists = true,
                Multiselect = false
            };

            if (dialog.ShowDialog() == true)
            {
                AddAutopilotApp(Path.GetFileName(dialog.FileName));
            }
        }

        private void AddAutopilotApp(string entry)
        {
            string displayName = Path.GetFileName(entry.Trim());
            string processName = Path.GetFileNameWithoutExtension(displayName);
            if (displayName.Length == 0 || processName.Length == 0)
            {
                return;
            }

            string currentExecutable = Path.GetFileNameWithoutExtension(
                Environment.ProcessPath ?? "");
            if (string.Equals(processName, currentExecutable,
                StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            settings.AutopilotWhitelist ??= new List<string>();
            bool exists = settings.AutopilotWhitelist.Any(existing =>
                !string.IsNullOrWhiteSpace(existing) &&
                string.Equals(
                    Path.GetFileNameWithoutExtension(existing.Trim()),
                    processName,
                    StringComparison.OrdinalIgnoreCase));

            if (!exists)
            {
                settings.AutopilotWhitelist.Add(displayName);
                SettingsService.Instance.Save();
                RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
            }
        }

        private async void RefreshRunningApps()
        {
            if (CmbRunningApps == null || _isClosed)
            {
                return;
            }

            string? selectedProcess = (CmbRunningApps.SelectedItem as RunningAppOption)
                ?.ProcessName;
            int generation = ++_runningAppsGeneration;

            List<RunningAppOption> list;
            try
            {
                list = await Task.Run(CollectRunningApps);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Running app enumeration error: {ex.Message}");
                return;
            }

            if (_isClosed || generation != _runningAppsGeneration || CmbRunningApps == null)
            {
                return;
            }

            CmbRunningApps.ItemsSource = list;

            if (selectedProcess != null)
            {
                CmbRunningApps.SelectedItem = list.FirstOrDefault(app =>
                    string.Equals(app.ProcessName, selectedProcess,
                        StringComparison.OrdinalIgnoreCase));
            }

            if (CmbRunningApps.SelectedItem == null && list.Count > 0)
            {
                CmbRunningApps.SelectedIndex = 0;
            }

            if (CmbBgTrimRunningApps != null)
            {
                string? selectedBg = (CmbBgTrimRunningApps.SelectedItem as RunningAppOption)?.ProcessName;
                CmbBgTrimRunningApps.ItemsSource = list;
                if (selectedBg != null)
                {
                    CmbBgTrimRunningApps.SelectedItem = list.FirstOrDefault(app =>
                        string.Equals(app.ProcessName, selectedBg, StringComparison.OrdinalIgnoreCase));
                }
                if (CmbBgTrimRunningApps.SelectedItem == null && list.Count > 0)
                {
                    CmbBgTrimRunningApps.SelectedIndex = 0;
                }
            }
        }

        private static List<RunningAppOption> CollectRunningApps()
        {
            var apps = new Dictionary<string, RunningAppOption>(
                StringComparer.OrdinalIgnoreCase);

            Process[] processes;
            try
            {
                processes = Process.GetProcesses();
            }
            catch
            {
                return new List<RunningAppOption>();
            }

            try
            {
                foreach (var process in processes)
                {
                    if (process == null)
                    {
                        continue;
                    }

                    try
                    {
                        if (process.Id == Environment.ProcessId)
                        {
                            continue;
                        }

                        string title = process.MainWindowTitle;
                        if (string.IsNullOrWhiteSpace(title))
                        {
                            continue;
                        }

                        string processName = process.ProcessName;
                        if (string.IsNullOrWhiteSpace(processName) ||
                            apps.ContainsKey(processName))
                        {
                            continue;
                        }

                        if (title.Length > 64)
                        {
                            title = title[..61] + "...";
                        }

                        apps[processName] = new RunningAppOption
                        {
                            ProcessName = processName,
                            DisplayName = $"{processName} - {title}"
                        };
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    catch (System.ComponentModel.Win32Exception)
                    {
                    }
                    finally
                    {
                        process.Dispose();
                    }
                }
            }
            finally
            {
                foreach (var process in processes)
                {
                    process.Dispose();
                }
            }

            return apps.Values
                .OrderBy(app => app.ProcessName, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        private sealed class RunningAppOption
        {
            public string ProcessName { get; init; } = "";
            public string DisplayName { get; init; } = "";
        }

        private void Tab_Checked(object sender, RoutedEventArgs e)
        {
            if (PanelGeneral == null) return;

            MemoryTrimService.Instance.PauseForInteraction();
            SettingsContentScroll?.ScrollToTop();
            PanelGeneral.Visibility = Visibility.Collapsed;
            PanelView.Visibility = Visibility.Collapsed;
            PanelOverlay.Visibility = Visibility.Collapsed;
            PanelCpu.Visibility = Visibility.Collapsed;
            PanelMemory.Visibility = Visibility.Collapsed;
            PanelDisk.Visibility = Visibility.Collapsed;
            PanelGpu.Visibility = Visibility.Collapsed;
            PanelAutopilot.Visibility = Visibility.Collapsed;
            PanelAbout.Visibility = Visibility.Collapsed;

            if (TabGeneral.IsChecked == true) PanelGeneral.Visibility = Visibility.Visible;
            else if (TabView.IsChecked == true)
            {
                PanelView.Visibility = Visibility.Visible;
                UpdateTrayBadgeSampleTexts();
                UpdateFrameColorSwatchesUi();
            }
            else if (TabOverlay.IsChecked == true) PanelOverlay.Visibility = Visibility.Visible;
            else if (TabCpu.IsChecked == true) PanelCpu.Visibility = Visibility.Visible;
            else if (TabMemory.IsChecked == true)
            {
                PanelMemory.Visibility = Visibility.Visible;
                UpdateTrayBadgeSampleTexts();
            }
            else if (TabDisk.IsChecked == true)
            {
                PanelDisk.Visibility = Visibility.Visible;
                RefreshDiskDriveListSafely();
            }
            else if (TabGpu.IsChecked == true)
            {
                PanelGpu.Visibility = Visibility.Visible;
                RefreshGpuOptionsSafely();
            }
            else if (TabAutopilot.IsChecked == true)
            {
                PanelAutopilot.Visibility = Visibility.Visible;
                RefreshRunningApps();
            }
            else if (TabAbout.IsChecked == true)
            {
                PanelAbout.Visibility = Visibility.Visible;
                OnUpdateStatusChanged();
            }
        }

        private void SettingChanged(object sender, RoutedEventArgs e)
        {
            if (_isBinding) return;
            SaveUiIntoSettings();
            UpdateNotificationControlStates();
        }

        private void ViewVisibility_Changed(object sender, RoutedEventArgs e)
        {
            if (_isBinding || _isClosed)
            {
                return;
            }

            bool previous = _isBinding;
            _isBinding = true;
            try
            {
                if (ReferenceEquals(sender, ChkShowCpuGraphView))
                {
                    SetChecked(ChkShowCpuGraph, ChkShowCpuGraphView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowCpuClockView))
                {
                    SetChecked(ChkShowCpuClock, ChkShowCpuClockView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowDiskTempView))
                {
                    SetChecked(ChkShowDiskTemp, ChkShowDiskTempView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowCpuBaseSpeedView))
                {
                    SetChecked(ChkShowCpuBaseSpeed, ChkShowCpuBaseSpeedView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkQuickShowOverlayView))
                {
                    SetChecked(ChkShowOverlayRow, ChkQuickShowOverlayView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowCpuLoadView))
                {
                    SetChecked(ChkShowCpuLoad, ChkShowCpuLoadView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowCpuPowerView))
                {
                    SetChecked(ChkShowCpuPower, ChkShowCpuPowerView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowGpuTempView))
                {
                    SetChecked(ChkShowGpuTemp, ChkShowGpuTempView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowGpuPowerView))
                {
                    SetChecked(ChkShowGpuPower, ChkShowGpuPowerView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowGpuLoadView))
                {
                    SetChecked(ChkShowGpuLoad, ChkShowGpuLoadView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowGpuNameView))
                {
                    SetChecked(ChkShowGpuName, ChkShowGpuNameView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowGpuHotspotView))
                {
                    SetChecked(ChkShowGpuHotspot, ChkShowGpuHotspotView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowGpuVramView))
                {
                    SetChecked(ChkShowGpuVram, ChkShowGpuVramView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowGpuFanView))
                {
                    SetChecked(ChkShowGpuFan, ChkShowGpuFanView.IsChecked == true);
                }
                else if (ReferenceEquals(sender, ChkShowGpuDetailsView))
                {
                    SetChecked(ChkShowGpuDetails, ChkShowGpuDetailsView.IsChecked == true);
                }
            }
            finally
            {
                _isBinding = previous;
            }

            SaveUiIntoSettings();
        }

        private void SyncDashboardVisibilityCheckboxes()
        {
            var s = SettingsService.Instance.Current;
            bool previous = _isBinding;
            _isBinding = true;
            try
            {
                SetChecked(ChkShowHeroCard, s.ShowHeroCard);
                SetChecked(ChkShowCpuGraph, s.ShowCpuGraph);
                SetChecked(ChkShowCpuGraphView, s.ShowCpuGraph);
                SetChecked(ChkShowCoolingModeRow, s.ShowCoolingModeRow);
                SetChecked(ChkShowAppBorder, s.ShowAppBorder);
                SetChecked(ChkShowQuickActionsRow, s.ShowQuickActionsRow);

                SetChecked(ChkShowCpuClock, s.ShowCpuClock);
                SetChecked(ChkShowCpuClockView, s.ShowCpuClock);
                SetChecked(ChkShowRamRow, s.ShowRamRow);
                SetChecked(ChkShowGpuRow, s.ShowGpuRow);
                SetChecked(ChkShowDiskTemp, s.ShowDiskTemp);
                SetChecked(ChkShowDiskTempView, s.ShowDiskTemp);
                SetChecked(ChkShowOverlayRow, s.ShowOverlayRow);
                SetChecked(ChkShowActiveUtilityBar, s.ShowActiveUtilityBar);

                SetChecked(ChkShowCpuBaseSpeed, s.ShowCpuBaseSpeed);
                SetChecked(ChkShowCpuBaseSpeedView, s.ShowCpuBaseSpeed);
                SetChecked(ChkShowCpuLoad, s.ShowCpuLoad);
                SetChecked(ChkShowCpuLoadView, s.ShowCpuLoad);
                SetChecked(ChkShowCpuPower, s.ShowCpuPower);
                SetChecked(ChkShowCpuPowerView, s.ShowCpuPower);
                SetChecked(ChkShowGpuTemp, s.ShowGpuTemp);
                SetChecked(ChkShowGpuTempView, s.ShowGpuTemp);
                SetChecked(ChkShowGpuPower, s.ShowGpuPower);
                SetChecked(ChkShowGpuPowerView, s.ShowGpuPower);
                SetChecked(ChkShowGpuLoad, s.ShowGpuLoad);
                SetChecked(ChkShowGpuLoadView, s.ShowGpuLoad);
                SetChecked(ChkShowGpuName, s.ShowGpuName);
                SetChecked(ChkShowGpuNameView, s.ShowGpuName);
                SetChecked(ChkShowGpuHotspot, s.ShowGpuHotspot);
                SetChecked(ChkShowGpuHotspotView, s.ShowGpuHotspot);
                SetChecked(ChkShowGpuVram, s.ShowGpuVram);
                SetChecked(ChkShowGpuVramView, s.ShowGpuVram);
                SetChecked(ChkShowGpuFan, s.ShowGpuFan);
                SetChecked(ChkShowGpuFanView, s.ShowGpuFan);
                SetChecked(ChkShowGpuDetails, s.ShowGpuDetails);
                SetChecked(ChkShowGpuDetailsView, s.ShowGpuDetails);
            }
            finally
            {
                _isBinding = previous;
            }
        }

        private static void SetChecked(CheckBox box, bool value)
        {
            if (box.IsChecked != value)
            {
                box.IsChecked = value;
            }
        }

        private void TimerResolutionOption_Changed(object sender, SelectionChangedEventArgs e)
        {
            if (_isBinding)
            {
                return;
            }

            SaveUiIntoSettings();
            RefreshTimerResolutionUi();
        }

        private void ChkAutoStandbyPurge_Changed(object sender, RoutedEventArgs e)
        {
            UpdateAutoPurgeControls();
            if (!_isBinding)
            {
                SaveUiIntoSettings();
            }
        }

        private void ChkAutoBgTrimDuringGames_Changed(object sender, RoutedEventArgs e)
        {
            if (!_isBinding)
            {
                SaveUiIntoSettings();
                UpdateMemoryOverview();
            }
        }

        private void SldAutoPurgeThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            UpdateAutoPurgeValueLabels();
            if (!_isBinding && !_isClosed)
            {
                SaveUiIntoSettings();
            }
        }

        private void UpdateAutoPurgeControls()
        {
            if (PnlAutoPurgeOptions != null)
            {
                PnlAutoPurgeOptions.IsEnabled = ChkAutoStandbyPurge.IsChecked == true;
            }

            UpdateAutoPurgeValueLabels();
        }

        private void UpdateAutoPurgeValueLabels()
        {
            if (TxtAutoPurgeFree == null ||
                TxtAutoPurgeStandby == null ||
                TxtAutoPurgeCooldown == null ||
                SldAutoPurgeFree == null ||
                SldAutoPurgeStandby == null ||
                SldAutoPurgeCooldown == null)
            {
                return;
            }

            TxtAutoPurgeFree.Text = $"{(int)Math.Round(SldAutoPurgeFree.Value)} MB";
            TxtAutoPurgeStandby.Text = $"{(int)Math.Round(SldAutoPurgeStandby.Value)} MB";
            TxtAutoPurgeCooldown.Text = LocalizationService.Format(
                "Settings_AutoPurgeMinShort",
                (int)Math.Round(SldAutoPurgeCooldown.Value));
        }

        private void UpdateMemoryOverview()
        {
            if (TxtMemInUse == null || TxtMemStandby == null || TxtMemFree == null)
            {
                return;
            }

            if (!MemoryTelemetryService.TryReadBreakdown(out var memory))
            {
                string unavailable = LocalizationService.Get("Settings_MemoryUnavailable");
                TxtMemInUse.Text = unavailable;
                TxtMemStandby.Text = unavailable;
                TxtMemFree.Text = unavailable;
                return;
            }

            TxtMemInUse.Text = MemoryTelemetryService.FormatBytes(memory.InUseBytes);
            if (memory.HasPageListBreakdown)
            {
                TxtMemStandby.Text = MemoryTelemetryService.FormatBytes(memory.StandbyBytes);
                TxtMemFree.Text = MemoryTelemetryService.FormatBytes(memory.FreeBytes);
            }
            else
            {
                string unavailable = LocalizationService.Get("Settings_MemoryUnavailable");
                TxtMemStandby.Text = unavailable;
                TxtMemFree.Text = unavailable;
            }

            if (TxtMemBgTrimStatus != null)
            {
                var bg = StandbyPurgeService.Instance.GetBackgroundTrimStatus();
                bool hasGame = bg.AutopilotActive && !string.IsNullOrWhiteSpace(bg.ActiveGameProcess);
                if (!bg.Enabled)
                {
                    TxtMemBgTrimStatus.Text = LocalizationService.Get("Settings_MemBgTrimOff");
                }
                else if (hasGame && bg.LastAttemptUtc.HasValue && bg.LastTrimmedCount > 0)
                {
                    TxtMemBgTrimStatus.Text = LocalizationService.Format(
                        "Settings_MemBgTrimActiveGameLast",
                        bg.ActiveGameProcess,
                        MemoryTelemetryService.FormatBytes(bg.LastFreedBytes),
                        bg.LastTrimmedCount);
                }
                else if (hasGame)
                {
                    TxtMemBgTrimStatus.Text = LocalizationService.Format(
                        "Settings_MemBgTrimActiveGame",
                        bg.ActiveGameProcess);
                }
                else if (bg.LastAttemptUtc.HasValue && bg.LastTrimmedCount > 0)
                {
                    TxtMemBgTrimStatus.Text = LocalizationService.Format(
                        "Settings_MemBgTrimLast",
                        MemoryTelemetryService.FormatBytes(bg.LastFreedBytes),
                        bg.LastTrimmedCount);
                }
                else
                {
                    TxtMemBgTrimStatus.Text = LocalizationService.Get("Settings_MemBgTrimActive");
                }
            }
        }

        private void RefreshBgTrimExclusions()
        {
            if (PnlBgTrimExclusions == null || TxtBgTrimExclusionsEmpty == null)
            {
                return;
            }

            PnlBgTrimExclusions.Children.Clear();
            var list = SettingsService.Instance.Current.BackgroundTrimExclusions ?? new List<string>();
            var entries = list.Where(entry => !string.IsNullOrWhiteSpace(entry)).ToList();
            TxtBgTrimExclusionsEmpty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            foreach (string entry in entries)
            {
                var row = new Border
                {
                    BorderBrush = ThemeService.GetBrush("BorderBrush"),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(6, 4, 4, 4)
                };

                var rowGrid = new Grid();
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var label = new TextBlock
                {
                    Text = entry,
                    Foreground = ThemeService.GetBrush("TextPrimaryBrush"),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(label, 0);
                rowGrid.Children.Add(label);

                var removeBtn = new Button
                {
                    Content = "✕",
                    Tag = entry,
                    Padding = new Thickness(6, 1, 6, 1),
                    FontSize = 11,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Foreground = ThemeService.GetBrush("TextMutedBrush"),
                    Cursor = Cursors.Hand
                };
                removeBtn.Click += (_, _) =>
                {
                    var current = SettingsService.Instance.Current.BackgroundTrimExclusions;
                    if (current != null)
                    {
                        current.RemoveAll(item => string.Equals(item, entry, StringComparison.OrdinalIgnoreCase));
                        SettingsService.Instance.Save();
                        RefreshBgTrimExclusions();
                    }
                };
                Grid.SetColumn(removeBtn, 1);
                rowGrid.Children.Add(removeBtn);

                row.Child = rowGrid;
                PnlBgTrimExclusions.Children.Add(row);
            }
        }

        private void AddBgTrimExclusion(string? entry)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                return;
            }

            string trimmed = entry.Trim().Trim('"');
            string clean;
            try
            {
                clean = Path.GetFileNameWithoutExtension(trimmed).Trim();
            }
            catch
            {
                clean = trimmed;
            }

            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean[..^4].Trim();
            }

            if (string.IsNullOrWhiteSpace(clean))
            {
                return;
            }

            string currentExecutable = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "");
            if (string.Equals(clean, currentExecutable, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            settings.BackgroundTrimExclusions ??= new List<string>();
            if (!settings.BackgroundTrimExclusions.Any(existing =>
                    string.Equals(existing, clean, StringComparison.OrdinalIgnoreCase)))
            {
                settings.BackgroundTrimExclusions.Add(clean);
                SettingsService.Instance.Save();
                RefreshBgTrimExclusions();
            }
        }

        private void UpdateThermalShieldLabels()
        {
            if (TxtThermalShieldCpu != null && SldThermalShieldCpu != null)
                TxtThermalShieldCpu.Text = $"{(int)Math.Round(SldThermalShieldCpu.Value)}°C";
            if (TxtThermalShieldGpu != null && SldThermalShieldGpu != null)
                TxtThermalShieldGpu.Text = $"{(int)Math.Round(SldThermalShieldGpu.Value)}°C";
            if (TxtThermalShieldSustain != null && SldThermalShieldSustain != null)
                TxtThermalShieldSustain.Text = $"{(int)Math.Round(SldThermalShieldSustain.Value)}s";
        }

        private void SldThermalShield_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            UpdateThermalShieldLabels();
            if (!_isBinding)
            {
                SettingChanged(sender, e);
            }
        }

        private void BtnExportPreset_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Title = LocalizationService.Get("Settings_PresetExport"),
                Filter = "CryoTray Preset (*.json)|*.json",
                FileName = $"cryotray-preset-{DateTime.Now:yyyyMMdd}.json"
            };
            if (dlg.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                PresetShareService.ExportToFile(dlg.FileName, SettingsService.Instance.Current, "Custom Preset");
                MessageBox.Show(this, $"Exported: {dlg.FileName}", "CryoTray", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "CryoTray", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnImportPreset_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = LocalizationService.Get("Settings_PresetImport"),
                Filter = "CryoTray Preset (*.json)|*.json"
            };
            if (dlg.ShowDialog(this) != true)
            {
                return;
            }

            try
            {
                var preset = PresetShareService.ImportFromFile(dlg.FileName);
                if (preset == null)
                {
                    return;
                }

                PresetShareService.ApplyToSettings(preset, SettingsService.Instance.Current);
                SettingsService.Instance.Save();
                _isBinding = true;
                LoadSettingsIntoUI();
                _isBinding = false;
                MessageBox.Show(this, $"Imported: {preset.PresetName}", "CryoTray", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "CryoTray", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void RefreshGameMemProfileTargets()
        {
            if (CmbGameMemTarget == null)
            {
                return;
            }

            string? prev = CmbGameMemTarget.SelectedItem as string;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var s = SettingsService.Instance.Current;
            foreach (string app in s.AutopilotWhitelist)
            {
                if (!string.IsNullOrWhiteSpace(app)) names.Add(app.Trim());
            }
            if (s.GameMemoryProfiles != null)
            {
                foreach (string key in s.GameMemoryProfiles.Keys)
                {
                    if (!string.IsNullOrWhiteSpace(key)) names.Add(key.Trim());
                }
            }

            var list = names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
            CmbGameMemTarget.ItemsSource = list;
            if (!string.IsNullOrWhiteSpace(prev) && list.Contains(prev))
            {
                CmbGameMemTarget.SelectedItem = prev;
            }
            else if (list.Count > 0)
            {
                CmbGameMemTarget.SelectedIndex = 0;
            }
            LoadSelectedGameMemProfile();
        }

        private void LoadSelectedGameMemProfile()
        {
            if (CmbGameMemTarget == null || CmbGameMemBgTrim == null || CmbGameMemAutoPurge == null || TxtGameMemExclusions == null)
            {
                return;
            }

            string? target = CmbGameMemTarget.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(target) ||
                !StandbyPurgeService.TryGetGameMemoryProfile(SettingsService.Instance.Current, target, out var profile))
            {
                SelectComboByTag(CmbGameMemBgTrim, "default");
                SelectComboByTag(CmbGameMemAutoPurge, "default");
                TxtGameMemExclusions.Text = "";
                return;
            }

            SelectComboByTag(CmbGameMemBgTrim, profile.BgTrimEnabled.HasValue ? (profile.BgTrimEnabled.Value ? "on" : "off") : "default");
            SelectComboByTag(CmbGameMemAutoPurge, profile.AutoPurgeEnabled.HasValue ? (profile.AutoPurgeEnabled.Value ? "on" : "off") : "default");
            TxtGameMemExclusions.Text = profile.ExtraExclusions != null ? string.Join(", ", profile.ExtraExclusions) : "";
        }

        private void CmbGameMemTarget_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            LoadSelectedGameMemProfile();
        }

        private void BtnSaveGameMemProfile_Click(object sender, RoutedEventArgs e)
        {
            string? target = CmbGameMemTarget?.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(target))
            {
                return;
            }

            string bgTag = ReadComboTag(CmbGameMemBgTrim, "default");
            string purgeTag = ReadComboTag(CmbGameMemAutoPurge, "default");
            var exclusions = (TxtGameMemExclusions?.Text ?? "")
                .Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(x => x.Trim())
                .Where(x => !string.IsNullOrWhiteSpace(x))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var s = SettingsService.Instance.Current;
            s.GameMemoryProfiles ??= new Dictionary<string, GameMemoryProfile>(StringComparer.OrdinalIgnoreCase);
            if (bgTag == "default" && purgeTag == "default" && exclusions.Count == 0)
            {
                s.GameMemoryProfiles.Remove(target);
            }
            else
            {
                s.GameMemoryProfiles[target] = new GameMemoryProfile
                {
                    BgTrimEnabled = bgTag == "on" ? true : (bgTag == "off" ? false : null),
                    AutoPurgeEnabled = purgeTag == "on" ? true : (purgeTag == "off" ? false : null),
                    ExtraExclusions = exclusions
                };
            }

            SettingsService.Instance.Save();
            MessageBox.Show(this, $"Saved profile for {target}.", "CryoTray", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void BtnQuickExclude_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string procName && !string.IsNullOrWhiteSpace(procName))
            {
                AddBgTrimExclusion(procName);
            }
        }

        private void AddBgTrimExclusionFromInput()
        {
            if (TxtBgTrimExclusionInput == null)
            {
                return;
            }

            AddBgTrimExclusion(TxtBgTrimExclusionInput.Text);
            TxtBgTrimExclusionInput.Text = string.Empty;
        }

        private void BtnAddBgTrimRunningApp_Click(object sender, RoutedEventArgs e)
        {
            if (CmbBgTrimRunningApps?.SelectedItem is RunningAppOption runningApp)
            {
                AddBgTrimExclusion(runningApp.ProcessName);
            }
        }

        private void BtnBrowseBgTrimApp_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = LocalizationService.Get("Settings_AutopilotBrowseTitle"),
                Filter = LocalizationService.Get("Common_ExeFilter"),
                CheckFileExists = true,
                Multiselect = false
            };

            if (dialog.ShowDialog() == true)
            {
                AddBgTrimExclusion(dialog.FileName);
            }
        }

        private void BtnAddBgTrimExclusion_Click(object sender, RoutedEventArgs e)
        {
            AddBgTrimExclusionFromInput();
        }

        private void TxtBgTrimExclusionInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                AddBgTrimExclusionFromInput();
                e.Handled = true;
            }
        }

        private void RefreshAutoPurgeStatus()
        {
            if (TxtAutoPurgeStatus == null)
            {
                return;
            }

            if (RecentGamesPanel != null && TxtRecentGameSessions != null)
            {
                string recentSummary = GameSessionHistoryService.Instance.FormatRecentSummary();
                if (string.IsNullOrEmpty(recentSummary))
                {
                    RecentGamesPanel.Visibility = Visibility.Collapsed;
                }
                else
                {
                    TxtRecentGameSessions.Text = recentSummary;
                    RecentGamesPanel.Visibility = Visibility.Visible;
                }
            }

            var status = StandbyPurgeService.Instance.GetStatus();
            if (!status.Enabled)
            {
                TxtAutoPurgeStatus.Text = LocalizationService.Get("Settings_AutoPurgeStatusDisabled");
                return;
            }

            if (!status.LastAttemptUtc.HasValue)
            {
                if (MemoryTelemetryService.TryReadBreakdown(out var memory) && memory.HasPageListBreakdown)
                {
                    TxtAutoPurgeStatus.Text = LocalizationService.Format(
                        "Settings_AutoPurgeStatusWatching",
                        MemoryTelemetryService.FormatBytes(memory.FreeBytes),
                        MemoryTelemetryService.FormatBytes(memory.StandbyBytes));
                }
                else
                {
                    TxtAutoPurgeStatus.Text = LocalizationService.Get("Settings_AutoPurgeStatusWatchingUnavailable");
                }
                return;
            }

            if (!status.LastSucceeded)
            {
                TxtAutoPurgeStatus.Text = LocalizationService.Get("Settings_AutoPurgeStatusFailed");
                return;
            }

            int minutes = Math.Max(0, (int)(DateTime.UtcNow - status.LastAttemptUtc.Value).TotalMinutes);
            string baseText = minutes < 1
                ? LocalizationService.Format(
                    "Settings_AutoPurgeStatusJustNow",
                    MemoryTelemetryService.FormatBytes(status.LastFreedBytes))
                : LocalizationService.Format(
                    "Settings_AutoPurgeStatusLast",
                    minutes,
                    MemoryTelemetryService.FormatBytes(status.LastFreedBytes));
            long totalOps = StandbyPurgeService.Instance.TotalBgTrimCount +
                            StandbyPurgeService.Instance.TotalAutoPurgeCount;
            ulong totalBytes = StandbyPurgeService.Instance.TotalBgTrimFreedBytes +
                               StandbyPurgeService.Instance.TotalAutoPurgeFreedBytes;
            TxtAutoPurgeStatus.Text = totalOps > 0
                ? baseText + LocalizationService.Format(
                    "Settings_AutoPurgeSessionSuffix",
                    totalOps,
                    MemoryTelemetryService.FormatBytes(totalBytes))
                : baseText;
        }

        private void BtnClearRecentGames_Click(object sender, RoutedEventArgs e)
        {
            GameSessionHistoryService.Instance.Clear();
            RefreshAutoPurgeStatus();
        }

        private void RefreshTimerResolutionUi()
        {
            if (TxtTimerStatus == null)
            {
                return;
            }

            var status = TimerResolutionService.Instance.GetStatus();
            string current = FormatTimerResolution(status.CurrentMs);
            string requested = status.IsHolding && status.RequestedMs.HasValue
                ? LocalizationService.Format(
                    "Settings_TimerRequestedActive",
                    FormatTimerResolution(status.RequestedMs.Value))
                : LocalizationService.Get("Settings_TimerRequestedOff");
            TxtTimerStatus.Text = LocalizationService.Format(
                "Settings_TimerStatus",
                current,
                requested);

            if (BdrTimerPaused != null)
            {
                BdrTimerPaused.Visibility = status.IsPausedOnBattery
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (PnlTimerGlobalNotice != null && BtnTimerGlobalToggle != null && TxtTimerGlobalNotice != null)
            {
                PnlTimerGlobalNotice.Visibility = status.IsWindows11
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                if (status.IsWindows11)
                {
                    TxtTimerGlobalNotice.Text = LocalizationService.Get(
                        status.GlobalRequestsEnabled
                            ? "Settings_TimerGlobalEnabled"
                            : "Settings_TimerGlobalNotice");
                    BtnTimerGlobalToggle.Content = LocalizationService.Get(
                        status.GlobalRequestsEnabled
                            ? "Settings_TimerGlobalRevertButton"
                            : "Settings_TimerGlobalEnableButton");
                }
            }
        }

        private static string FormatTimerResolution(double milliseconds)
        {
            return double.IsNaN(milliseconds) || double.IsInfinity(milliseconds)
                ? LocalizationService.Get("Settings_TimerQueryUnavailable")
                : $"{milliseconds.ToString("0.000", CultureInfo.InvariantCulture)} ms";
        }

        private void BtnTimerGlobalToggle_Click(object sender, RoutedEventArgs e)
        {
            bool enable = !TimerResolutionService.IsGlobalRequestsEnabled();
            string question = LocalizationService.Get(
                enable
                    ? "Settings_TimerGlobalConfirmEnable"
                    : "Settings_TimerGlobalConfirmRevert");
            if (MessageBox.Show(
                    this,
                    question,
                    LocalizationService.Get("Settings_TimerTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning) != MessageBoxResult.Yes)
            {
                return;
            }

            if (!TimerResolutionService.TrySetGlobalRequestsEnabled(enable, out string error))
            {
                MessageBox.Show(
                    this,
                    LocalizationService.Format("Settings_TimerGlobalFailed", error),
                    LocalizationService.Get("Settings_TimerTitle"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            RefreshTimerResolutionUi();
            MessageBox.Show(
                this,
                LocalizationService.Get("Settings_TimerGlobalReboot"),
                LocalizationService.Get("Settings_TimerTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void CmbKeepAwake_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isBinding || _isUpdatingKeepAwakeCombo)
            {
                return;
            }

            string tag = ReadComboTag(CmbKeepAwake, "Off");
            if (tag == "Off")
            {
                KeepAwakeService.Instance.Stop();
                RefreshKeepAwakeUi();
                return;
            }

            var app = System.Windows.Application.Current as App;
            if (tag == "Custom")
            {
                TimeSpan? duration = app?.PromptKeepAwakeDuration();
                if (!duration.HasValue)
                {
                    SyncKeepAwakeComboFromService();
                    return;
                }

                if (!KeepAwakeService.Instance.StartTimed(duration.Value))
                {
                    MessageBox.Show(
                        this,
                        LocalizationService.Get("KeepAwake_StartFailed"),
                        LocalizationService.Get("Settings_KeepAwakeTitle"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }

                SyncKeepAwakeComboFromService();
                RefreshKeepAwakeUi();
                return;
            }

            if (tag == "Indefinite")
            {
                if (app?.ConfirmKeepAwakeIndefinite() != true)
                {
                    SyncKeepAwakeComboFromService();
                    return;
                }

                KeepAwakeService.Instance.StartIndefinite();
                SyncKeepAwakeComboFromService();
                RefreshKeepAwakeUi();
                return;
            }

            if (int.TryParse(tag, NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) &&
                minutes > 0)
            {
                if (!KeepAwakeService.Instance.StartTimed(TimeSpan.FromMinutes(minutes)))
                {
                    MessageBox.Show(
                        this,
                        LocalizationService.Get("KeepAwake_StartFailed"),
                        LocalizationService.Get("Settings_KeepAwakeTitle"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Warning);
                }
            }

            SyncKeepAwakeComboFromService();
            RefreshKeepAwakeUi();
        }

        private void BtnStopKeepAwake_Click(object sender, RoutedEventArgs e)
        {
            KeepAwakeService.Instance.Stop();
            SyncKeepAwakeComboFromService();
            RefreshKeepAwakeUi();
        }

        private void SyncKeepAwakeComboFromService()
        {
            if (CmbKeepAwake == null)
            {
                return;
            }

            var status = KeepAwakeService.Instance.GetStatus();
            string tag = status.Mode switch
            {
                KeepAwakeMode.Indefinite => "Indefinite",
                KeepAwakeMode.Timed when status.Duration.HasValue =>
                    (int)Math.Round(status.Duration.Value.TotalMinutes) switch
                    {
                        15 => "15",
                        30 => "30",
                        60 => "60",
                        120 => "120",
                        _ => "Custom"
                    },
                _ => "Off"
            };

            _isUpdatingKeepAwakeCombo = true;
            try
            {
                SelectComboByTag(CmbKeepAwake, tag);
            }
            finally
            {
                _isUpdatingKeepAwakeCombo = false;
            }
        }

        private void RefreshKeepAwakeUi()
        {
            if (TxtKeepAwakeStatus == null || BtnStopKeepAwake == null)
            {
                return;
            }

            SyncKeepAwakeComboFromService();
            var status = KeepAwakeService.Instance.GetStatus();
            if (!status.IsActive)
            {
                TxtKeepAwakeStatus.Text = LocalizationService.Get("Settings_KeepAwakeStatusOff");
                BtnStopKeepAwake.Visibility = Visibility.Collapsed;
                return;
            }

            if (status.Mode == KeepAwakeMode.Indefinite)
            {
                TxtKeepAwakeStatus.Text = LocalizationService.Get("Settings_KeepAwakeActiveIndefinite");
            }
            else
            {
                TimeSpan remaining = status.Remaining ?? TimeSpan.Zero;
                TxtKeepAwakeStatus.Text = LocalizationService.Format(
                    "Settings_KeepAwakeActiveRemaining",
                    KeepAwakeService.FormatRemaining(remaining));
            }

            BtnStopKeepAwake.Visibility = Visibility.Visible;
        }

        private void OnKeepAwakeStatusChanged()
        {
            if (_isClosed || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed)
                {
                    RefreshKeepAwakeUi();
                }
            }));
        }

        private void OnTimerResolutionStatusChanged()
        {
            if (_isClosed || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed && PanelAutopilot.Visibility == Visibility.Visible)
                {
                    RefreshTimerResolutionUi();
                }
            }));
        }

        private void OnStandbyPurgeStatusChanged()
        {
            if (_isClosed || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed && PanelMemory.Visibility == Visibility.Visible)
                {
                    RefreshAutoPurgeStatus();
                }
            }));
        }

        private void SaveUiIntoSettings()
        {
            var s = SettingsService.Instance.Current;

            s.Language = CmbLanguage.SelectedIndex == 1 ? "العربية" : "English";
            s.Theme = CmbTheme.SelectedIndex == 1 ? "Light" : CmbTheme.SelectedIndex == 2 ? "System" : "Dark";
            if (CmbSeasonalTheme?.SelectedItem is ComboBoxItem seasonalItem && seasonalItem.Tag is string seasonalTag)
                s.SeasonalThemeMode = SeasonalThemeService.NormalizeMode(seasonalTag);
            s.TemperatureUnit = CmbTempUnits.SelectedIndex == 1 ? "Fahrenheit" : "Celsius";

            s.ShowComputerName = ChkShowComputerName.IsChecked == true;
            s.LaunchOnStartup = ChkLaunchStartup.IsChecked == true;
            s.LaunchInBackground = ChkLaunchBackground.IsChecked == true;
            s.EnableCoolingOnLaunch = ChkEnableCoolingOnLaunch.IsChecked == true;
            s.EnableCoolingOnBattery = ChkEnableCoolingOnBattery.IsChecked == true;
            s.DisableCoolingModeOnExit = ChkDisableCoolingOnExit.IsChecked == true;
            s.PinToTaskbar = ChkPinToTaskbar.IsChecked == true;
            s.AlwaysOnTop = ChkAlwaysOnTop.IsChecked == true;
            s.HideOnFocusLoss = ChkHideOnFocusLoss.IsChecked == true;
            s.EnableLiveTelemetryStream = ChkEnableLiveTelemetryStream.IsChecked == true;
            CmbLiveTelemetryMode.IsEnabled = s.EnableLiveTelemetryStream;
            if (CmbLiveTelemetryMode.SelectedItem is ComboBoxItem liveModeItem && liveModeItem.Tag is string liveModeTag)
                s.LiveTelemetryStreamMode = liveModeTag;
            s.KeepAwakeAllowDisplayOff = ChkKeepAwakeAllowDisplayOff.IsChecked == true;

            s.UseHotkey = ChkUseHotkey.IsChecked == true;
            s.HotkeyModifiers = _hotkeyModifiers;
            s.HotkeyKey = _hotkeyKey;
            s.DisableAllNotifications = ChkDisableAllNotifications.IsChecked == true;
            s.QuietHoursEnabled = ChkQuietHours.IsChecked == true;
            int quietStart = QuietHoursService.ParseTimeMinutes(TxtQuietStart.Text);
            int quietEnd = QuietHoursService.ParseTimeMinutes(TxtQuietEnd.Text);
            if (quietStart >= 0) s.QuietHoursStartMinutes = quietStart;
            if (quietEnd >= 0) s.QuietHoursEndMinutes = quietEnd;
            s.LowDiskSpaceAlertEnabled = ChkLowDiskAlert.IsChecked == true;
            s.MemoryPressureAlertEnabled = ChkMemoryPressureAlert.IsChecked == true;
            s.BatteryWearAlertEnabled = ChkBatteryWearAlert.IsChecked == true;
            s.BatteryWearAlertThresholdPercent = Math.Clamp(
                (int)Math.Round(SldBatteryWearThreshold.Value), 5, 50);
            s.MuteTemperatureAlerts = ChkMuteTemperatureAlerts.IsChecked == true;
            if (ChkAutoMuteAlertsInFullscreen != null)
            {
                s.AutoMuteAlertsInFullscreen = ChkAutoMuteAlertsInFullscreen.IsChecked == true;
            }
            s.FanHealthAlertsEnabled = ChkFanHealthAlerts.IsChecked == true;
            s.GpuDeltaAlertsEnabled = ChkGpuDeltaAlerts.IsChecked == true;
            s.GpuHotspotDeltaThresholdCelsius = (int)SldGpuDeltaThreshold.Value;
            s.StorageHealthAlertsEnabled = ChkStorageHealthAlerts.IsChecked == true;
            s.SensorDropoutLogEnabled = ChkSensorDropoutLog.IsChecked == true;
            s.PowerPlanDriftNoticeEnabled = ChkPowerPlanDriftNotice.IsChecked == true;
            s.ShowBatteryStatus = ChkShowBatteryStatus.IsChecked == true;
            s.AutomaticUpdateChecks = ChkAutomaticUpdates.IsChecked == true;
            s.AutoInstallUpdates = ChkAutoInstallUpdates.IsChecked == true;
            s.SaveRollbackOnUpdate = ChkSaveRollbackOnUpdate.IsChecked == true;
            s.UpdateChannel = ReadComboTag(CmbUpdateChannel, "Stable");

            s.ShowGpuBadge = ChkShowGpuBadge.IsChecked == true;
            s.GpuTrayWhiteDigits = RdoGpuWhiteDigits.IsChecked == true;
            s.ShowCpuBadge = ChkShowCpuBadge.IsChecked == true;
            s.CpuTrayWhiteDigits = RdoCpuWhiteDigits.IsChecked == true;
            s.SyncCpuTrayBadgeColor = ChkSyncCpuTrayColor.IsChecked == true;
            s.CpuTrayBadgeMetric = ReadTrayBadgeMetric(CmbCpuBadgeMetric);
            s.GpuTrayBadgeMetric = ReadTrayBadgeMetric(CmbGpuBadgeMetric);
            s.ShowRamBadge = ChkShowRamBadge.IsChecked == true;
            s.RamTrayWhiteDigits = RdoRamWhiteDigits.IsChecked == true;
            s.RamTrayBadgeColor = _ramBadgeColor;
            s.MergeTrayIcons = ChkMergeTrayIcons.IsChecked == true;
            s.CoolingOnFrameColor = _coolingOnFrameColor;
            s.CoolingOffFrameColor = _coolingOffFrameColor;
            s.AnchorToTray = ChkAnchorToTray.IsChecked == true;
            s.ShowRamRow = ChkShowRamRow.IsChecked == true;
            s.ShowHeroCard = ChkShowHeroCard.IsChecked == true;
            s.ShowCoolingModeRow = ChkShowCoolingModeRow.IsChecked == true;
            s.ShowAppBorder = ChkShowAppBorder.IsChecked == true;
            s.ShowQuickActionsRow = ChkShowQuickActionsRow.IsChecked == true;
            s.ShowGpuRow = ChkShowGpuRow.IsChecked == true;
            s.ShowActiveUtilityBar = ChkShowActiveUtilityBar.IsChecked == true;
            s.ShowOverlayRow = ChkShowOverlayRow.IsChecked == true;
            if (ChkQuickShowGameReady != null) s.ShowQuickGameReady = ChkQuickShowGameReady.IsChecked == true;
            if (ChkQuickShowAutoBoost != null) s.ShowQuickAutoBoost = ChkQuickShowAutoBoost.IsChecked == true;
            if (ChkQuickShowKeepAwake != null) s.ShowQuickKeepAwake = ChkQuickShowKeepAwake.IsChecked == true;
            s.ShowAutopilotRow = false;
            s.OverlayClickThrough = ChkOverlayClickThrough.IsChecked == true;
            if (ChkOverlayShowBorder != null) s.OverlayShowBorder = ChkOverlayShowBorder.IsChecked == true;
            if (CmbOverlayStyle?.SelectedItem is ComboBoxItem stItem && stItem.Tag is string stTag)
                s.OverlayStyle = stTag;
            if (CmbOverlayPosition?.SelectedItem is ComboBoxItem posItem && posItem.Tag is string posTag)
                s.OverlayPosition = posTag;
            if (ChkOverlayShowVram != null) s.OverlayShowVram = ChkOverlayShowVram.IsChecked == true;
            if (ChkOverlayShowPagefile != null) s.OverlayShowPagefile = ChkOverlayShowPagefile.IsChecked == true;
            if (ChkOverlayShowNet != null) s.OverlayShowNet = ChkOverlayShowNet.IsChecked == true;
            if (ChkOverlayShowSsd != null) s.OverlayShowSsd = ChkOverlayShowSsd.IsChecked == true;
            if (ChkOverlayShowCores != null) s.OverlayShowCores = ChkOverlayShowCores.IsChecked == true;
            if (ChkOverlayShowFreed != null) s.OverlayShowFreed = ChkOverlayShowFreed.IsChecked == true;
            if (ChkUseOverlayHotkey != null) s.UseOverlayHotkey = ChkUseOverlayHotkey.IsChecked == true;
            s.OverlayHotkeyModifiers = _overlayHotkeyModifiers;
            s.OverlayHotkeyKey = _overlayHotkeyKey;
            s.OverlayShowCpuTemp = ChkOverlayCpuTemp.IsChecked == true;
            s.OverlayShowCpuLoad = ChkOverlayCpuLoad.IsChecked == true;
            s.OverlayShowCpuPower = ChkOverlayCpuPower.IsChecked == true;
            s.OverlayShowCpuClock = ChkOverlayCpuClock.IsChecked == true;
            s.OverlayShowGpuTemp = ChkOverlayGpuTemp.IsChecked == true;
            s.OverlayShowGpuLoad = ChkOverlayGpuLoad.IsChecked == true;
            s.OverlayShowGpuPower = ChkOverlayGpuPower.IsChecked == true;
            s.OverlayShowRam = ChkOverlayShowRam.IsChecked == true;
            if (ChkOverlayShowBottleneckAlert != null) s.OverlayShowBottleneckAlert = ChkOverlayShowBottleneckAlert.IsChecked == true;
            s.OverlayOpacityPercent = (int)Math.Round(SldOverlayOpacity.Value);
            s.ShowCpuPower = ChkShowCpuPower.IsChecked == true;
            s.ShowGpuPower = ChkShowGpuPower.IsChecked == true;
            s.ShowGpuLoad = ChkShowGpuLoad.IsChecked == true;
            s.ShowGpuTemp = ChkShowGpuTemp.IsChecked == true;
            s.ShowGpuName = ChkShowGpuName.IsChecked == true;
            s.ShowGpuHotspot = ChkShowGpuHotspot.IsChecked == true;
            s.ShowGpuVram = ChkShowGpuVram.IsChecked == true;
            s.ShowGpuFan = ChkShowGpuFan.IsChecked == true;
            s.ShowGpuDetails = ChkShowGpuDetails.IsChecked == true;
            s.GpuGraphMetric = ReadGpuGraphMetric();
            s.ShowFanSpeeds = ChkShowFanSpeeds.IsChecked == true;

            s.ShowCpuClock = ChkShowCpuClock.IsChecked == true;
            s.ShowCpuBaseSpeed = ChkShowCpuBaseSpeed.IsChecked == true;
            s.ShowCpuLoad = ChkShowCpuLoad.IsChecked == true;
            s.LimitWatchEnabled = ChkLimitWatch.IsChecked == true;
            s.ShowCpuGraph = ChkShowCpuGraph.IsChecked == true;
            s.CpuGraphSmall = RdoCpuGraphSmall.IsChecked == true;
            s.CpuGraphTimeframeMinutes = ReadSelectedTimeframeMinutes(CmbCpuGraphTimeframe);
            s.DashboardLayoutPreset = DashboardLayoutPresets.Detect(s);
            SyncDashboardVisibilityCheckboxes();

            s.PreferredCoolingProfile = CmbCoolingProfile.SelectedItem is PowerProfileChoice coolingChoice
                ? coolingChoice.Key
                : PowerProfiles.CoolingKey;
            s.PreferredGamingProfile = CmbGamingProfile.SelectedItem is PowerProfileChoice gamingChoice
                ? gamingChoice.Key
                : PowerProfiles.BalancedKey;

            s.PerfBoostMode = CmbPerfBoostMode.SelectedIndex == 1 ? 1 : 0;
            s.MaxCpuThrottlePercent = (int)SldThrottle.Value;
            SaveSleepTimeoutsIntoSettings(s);

            s.RamFreeWorkingSets = ChkRamFreeWorkingSets.IsChecked == true;
            s.RamClearStandby = ChkRamClearStandby.IsChecked == true;
            s.RamClearClipboard = ChkRamClearClipboard.IsChecked == true;
            s.RamShowNotification = ChkRamShowNotification.IsChecked == true;
            s.AutoRamOptimizeEnabled = ChkAutoRamEnabled.IsChecked == true;
            s.AutoRamThresholdPercent = (int)Math.Round(SldAutoRamThreshold.Value);
            s.AutoRamCpuIdleOnly = ChkAutoRamCpuIdle.IsChecked == true;
            s.AutoRamIntervalHours = ReadSelectedAutoRamIntervalHours();
            s.UseRamHotkey = ChkUseRamHotkey.IsChecked == true;
            s.RamHotkeyModifiers = _ramHotkeyModifiers;
            s.RamHotkeyKey = _ramHotkeyKey;

            s.AutopilotEnabled = ChkAutopilotEnabled.IsChecked == true;
            s.AutopilotPauseOnFullscreen = ChkAutopilotFullscreen.IsChecked == true;
            s.AutopilotForegroundOnly = ChkAutopilotForegroundOnly.IsChecked == true;
            s.TimerResolutionMode = ReadComboTag(CmbTimerMode, "Off") switch
            {
                "AutopilotOnly" => "AutopilotOnly",
                "AlwaysOn" => "AlwaysOn",
                _ => "Off"
            };
            s.TimerResolutionHundredNs =
                ReadComboInt(CmbTimerTarget, 10000) == 5000 ? 5000 : 10000;
            s.TimerResolutionPauseOnBattery = ChkTimerPauseOnBattery.IsChecked == true;

            s.AutoStandbyPurgeEnabled = ChkAutoStandbyPurge.IsChecked == true;
            if (ChkAutoBgTrimDuringGames != null)
            {
                s.AutoBackgroundTrimDuringGamesEnabled = ChkAutoBgTrimDuringGames.IsChecked == true;
            }
            if (ChkAutoPauseBgTrimInGameReady != null)
            {
                s.AutoPauseBgTrimInGameReady = ChkAutoPauseBgTrimInGameReady.IsChecked == true;
            }
            if (ChkAutoProtectLauncherVoice != null)
            {
                s.AutoProtectGameLauncherAndVoice = ChkAutoProtectLauncherVoice.IsChecked == true;
            }
            s.AllowAutoPurgeDuringGames = ChkAutoPurgeDuringGames.IsChecked == true;
            s.AutoPurgeFreeRamThresholdMb = Math.Clamp((int)Math.Round(SldAutoPurgeFree.Value), 512, 8192);
            s.AutoPurgeStandbyThresholdMb = Math.Clamp((int)Math.Round(SldAutoPurgeStandby.Value), 1024, 32768);
            s.AutoPurgeCooldownMinutes = Math.Clamp((int)Math.Round(SldAutoPurgeCooldown.Value), 1, 60);
            if (ChkThermalShieldEnabled != null) s.AutoThermalShieldEnabled = ChkThermalShieldEnabled.IsChecked == true;
            if (SldThermalShieldCpu != null) s.AutoThermalShieldCpuTempC = Math.Clamp((int)Math.Round(SldThermalShieldCpu.Value), 70, 100);
            if (SldThermalShieldGpu != null) s.AutoThermalShieldGpuTempC = Math.Clamp((int)Math.Round(SldThermalShieldGpu.Value), 65, 95);
            if (SldThermalShieldSustain != null) s.AutoThermalShieldSustainSeconds = Math.Clamp((int)Math.Round(SldThermalShieldSustain.Value), 5, 120);

            s.HighTempThresholdCpu = (int)SldCpuThreshold.Value;
            s.ShowDiskTemp = ChkShowDiskTemp.IsChecked == true;
            s.HighTempThresholdDisk = (int)SldDiskThreshold.Value;
            s.HighTempThresholdGpu = (int)SldGpuThreshold.Value;
            s.PreferredGpuIdentifier = CmbPrimaryGpu?.SelectedValue as string ?? "";

            s.GpuReapplyPowerLimitOnStartup = ChkGpuReapplyOnStartup.IsChecked == true;

            s.DownloadTimerEnabled = ChkDownloadTimerEnabled.IsChecked == true;
            s.DownloadTimerAction = ReadComboTag(CmbDownloadTimerAction, "Sleep");
            s.DownloadTimerThresholdKbps = ReadComboInt(CmbDownloadTimerThreshold, 200);
            s.DownloadTimerQuietMinutes = ReadComboInt(CmbDownloadTimerQuiet, 5);
            s.DownloadTimerDiskGuard = ChkDownloadTimerDiskGuard.IsChecked == true;
            s.DownloadTimerWaitForStart = ChkDownloadTimerWaitForStart.IsChecked == true;

            if (_diskDriveRows.Count > 0)
            {
                s.ExcludedDrives ??= new List<string>();
                s.DiskGraphDrives ??= new List<string>();
                s.DiskGraphTimeframes ??= new Dictionary<string, int>();

                var renderedKeys = new HashSet<string>(_diskDriveRows.Select(r => r.Key), StringComparer.OrdinalIgnoreCase);
                s.ExcludedDrives.RemoveAll(k => renderedKeys.Contains(k));
                s.DiskGraphDrives.RemoveAll(k => renderedKeys.Contains(k));

                foreach (var row in _diskDriveRows)
                {
                    if (row.VisibleCheckBox.IsChecked != true)
                    {
                        s.ExcludedDrives.Add(row.Key);
                    }
                    if (row.GraphCheckBox.IsChecked == true)
                    {
                        s.DiskGraphDrives.Add(row.Key);
                    }
                    s.DiskGraphTimeframes[row.Key] = ReadSelectedTimeframeMinutes(row.TimeframeCombo);
                }
            }

            SettingsService.Instance.Save();
            SyncLayoutPresetSelection();

            // Reapply active CryoTray scheme settings without overriding Tray/Game Mode plans
            PowerPlanService.Instance.ReapplyActiveProfileValues();
        }

        private void SyncLayoutPresetSelection()
        {
            if (CmbLayoutPreset == null)
            {
                return;
            }

            bool previous = _isBinding;
            _isBinding = true;
            try
            {
                SelectComboByTag(CmbLayoutPreset, DashboardLayoutPresets.Detect(SettingsService.Instance.Current));
            }
            finally
            {
                _isBinding = previous;
            }
        }

        private void QuietHours_Changed(object sender, RoutedEventArgs e)
        {
            if (PnlQuietHours != null)
            {
                PnlQuietHours.IsEnabled = ChkQuietHours.IsChecked == true;
            }

            if (!_isBinding)
            {
                SaveUiIntoSettings();
            }
        }

        private void QuietHoursText_LostFocus(object sender, RoutedEventArgs e)
        {
            var s = SettingsService.Instance.Current;
            int start = QuietHoursService.ParseTimeMinutes(TxtQuietStart.Text);
            int end = QuietHoursService.ParseTimeMinutes(TxtQuietEnd.Text);
            TxtQuietStart.Text = QuietHoursService.FormatTime(start >= 0 ? start : s.QuietHoursStartMinutes);
            TxtQuietEnd.Text = QuietHoursService.FormatTime(end >= 0 ? end : s.QuietHoursEndMinutes);
            if (!_isBinding)
            {
                SaveUiIntoSettings();
            }
        }

        private void BatteryWearAlert_Changed(object sender, RoutedEventArgs e)
        {
            if (PnlBatteryWearThreshold != null)
            {
                PnlBatteryWearThreshold.IsEnabled = ChkBatteryWearAlert.IsChecked == true;
            }

            if (!_isBinding)
            {
                SaveUiIntoSettings();
            }
        }

        private void SldBatteryWearThreshold_ValueChanged(
            object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtBatteryWearThreshold != null)
            {
                TxtBatteryWearThreshold.Text = $"{(int)Math.Round(SldBatteryWearThreshold.Value)}%";
            }

            if (!_isBinding && !_isClosed)
            {
                SaveUiIntoSettings();
            }
        }

        private void CmbLayoutPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isBinding || _isClosed || CmbLayoutPreset.SelectedItem is not ComboBoxItem { Tag: string tag })
            {
                return;
            }

            if (string.Equals(tag, DashboardLayoutPresets.Custom, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var s = SettingsService.Instance.Current;
            DashboardLayoutPresets.Apply(s, tag);
            bool previous = _isBinding;
            _isBinding = true;
            try
            {
                ChkShowCpuPower.IsChecked = s.ShowCpuPower;
                ChkShowCpuClock.IsChecked = s.ShowCpuClock;
                ChkShowCpuBaseSpeed.IsChecked = s.ShowCpuBaseSpeed;
                ChkShowCpuLoad.IsChecked = s.ShowCpuLoad;
                ChkShowCpuGraph.IsChecked = s.ShowCpuGraph;
                RdoCpuGraphLarge.IsChecked = !s.CpuGraphSmall;
                RdoCpuGraphSmall.IsChecked = s.CpuGraphSmall;
                ChkShowRamRow.IsChecked = s.ShowRamRow;
                ChkShowHeroCard.IsChecked = s.ShowHeroCard;
                ChkShowCoolingModeRow.IsChecked = s.ShowCoolingModeRow;
            ChkShowAppBorder.IsChecked = s.ShowAppBorder;
                ChkShowQuickActionsRow.IsChecked = s.ShowQuickActionsRow;
                ChkShowGpuRow.IsChecked = s.ShowGpuRow;
                ChkShowActiveUtilityBar.IsChecked = s.ShowActiveUtilityBar;
                ChkShowOverlayRow.IsChecked = s.ShowOverlayRow;
            if (ChkQuickShowGameReady != null) ChkQuickShowGameReady.IsChecked = s.ShowQuickGameReady;
            if (ChkQuickShowAutoBoost != null) ChkQuickShowAutoBoost.IsChecked = s.ShowQuickAutoBoost;
            if (ChkQuickShowKeepAwake != null) ChkQuickShowKeepAwake.IsChecked = s.ShowQuickKeepAwake;
            if (ChkQuickShowOverlayView != null) ChkQuickShowOverlayView.IsChecked = s.ShowOverlayRow;
                ChkShowGpuPower.IsChecked = s.ShowGpuPower;
                ChkShowGpuLoad.IsChecked = s.ShowGpuLoad;
                ChkShowGpuTemp.IsChecked = s.ShowGpuTemp;
                ChkShowGpuName.IsChecked = s.ShowGpuName;
                ChkShowGpuHotspot.IsChecked = s.ShowGpuHotspot;
                ChkShowGpuVram.IsChecked = s.ShowGpuVram;
                ChkShowGpuFan.IsChecked = s.ShowGpuFan;
                ChkShowGpuDetails.IsChecked = s.ShowGpuDetails;
                ChkShowDiskTemp.IsChecked = s.ShowDiskTemp;
                ChkShowFanSpeeds.IsChecked = s.ShowFanSpeeds;
                UpdateCpuDisplayControlStates();
                UpdateDiskControlStates();
            }
            finally
            {
                _isBinding = previous;
            }

            SaveUiIntoSettings();
        }

        private void CmbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void CmbSeasonalTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding)
            {
                SaveUiIntoSettings();
            }

            if (CmbSeasonalTheme?.SelectedItem is ComboBoxItem item && item.Tag is string tag)
            {
                UpdateSeasonalActiveHint(tag);
            }
        }

        private void UpdateSeasonalActiveHint(string? mode)
        {
            if (TxtSeasonalActiveHint == null) return;
            var active = SeasonalThemeService.Resolve(mode);
            string labelKey = active switch
            {
                SeasonalThemeKind.Christmas => "Seasonal_Christmas",
                SeasonalThemeKind.NewYear => "Seasonal_NewYear",
                SeasonalThemeKind.Halloween => "Seasonal_Halloween",
                _ => "Seasonal_None"
            };
            string seasonLabel = LocalizationService.Get(labelKey);
            TxtSeasonalActiveHint.Text = LocalizationService.Format("Settings_SeasonalActiveNow", seasonLabel);
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            if (_isClosed)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                RefreshPowerProfileChoices();
                RefreshFanAliasListSafely();
                RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
                RefreshDiskDriveListSafely();
                RefreshHotkeyFeedback();
                RefreshRamHotkeyFeedback();
                UpdateSettingsSearchResults();
            }));
        }

        private void BtnOverlayPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string preset })
            {
                return;
            }

            _isBinding = true;
            try
            {
                bool gaming = string.Equals(preset, "Gaming", StringComparison.Ordinal);
                bool full = string.Equals(preset, "Full", StringComparison.Ordinal);

                ChkOverlayCpuTemp.IsChecked = true;
                ChkOverlayGpuTemp.IsChecked = true;
                ChkOverlayCpuLoad.IsChecked = gaming || full;
                ChkOverlayCpuClock.IsChecked = gaming || full;
                ChkOverlayGpuLoad.IsChecked = gaming || full;
                ChkOverlayShowRam.IsChecked = gaming || full;
                ChkOverlayCpuPower.IsChecked = full;
                ChkOverlayGpuPower.IsChecked = full;
            }
            finally
            {
                _isBinding = false;
            }

            SaveUiIntoSettings();
        }

        private void BtnTestAlert_Click(object sender, RoutedEventArgs e)
        {
            if (ChkDisableAllNotifications.IsChecked == true)
            {
                return;
            }

            (System.Windows.Application.Current as App)?.ShowTestNotification();
        }

        private void UpdateNotificationControlStates()
        {
            if (BtnTestAlert != null)
            {
                BtnTestAlert.IsEnabled = ChkDisableAllNotifications?.IsChecked != true;
            }

            if (TxtUpdateCadence != null)
            {
                TxtUpdateCadence.Visibility = ChkAutomaticUpdates?.IsChecked == true
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (ChkAutoInstallUpdates != null)
            {
                ChkAutoInstallUpdates.IsEnabled = ChkAutomaticUpdates?.IsChecked == true;
            }
        }

        internal void ApplyNotificationControlStatesForTest(bool automaticUpdates)
        {
            if (ChkAutomaticUpdates != null)
            {
                ChkAutomaticUpdates.IsChecked = automaticUpdates;
            }
            UpdateNotificationControlStates();
        }

        private void FanNamesToggle_Changed(object sender, RoutedEventArgs e)
        {
            bool expanded = FanNamesToggle.IsChecked == true;
            if (PnlFanNamesContent != null)
            {
                PnlFanNamesContent.Visibility = expanded
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (TxtFanNamesChevron != null)
            {
                TxtFanNamesChevron.Text = expanded ? "▾" : "›";
            }
        }

        private void ActivityToggle_Changed(object sender, RoutedEventArgs e)
        {
            bool expanded = ActivityToggle.IsChecked == true;
            if (PnlActivityContent != null)
            {
                PnlActivityContent.Visibility = expanded
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (TxtActivityChevron != null)
            {
                TxtActivityChevron.Text = expanded ? "▾" : "›";
            }
        }

        private void CmbTempUnits_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding)
            {
                SaveUiIntoSettings();
                UpdateThresholdLabels();
                UpdateTrayBadgeSampleTexts();
            }
        }

        private void ChkTrayBadge_Changed(object sender, RoutedEventArgs e)
        {
            UpdateTrayBadgeSampleTexts();
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void CmbTrayBadgeMetric_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isBinding)
            {
                return;
            }

            SaveUiIntoSettings();
            UpdateTrayBadgeSampleTexts();
        }

        private static void SelectTrayBadgeMetric(ComboBox? combo, string? value)
        {
            if (combo == null)
            {
                return;
            }

            string normalized = CryoTray.Tray.TrayIconManager.NormalizeBadgeMetric(value).ToString();
            foreach (var item in combo.Items)
            {
                if (item is ComboBoxItem comboItem &&
                    string.Equals(comboItem.Tag as string, normalized, StringComparison.Ordinal))
                {
                    combo.SelectedItem = comboItem;
                    return;
                }
            }

            combo.SelectedIndex = 0;
        }

        private static string ReadTrayBadgeMetric(ComboBox? combo)
        {
            return combo?.SelectedItem is ComboBoxItem item && item.Tag is string tag
                ? CryoTray.Tray.TrayIconManager.NormalizeBadgeMetric(tag).ToString()
                : "Temperature";
        }

        private void UpdateTrayBadgeSampleTexts()
        {
            if (TxtSampleGpuBlack == null || TxtSampleCpuOffBlack == null || TxtSampleRamBlack == null)
            {
                return;
            }

            if (PnlGpuBadgeDigits != null && ChkShowGpuBadge != null)
            {
                PnlGpuBadgeDigits.IsEnabled = ChkShowGpuBadge.IsChecked == true;
            }
            if (PnlCpuBadgeDigits != null && ChkShowCpuBadge != null)
            {
                PnlCpuBadgeDigits.IsEnabled = ChkShowCpuBadge.IsChecked == true;
            }
            if (PnlRamBadgeOptions != null && ChkShowRamBadge != null)
            {
                PnlRamBadgeOptions.IsEnabled = ChkShowRamBadge.IsChecked == true;
            }

            var settings = SettingsService.Instance.Current;
            bool isFahrenheit = settings.TemperatureUnit == "Fahrenheit";
            var snap = HardwareMonitorService.Instance.CurrentSnapshot;
            var cpuMetric = CryoTray.Tray.TrayIconManager.NormalizeBadgeMetric(settings.CpuTrayBadgeMetric);
            var gpuMetric = CryoTray.Tray.TrayIconManager.NormalizeBadgeMetric(settings.GpuTrayBadgeMetric);
            var ramMetric = CryoTray.Tray.TrayIconManager.NormalizeBadgeMetric("Ram");
            int? cpuValue = CryoTray.Tray.TrayIconManager.ResolveBadgeValue(
                cpuMetric, snap.CpuTemp, snap.CpuLoad, snap.RamUsagePercent, isFahrenheit);
            int? gpuValue = CryoTray.Tray.TrayIconManager.ResolveBadgeValue(
                gpuMetric, snap.GpuTemp, snap.GpuLoad, snap.RamUsagePercent, isFahrenheit);
            int? ramValue = CryoTray.Tray.TrayIconManager.ResolveBadgeValue(
                ramMetric, snap.CpuTemp, snap.CpuLoad, snap.RamUsagePercent, isFahrenheit);
            string cpuSample = cpuValue?.ToString(CultureInfo.InvariantCulture) ?? "--";
            string gpuSample = gpuValue?.ToString(CultureInfo.InvariantCulture) ?? "--";
            string ramSample = ramValue?.ToString(CultureInfo.InvariantCulture) ?? "--";

            TxtSampleCpuOffBlack.Text = cpuSample;
            TxtSampleCpuOnBlack.Text = cpuSample;
            TxtSampleCpuOffWhite.Text = cpuSample;
            TxtSampleCpuOnWhite.Text = cpuSample;
            bool syncCpuColor = ChkSyncCpuTrayColor?.IsChecked == true;
            var activeProfile = PowerPlanService.Instance.ActiveProfile;
            var coolingSampleProfile = activeProfile is { IsCooling: true }
                ? activeProfile
                : PowerProfiles.GetCooling(settings.PreferredCoolingProfile, settings);
            var offSampleProfile = activeProfile is { IsCooling: false }
                ? activeProfile
                : PowerProfiles.GetGaming(settings.PreferredGamingProfile, settings);
            ApplyCpuSampleBadgeColor(
                BdrSampleCpuOffBlack,
                CryoTray.Tray.TrayIconManager.ResolveCpuBadgeColor(
                    syncCpuColor, offSampleProfile, coolingModeActive: false, whiteDigits: false, merged: false));
            ApplyCpuSampleBadgeColor(
                BdrSampleCpuOnBlack,
                CryoTray.Tray.TrayIconManager.ResolveCpuBadgeColor(
                    syncCpuColor, coolingSampleProfile, coolingModeActive: true, whiteDigits: false, merged: false));
            ApplyCpuSampleBadgeColor(
                BdrSampleCpuOffWhite,
                CryoTray.Tray.TrayIconManager.ResolveCpuBadgeColor(
                    syncCpuColor, offSampleProfile, coolingModeActive: false, whiteDigits: true, merged: false));
            ApplyCpuSampleBadgeColor(
                BdrSampleCpuOnWhite,
                CryoTray.Tray.TrayIconManager.ResolveCpuBadgeColor(
                    syncCpuColor, coolingSampleProfile, coolingModeActive: true, whiteDigits: true, merged: false));
            TxtSampleGpuBlack.Text = gpuSample;
            TxtSampleGpuWhite.Text = gpuSample;
            TxtSampleRamBlack.Text = ramSample;
            TxtSampleRamWhite.Text = ramSample;
            UpdateRamBadgeColorUi();
        }

        private static void ApplyCpuSampleBadgeColor(Border? border, Color color)
        {
            if (border != null)
            {
                border.Background = CreateFrozenBrush(color);
            }
        }

        private void BtnColorCoolingOn_Click(object sender, RoutedEventArgs e)
        {
            PickFrameColor(_coolingOnFrameColor, App.DefaultCoolingOnFrameColor, hex => _coolingOnFrameColor = hex);
        }

        private void BtnColorCoolingOff_Click(object sender, RoutedEventArgs e)
        {
            PickFrameColor(_coolingOffFrameColor, App.DefaultCoolingOffFrameColor, hex => _coolingOffFrameColor = hex);
        }

        private void BtnResetColorCoolingOn_Click(object sender, RoutedEventArgs e)
        {
            _coolingOnFrameColor = App.DefaultCoolingOnFrameColor;
            UpdateFrameColorSwatchesUi();
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void BtnResetColorCoolingOff_Click(object sender, RoutedEventArgs e)
        {
            _coolingOffFrameColor = App.DefaultCoolingOffFrameColor;
            UpdateFrameColorSwatchesUi();
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void PickFrameColor(string currentHex, string fallbackHex, Action<string> apply)
        {
            PickColor(currentHex, fallbackHex, apply, UpdateFrameColorSwatchesUi);
        }

        private void PickColor(string currentHex, string fallbackHex, Action<string> apply,
            Action? afterApply = null)
        {
            Color wpfCurrent = App.ResolveFrameColor(currentHex, fallbackHex);
            if (ColorDialogHelper.PickColor(this, wpfCurrent) is Color picked)
            {
                apply(App.NormalizeHexColor(picked));
                afterApply?.Invoke();
                if (!_isBinding) SaveUiIntoSettings();
            }
        }

        private void BtnColorRamBadge_Click(object sender, RoutedEventArgs e)
        {
            PickColor(_ramBadgeColor, AppSettings.DefaultRamTrayBadgeColor,
                hex => _ramBadgeColor = hex, UpdateRamBadgeColorUi);
        }

        private void BtnResetColorRamBadge_Click(object sender, RoutedEventArgs e)
        {
            _ramBadgeColor = AppSettings.DefaultRamTrayBadgeColor;
            UpdateRamBadgeColorUi();
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void UpdateRamBadgeColorUi()
        {
            if (BtnColorRamBadge == null || BdrSampleRamBlack == null || BdrSampleRamWhite == null)
            {
                return;
            }

            var blackBackground = CryoTray.Tray.TrayIconManager.ResolveRamBadgeColor(
                _ramBadgeColor, whiteDigits: false);
            var whiteBackground = CryoTray.Tray.TrayIconManager.ResolveRamBadgeColor(
                _ramBadgeColor, whiteDigits: true);

            BtnColorRamBadge.Background = CreateFrozenBrush(
                Color.FromRgb(blackBackground.R, blackBackground.G, blackBackground.B));
            BdrSampleRamBlack.Background = CreateFrozenBrush(
                Color.FromRgb(blackBackground.R, blackBackground.G, blackBackground.B));
            BdrSampleRamWhite.Background = CreateFrozenBrush(
                Color.FromRgb(whiteBackground.R, whiteBackground.G, whiteBackground.B));

            if (BtnResetColorRamBadge != null)
            {
                BtnResetColorRamBadge.Visibility = string.Equals(
                    _ramBadgeColor,
                    AppSettings.DefaultRamTrayBadgeColor,
                    StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }
        }

        private void UpdateFrameColorSwatchesUi()
        {
            if (BtnColorCoolingOn == null || BtnColorCoolingOff == null)
            {
                return;
            }

            BtnColorCoolingOn.Background = CreateFrozenBrush(
                App.ResolveFrameColor(_coolingOnFrameColor, App.DefaultCoolingOnFrameColor));
            BtnColorCoolingOff.Background = CreateFrozenBrush(
                App.ResolveFrameColor(_coolingOffFrameColor, App.DefaultCoolingOffFrameColor));

            if (BtnResetColorCoolingOn != null)
            {
                BtnResetColorCoolingOn.Visibility = string.Equals(
                    _coolingOnFrameColor, App.DefaultCoolingOnFrameColor, StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }
            if (BtnResetColorCoolingOff != null)
            {
                BtnResetColorCoolingOff.Visibility = string.Equals(
                    _coolingOffFrameColor, App.DefaultCoolingOffFrameColor, StringComparison.OrdinalIgnoreCase)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }
        }

        private void ChkCpuDisplay_Changed(object sender, RoutedEventArgs e)
        {
            UpdateCpuDisplayControlStates();
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void RefreshCachedBoostPeakUi()
        {
            if (TxtCachedBoostPeakStatus == null || BtnClearCachedBoostPeak == null)
            {
                return;
            }

            AppSettings s = SettingsService.Instance.Current;
            bool hasCache = s.CachedBoostPeakGhz > 0 &&
                            double.IsFinite(s.CachedBoostPeakGhz) &&
                            !string.IsNullOrWhiteSpace(s.CachedBoostPeakCpuName);
            TxtCachedBoostPeakStatus.Text = hasCache
                ? LocalizationService.Format(
                    "Settings_CachedBoostPeakValue",
                    Math.Round(s.CachedBoostPeakGhz, 2).ToString("0.00", CultureInfo.InvariantCulture),
                    s.CachedBoostPeakCpuName.Trim())
                : LocalizationService.Get("Settings_CachedBoostPeakNone");
            BtnClearCachedBoostPeak.IsEnabled = hasCache;
        }

        private void BtnClearCachedBoostPeak_Click(object sender, RoutedEventArgs e)
        {
            HardwareMonitorService.Instance.ClearCachedBoostPeak();
            RefreshCachedBoostPeakUi();
        }

        private void CmbCpuGraphTimeframe_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void UpdateCpuDisplayControlStates()
        {
            if (ChkShowCpuClock == null || ChkShowCpuBaseSpeed == null || ChkShowCpuLoad == null ||
                ChkShowCpuGraph == null || CmbCpuGraphTimeframe == null || PnlCpuGraphSize == null)
            {
                return;
            }

            ChkShowCpuBaseSpeed.IsEnabled = ChkShowCpuClock.IsChecked == true;
            ChkShowCpuLoad.IsEnabled = ChkShowCpuClock.IsChecked == true;
            bool graphEnabled = ChkShowCpuGraph.IsChecked == true;
            CmbCpuGraphTimeframe.IsEnabled = graphEnabled;
            PnlCpuGraphSize.IsEnabled = graphEnabled;
        }

        private void ChkShowDiskTemp_Changed(object sender, RoutedEventArgs e)
        {
            UpdateDiskControlStates();
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void UpdateDiskControlStates()
        {
            bool showDisk = ChkShowDiskTemp == null || ChkShowDiskTemp.IsChecked == true;
            if (BdrMonitoredDrives != null)
            {
                BdrMonitoredDrives.IsEnabled = showDisk;
                BdrMonitoredDrives.Opacity = showDisk ? 1.0 : 0.48;
            }

            foreach (var row in _diskDriveRows)
            {
                bool driveEnabled = showDisk && row.VisibleCheckBox.IsChecked == true;
                row.GraphSubRow.IsEnabled = driveEnabled;
                row.TimeframeCombo.IsEnabled = driveEnabled && row.GraphCheckBox.IsChecked == true;
            }
        }

        private static void SelectTimeframeCombo(ComboBox combo, int minutes)
        {
            int target = minutes switch
            {
                5 => 5,
                10 => 10,
                30 => 30,
                60 => 60,
                _ => 1
            };

            foreach (object item in combo.Items)
            {
                if (item is ComboBoxItem cbi &&
                    int.TryParse(cbi.Tag?.ToString(), out int parsed) &&
                    parsed == target)
                {
                    combo.SelectedItem = cbi;
                    return;
                }
            }

            if (combo.Items.Count > 0)
            {
                combo.SelectedIndex = 0;
            }
        }

        private static int ReadSelectedTimeframeMinutes(ComboBox? combo)
        {
            if (combo?.SelectedItem is ComboBoxItem cbi &&
                int.TryParse(cbi.Tag?.ToString(), out int parsed))
            {
                return parsed switch
                {
                    5 => 5,
                    10 => 10,
                    30 => 30,
                    60 => 60,
                    _ => 1
                };
            }

            return 1;
        }

        private void CmbCoolingProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateProfileDescription(TxtCoolingProfileDesc, CmbCoolingProfile.SelectedItem as PowerProfileChoice);
            if (!_isBinding)
            {
                SaveUiIntoSettings();
                if (PowerPlanService.Instance.ActiveProfile?.IsCooling == true &&
                    !AutopilotService.Instance.CurrentState.IsActive)
                {
                    PowerPlanService.Instance.RefreshActiveProfile();
                }
            }
        }

        private void CmbGamingProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateProfileDescription(TxtGamingProfileDesc, CmbGamingProfile.SelectedItem as PowerProfileChoice);
            if (!_isBinding)
            {
                SaveUiIntoSettings();
                if (PowerPlanService.Instance.ActiveProfile?.IsCooling == false &&
                    !AutopilotService.Instance.CurrentState.IsActive)
                {
                    PowerPlanService.Instance.RefreshActiveProfile();
                }
            }
        }

        private void CmbPrimaryGpu_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void OnGpuPowerStateChanged(GpuPowerControlState state)
        {
            if (_isClosed || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed)
                {
                    UpdateGpuPowerUi(state);
                }
            }));
        }

        private void UpdateGpuPowerUi(GpuPowerControlState state)
        {
            if (ChkGpuPowerEnabled == null || BdrGpuPowerUnsupported == null)
            {
                return;
            }

            bool previous = _isBinding;
            _isBinding = true;
            try
            {
                ChkGpuPowerEnabled.IsChecked = state.IsEnabled;
                bool supported = state.IsSupported;
                bool interactive = supported && !state.IsBusy && state.IsEnabled;

                ChkGpuPowerEnabled.IsEnabled = supported && !state.IsBusy;
                ChkGpuReapplyOnStartup.IsEnabled = supported;
                BtnGpuPowerCool.IsEnabled = interactive;
                BtnGpuPowerBalanced.IsEnabled = interactive;
                BtnGpuPowerFull.IsEnabled = interactive;
                BtnGpuPowerReset.IsEnabled = interactive;
                SldGpuPowerLimit.IsEnabled = interactive;
                BdrGpuPowerUnsupported.Visibility = !supported && !state.IsBusy
                    ? Visibility.Visible
                    : Visibility.Collapsed;

                if (supported)
                {
                    SldGpuPowerLimit.Minimum = state.MinPercent;
                    SldGpuPowerLimit.Maximum = state.DefaultPercent;
                    if (!_gpuSliderApplyTimer.IsEnabled && double.IsFinite(state.CurrentPercent))
                    {
                        SldGpuPowerLimit.Value = Math.Clamp(
                            state.CurrentPercent,
                            state.MinPercent,
                            state.DefaultPercent);
                    }

                    TxtGpuPowerLimitPercent.Text = $"{SldGpuPowerLimit.Value:0.#}%";
                    TxtGpuPowerCurrent.Text = LocalizationService.Format(
                        "Settings_GpuPowerCurrent",
                        (double.IsFinite(state.CurrentPercent) ? state.CurrentPercent : state.DefaultPercent)
                            .ToString("0.#", CultureInfo.CurrentCulture));
                    TxtGpuPowerRange.Text = LocalizationService.Format(
                        "Settings_GpuPowerRange",
                        state.MinPercent.ToString("0.#", CultureInfo.CurrentCulture),
                        state.MaxPercent.ToString("0.#", CultureInfo.CurrentCulture),
                        state.DefaultPercent.ToString("0.#", CultureInfo.CurrentCulture));
                }
                else
                {
                    SldGpuPowerLimit.Minimum = 70;
                    SldGpuPowerLimit.Maximum = 100;
                    TxtGpuPowerLimitPercent.Text = "--";
                    TxtGpuPowerCurrent.Text = "--";
                    TxtGpuPowerRange.Text = string.Empty;
                }

                if (state.IsBusy)
                {
                    TxtGpuPowerStatus.Text = LocalizationService.Get("Settings_GpuPowerProbing");
                }
                else if (!supported)
                {
                    TxtGpuPowerStatus.Text = LocalizationService.Get("Settings_GpuPowerUnsupportedDetail");
                }
                else if (!string.IsNullOrWhiteSpace(state.Detail))
                {
                    TxtGpuPowerStatus.Text = LocalizationService.Get("Settings_GpuPowerFailed");
                }
                else
                {
                    TxtGpuPowerStatus.Text = string.Empty;
                }
            }
            finally
            {
                _isBinding = previous;
            }

            UpdateGpuPowerTelemetryUi();
        }

        private void UpdateGpuPowerTelemetryUi()
        {
            if (TxtGpuPowerCoreValue == null)
            {
                return;
            }

            var snapshot = HardwareMonitorService.Instance.CurrentSnapshot;
            GpuTelemetry? gpu = HardwareMonitorService.SelectPrimaryGpu(
                snapshot.Gpus,
                SettingsService.Instance.Current.PreferredGpuIdentifier);
            bool useFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";

            TxtGpuPowerCoreValue.Text = gpu != null && double.IsFinite(gpu.Temperature) && gpu.Temperature > 0
                ? FormatTemperatureValue(gpu.Temperature, useFahrenheit)
                : "--";
            TxtGpuPowerHotspotValue.Text = gpu?.HotspotTemp is double hotspot && double.IsFinite(hotspot) && hotspot > 0
                ? FormatTemperatureValue(hotspot, useFahrenheit)
                : "--";
            TxtGpuPowerBoardValue.Text = gpu?.PowerWatts is int watts && watts > 0
                ? $"{watts} W"
                : "--";
        }

        private static string FormatTemperatureValue(double celsius, bool useFahrenheit)
        {
            double value = useFahrenheit ? (celsius * 9 / 5.0) + 32 : celsius;
            return $"{value:0.#}°{(useFahrenheit ? "F" : "C")}";
        }

        private async void ChkGpuPowerEnabled_Changed(object sender, RoutedEventArgs e)
        {
            if (_isBinding)
            {
                return;
            }

            bool enabled = ChkGpuPowerEnabled.IsChecked == true;
            if (enabled)
            {
                bool applied = await GpuPowerControlService.Instance.EnableAsync();
                if (!applied)
                {
                    _isBinding = true;
                    ChkGpuPowerEnabled.IsChecked = false;
                    _isBinding = false;
                }
            }
            else
            {
                await GpuPowerControlService.Instance.DisableAsync();
            }

            UpdateGpuPowerUi(GpuPowerControlService.Instance.State);
        }

        private async void BtnGpuPowerCool_Click(object sender, RoutedEventArgs e)
        {
            await GpuPowerControlService.Instance.ApplyPercentAsync(70);
        }

        private async void BtnGpuPowerBalanced_Click(object sender, RoutedEventArgs e)
        {
            await GpuPowerControlService.Instance.ApplyPercentAsync(85);
        }

        private async void BtnGpuPowerFull_Click(object sender, RoutedEventArgs e)
        {
            await GpuPowerControlService.Instance.ApplyPercentAsync(100);
        }

        private async void BtnGpuPowerReset_Click(object sender, RoutedEventArgs e)
        {
            await GpuPowerControlService.Instance.ResetAsync();
        }

        private void SldGpuPowerLimit_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtGpuPowerLimitPercent != null)
            {
                TxtGpuPowerLimitPercent.Text = $"{SldGpuPowerLimit.Value:0.#}%";
            }

            if (_isBinding || _gpuSliderApplyTimer == null)
            {
                return;
            }

            _gpuSliderApplyTimer.Stop();
            _gpuSliderApplyTimer.Start();
        }

        private async void GpuSliderApplyTimer_Tick(object? sender, EventArgs e)
        {
            _gpuSliderApplyTimer.Stop();
            if (!_isClosed && GpuPowerControlService.Instance.State.IsEnabled)
            {
                await GpuPowerControlService.Instance.ApplyPercentAsync(SldGpuPowerLimit.Value);
            }
        }

        private static void SelectComboByTag(ComboBox combo, string value)
        {
            for (int i = 0; i < combo.Items.Count; i++)
            {
                if (combo.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag?.ToString(), value, StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedIndex = i;
                    return;
                }
            }

            if (combo.Items.Count > 0)
            {
                combo.SelectedIndex = 0;
            }
        }

        private static string ReadComboTag(ComboBox combo, string fallback)
        {
            return combo.SelectedItem is ComboBoxItem item && item.Tag is string tag
                ? tag
                : fallback;
        }

        private static int ReadComboInt(ComboBox combo, int fallback)
        {
            return combo.SelectedItem is ComboBoxItem item &&
                int.TryParse(item.Tag?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
                ? value
                : fallback;
        }

        private void DownloadTimerOption_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding)
            {
                SaveUiIntoSettings();
            }
        }

        private void ChkDownloadTimerEnabled_Changed(object sender, RoutedEventArgs e)
        {
            if (_isBinding)
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            settings.DownloadTimerEnabled = ChkDownloadTimerEnabled.IsChecked == true;
            SettingsService.Instance.Save();
            DownloadTimerService.Instance.SyncWithSettings();
            UpdateDownloadTimerUi(DownloadTimerService.Instance.CurrentStatus);
        }

        private void OnDownloadTimerStatusChanged(DownloadTimerStatus status)
        {
            if (_isClosed || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosed)
                {
                    UpdateDownloadTimerUi(status);
                }
            }));
        }

        private void UpdateDownloadTimerUi(DownloadTimerStatus status)
        {
            if (status.Phase == DownloadTimerPhase.Disarmed &&
                ChkDownloadTimerEnabled != null &&
                ChkDownloadTimerEnabled.IsChecked == true)
            {
                _isBinding = true;
                try
                {
                    ChkDownloadTimerEnabled.IsChecked = false;
                }
                finally
                {
                    _isBinding = false;
                }
            }

            if (TxtDownloadTimerStatus == null || TxtDownloadTimerSpeed == null)
            {
                return;
            }

            string download = FormatTransferRate(status.DownloadBytesPerSecond);
            string disk = status.DiskActivityAvailable
                ? FormatTransferRate(status.DiskWriteBytesPerSecond)
                : LocalizationService.Get("Settings_DownloadTimerDiskUnavailable");
            TxtDownloadTimerSpeed.Text = LocalizationService.Format(
                "Settings_DownloadTimerSpeedLine", download, disk);

            switch (status.Phase)
            {
                case DownloadTimerPhase.WaitingForDownload:
                    TxtDownloadTimerStatus.Text = LocalizationService.Get("Settings_DownloadTimerWaitingStart");
                    break;
                case DownloadTimerPhase.Monitoring:
                    if (status.QuietElapsed > TimeSpan.Zero)
                    {
                        TxtDownloadTimerStatus.Text = LocalizationService.Format(
                            "Settings_DownloadTimerLowActivity",
                            FormatTimerDuration(status.QuietElapsed),
                            FormatTimerDuration(status.QuietDuration));
                    }
                    else if (status.DownloadBytesPerSecond > 0)
                    {
                        TxtDownloadTimerStatus.Text = LocalizationService.Format(
                            "Settings_DownloadTimerDownloading", download);
                    }
                    else
                    {
                        TxtDownloadTimerStatus.Text = LocalizationService.Get("Settings_DownloadTimerArmed");
                    }
                    break;
                case DownloadTimerPhase.WaitingForDisk:
                    TxtDownloadTimerStatus.Text = LocalizationService.Get("Settings_DownloadTimerWaitingDisk");
                    break;
                case DownloadTimerPhase.Warning:
                    TxtDownloadTimerStatus.Text = LocalizationService.Format(
                        "Settings_DownloadTimerWarning",
                        DownloadActionLabel(status.Action),
                        status.WarningSecondsRemaining);
                    break;
                default:
                    TxtDownloadTimerStatus.Text = LocalizationService.Get("Settings_DownloadTimerDisarmed");
                    break;
            }
        }

        private static string DownloadActionLabel(DownloadPowerAction action)
        {
            return action switch
            {
                DownloadPowerAction.Hibernate => LocalizationService.Get("Settings_DownloadTimerHibernate"),
                DownloadPowerAction.ShutDown => LocalizationService.Get("Settings_DownloadTimerShutDown"),
                _ => LocalizationService.Get("Settings_DownloadTimerSleep")
            };
        }

        private static string FormatTimerDuration(TimeSpan duration)
        {
            int totalSeconds = Math.Max(0, (int)Math.Round(duration.TotalSeconds));
            return $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";
        }

        private static string FormatTransferRate(double bytesPerSecond)
        {
            double value = Math.Max(0, bytesPerSecond);
            if (value >= 1024 * 1024)
            {
                return $"{value / (1024 * 1024):0.0} MB/s";
            }

            return $"{value / 1024:0.0} KB/s";
        }

        private void LoadGpuOptions()
        {
            if (CmbPrimaryGpu == null)
            {
                return;
            }

            var currentSnapshot = HardwareMonitorService.Instance.CurrentSnapshot;
            GpuTelemetry? autoGpu = HardwareMonitorService.SelectPrimaryGpu(currentSnapshot.Gpus, "");
            string autoLabel = autoGpu != null && !string.IsNullOrWhiteSpace(autoGpu.Name)
                ? LocalizationService.Format("Settings_PrimaryGpuAutoNamed", autoGpu.Name)
                : LocalizationService.Get("Settings_PrimaryGpuAuto");

            var choices = new List<PrimaryGpuChoice>
            {
                new()
                {
                    Identifier = "",
                    DisplayName = autoLabel
                }
            };

            foreach (var option in HardwareMonitorService.Instance.GetAvailableGpus())
            {
                choices.Add(new PrimaryGpuChoice
                {
                    Identifier = option.Identifier,
                    DisplayName = option.DisplayName
                });
            }

            CmbPrimaryGpu.ItemsSource = choices;

            string savedIdentifier = SettingsService.Instance.Current.PreferredGpuIdentifier ?? "";
            PrimaryGpuChoice? selected = choices.FirstOrDefault(choice =>
                string.Equals(choice.Identifier, savedIdentifier, StringComparison.OrdinalIgnoreCase));
            CmbPrimaryGpu.SelectedItem = selected ?? choices[0];
        }

        private sealed class PrimaryGpuChoice
        {
            public string Identifier { get; init; } = "";
            public string DisplayName { get; init; } = "";
            public override string ToString() => DisplayName;
        }

        private void LoadPowerProfiles(AppSettings settings, bool refreshManageProfiles = true)
        {
            var coolingChoices = PowerProfiles.GetVisibleCoolingProfiles(settings)
                .Select(CreateProfileChoice)
                .ToList();
            CmbCoolingProfile.ItemsSource = coolingChoices;
            CmbCoolingProfile.SelectedItem = coolingChoices.FirstOrDefault(choice =>
                string.Equals(choice.Key, settings.PreferredCoolingProfile, StringComparison.OrdinalIgnoreCase))
                ?? coolingChoices[0];
            UpdateProfileDescription(TxtCoolingProfileDesc, CmbCoolingProfile.SelectedItem as PowerProfileChoice);

            var gamingChoices = PowerProfiles.GetVisibleGamingProfiles(settings)
                .Select(CreateProfileChoice)
                .ToList();
            CmbGamingProfile.ItemsSource = gamingChoices;
            CmbGamingProfile.SelectedItem = gamingChoices.FirstOrDefault(choice =>
                string.Equals(choice.Key, settings.PreferredGamingProfile, StringComparison.OrdinalIgnoreCase))
                ?? gamingChoices.First(choice => choice.Key == PowerProfiles.BalancedKey);
            UpdateProfileDescription(TxtGamingProfileDesc, CmbGamingProfile.SelectedItem as PowerProfileChoice);
            if (refreshManageProfiles)
            {
                RefreshManageProfilesUi(settings);
            }
        }

        private static PowerProfileChoice CreateProfileChoice(PowerProfileDefinition profile)
        {
            Color color = (Color)ColorConverter.ConvertFromString(profile.Palette.Accent);
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return new PowerProfileChoice
            {
                Key = profile.Key,
                DisplayName = $"{LocalizationService.GetProfileName(profile)} · {LocalizationService.GetProfileBadge(profile)}",
                Description = LocalizationService.GetProfileDescription(profile),
                AccentBrush = brush
            };
        }

        private void ManageProfilesToggle_Changed(object sender, RoutedEventArgs e)
        {
            bool expanded = ManageProfilesToggle?.IsChecked == true;
            if (PnlManageProfilesContent != null)
            {
                PnlManageProfilesContent.Visibility = expanded
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (TxtManageProfilesChevron != null)
            {
                TxtManageProfilesChevron.Text = expanded ? "▾" : "›";
            }

            if (expanded && !_isBinding)
            {
                RefreshPowerProfileChoices();
                Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Loaded,
                    new Action(() =>
                    {
                        if (!_isClosed && ManageProfilesToggle?.IsChecked == true)
                        {
                            PnlManageProfilesContent?.BringIntoView();
                        }
                    }));
            }
        }

        private static readonly int[] SleepTimeoutPresetMinutes =
            { -1, 0, 1, 2, 3, 5, 10, 15, 20, 30, 45, 60, 120 };

        private (ComboBox? Combo, Func<AppSettings, int> Get, Action<AppSettings, int> Set)[] GetSleepTimeoutBindings()
        {
            return new (ComboBox?, Func<AppSettings, int>, Action<AppSettings, int>)[]
            {
                (CmbCoolingDisplayOffAc, s => s.CoolingDisplayOffAcMinutes, (s, v) => s.CoolingDisplayOffAcMinutes = v),
                (CmbCoolingDisplayOffDc, s => s.CoolingDisplayOffDcMinutes, (s, v) => s.CoolingDisplayOffDcMinutes = v),
                (CmbCoolingSleepAfterAc, s => s.CoolingSleepAfterAcMinutes, (s, v) => s.CoolingSleepAfterAcMinutes = v),
                (CmbCoolingSleepAfterDc, s => s.CoolingSleepAfterDcMinutes, (s, v) => s.CoolingSleepAfterDcMinutes = v),
                (CmbOffDisplayOffAc, s => s.OffDisplayOffAcMinutes, (s, v) => s.OffDisplayOffAcMinutes = v),
                (CmbOffDisplayOffDc, s => s.OffDisplayOffDcMinutes, (s, v) => s.OffDisplayOffDcMinutes = v),
                (CmbOffSleepAfterAc, s => s.OffSleepAfterAcMinutes, (s, v) => s.OffSleepAfterAcMinutes = v),
                (CmbOffSleepAfterDc, s => s.OffSleepAfterDcMinutes, (s, v) => s.OffSleepAfterDcMinutes = v)
            };
        }

        private void SleepTimeoutsToggle_Changed(object sender, RoutedEventArgs e)
        {
            bool expanded = SleepTimeoutsToggle?.IsChecked == true;
            if (PnlSleepTimeoutsContent != null)
            {
                PnlSleepTimeoutsContent.Visibility = expanded
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            if (TxtSleepTimeoutsChevron != null)
            {
                TxtSleepTimeoutsChevron.Text = expanded ? "▾" : "›";
            }

            if (expanded && !_isBinding)
            {
                RefreshSleepTimeoutsUi(SettingsService.Instance.Current);
                Dispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.Loaded,
                    new Action(() =>
                    {
                        if (!_isClosed && SleepTimeoutsToggle?.IsChecked == true)
                        {
                            PnlSleepTimeoutsContent?.BringIntoView();
                        }
                    }));
            }
        }

        private void SleepTimeoutCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isBinding)
            {
                return;
            }

            SaveUiIntoSettings();
            UpdateResetSleepTimeoutsButton(SettingsService.Instance.Current);
        }

        private void BtnResetSleepTimeouts_Click(object sender, RoutedEventArgs e)
        {
            bool previous = _isBinding;
            _isBinding = true;
            try
            {
                foreach (var (combo, _, _) in GetSleepTimeoutBindings())
                {
                    if (combo != null)
                    {
                        SelectComboByTag(combo, "-1");
                    }
                }
            }
            finally
            {
                _isBinding = previous;
            }

            SaveUiIntoSettings();
            UpdateResetSleepTimeoutsButton(SettingsService.Instance.Current);
        }

        private void RefreshSleepTimeoutsUi(AppSettings settings)
        {
            bool previous = _isBinding;
            _isBinding = true;
            try
            {
                UpdateSleepTimeoutBatteryVisibility();
                foreach (var (combo, get, _) in GetSleepTimeoutBindings())
                {
                    if (combo != null)
                    {
                        int minutes = get(settings);
                        PopulateSleepTimeoutCombo(combo, minutes < -1 ? -1 : minutes);
                    }
                }
                UpdateResetSleepTimeoutsButton(settings);
            }
            finally
            {
                _isBinding = previous;
            }
        }

        private void SaveSleepTimeoutsIntoSettings(AppSettings settings)
        {
            foreach (var (combo, _, set) in GetSleepTimeoutBindings())
            {
                if (combo != null)
                {
                    set(settings, ReadComboInt(combo, -1));
                }
            }
        }

        private void UpdateSleepTimeoutBatteryVisibility()
        {
            bool hasBattery = BatteryTelemetryService.Read().HasBattery;
            Visibility acHeaderVisibility = hasBattery ? Visibility.Visible : Visibility.Collapsed;
            Visibility dcPanelVisibility = hasBattery ? Visibility.Visible : Visibility.Collapsed;
            GridLength dcWidth = hasBattery ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

            if (TxtCoolingDisplayOffAcLabel != null) TxtCoolingDisplayOffAcLabel.Visibility = acHeaderVisibility;
            if (TxtCoolingSleepAfterAcLabel != null) TxtCoolingSleepAfterAcLabel.Visibility = acHeaderVisibility;
            if (TxtOffDisplayOffAcLabel != null) TxtOffDisplayOffAcLabel.Visibility = acHeaderVisibility;
            if (TxtOffSleepAfterAcLabel != null) TxtOffSleepAfterAcLabel.Visibility = acHeaderVisibility;

            if (PnlCoolingDisplayOffDc != null) PnlCoolingDisplayOffDc.Visibility = dcPanelVisibility;
            if (PnlCoolingSleepAfterDc != null) PnlCoolingSleepAfterDc.Visibility = dcPanelVisibility;
            if (PnlOffDisplayOffDc != null) PnlOffDisplayOffDc.Visibility = dcPanelVisibility;
            if (PnlOffSleepAfterDc != null) PnlOffSleepAfterDc.Visibility = dcPanelVisibility;

            if (ColCoolingDisplayOffDc != null) ColCoolingDisplayOffDc.Width = dcWidth;
            if (ColCoolingSleepAfterDc != null) ColCoolingSleepAfterDc.Width = dcWidth;
            if (ColOffDisplayOffDc != null) ColOffDisplayOffDc.Width = dcWidth;
            if (ColOffSleepAfterDc != null) ColOffSleepAfterDc.Width = dcWidth;
        }

        private void UpdateResetSleepTimeoutsButton(AppSettings settings)
        {
            if (BtnResetSleepTimeouts != null)
            {
                BtnResetSleepTimeouts.Visibility = PowerPlanService.HasCustomTimeoutOverrides(settings)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        private static void PopulateSleepTimeoutCombo(ComboBox combo, int selectedMinutes)
        {
            var options = new List<int>(SleepTimeoutPresetMinutes);
            if (selectedMinutes >= 0 && !options.Contains(selectedMinutes))
            {
                int insertAt = options.FindIndex(m => m > selectedMinutes);
                if (insertAt < 0)
                {
                    options.Add(selectedMinutes);
                }
                else
                {
                    options.Insert(insertAt, selectedMinutes);
                }
            }

            combo.Items.Clear();
            foreach (int minutes in options)
            {
                combo.Items.Add(new ComboBoxItem
                {
                    Content = FormatSleepTimeoutLabel(minutes),
                    Tag = minutes.ToString(CultureInfo.InvariantCulture)
                });
            }

            SelectComboByTag(combo, selectedMinutes.ToString(CultureInfo.InvariantCulture));
        }

        private static string FormatSleepTimeoutLabel(int minutes)
        {
            if (minutes < 0)
            {
                return LocalizationService.Get("Settings_SleepTimeoutsFollowWindows");
            }
            if (minutes == 0)
            {
                return LocalizationService.Get("Settings_SleepTimeoutsNever");
            }
            if (minutes == 1)
            {
                return LocalizationService.Get("Settings_SleepTimeoutsOneMinute");
            }
            if (minutes == 2)
            {
                return LocalizationService.Get("Settings_SleepTimeoutsTwoMinutes");
            }
            if (minutes == 60)
            {
                return LocalizationService.Get("Settings_SleepTimeoutsOneHour");
            }
            if (minutes == 120)
            {
                return LocalizationService.Get("Settings_SleepTimeoutsHours");
            }

            return LocalizationService.Format(
                minutes is >= 3 and <= 10
                    ? "Settings_SleepTimeoutsMinutesFew"
                    : "Settings_SleepTimeoutsMinutesMany",
                minutes);
        }

        private void RefreshManageProfilesUi(AppSettings settings)
        {
            if (PnlBuiltInProfileVisibility == null || PnlExternalPowerProfiles == null ||
                CmbAvailableWindowsPlans == null || BtnAddWindowsPlan == null ||
                TxtNoPinnedWindowsPlans == null || TxtNoAvailableWindowsPlans == null)
            {
                return;
            }

            RefreshBuiltInVisibilityList(settings);
            RefreshExternalPowerProfilesUi(settings);
        }

        private void RefreshBuiltInVisibilityList(AppSettings settings)
        {
            PnlBuiltInProfileVisibility!.Children.Clear();
            if (BtnShowAllProfiles != null)
            {
                int hiddenCount = PowerProfiles.MenuProfiles.Count(p =>
                    PowerProfiles.CanHide(p) && PowerProfiles.IsHidden(p.Key, settings));
                BtnShowAllProfiles.Visibility = hiddenCount > 0
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }

            var primaryBrush = ThemeService.GetBrush("TextPrimaryBrush");
            var secondaryBrush = ThemeService.GetBrush("TextSecondaryBrush");
            var mutedBrush = ThemeService.GetBrush("TextMutedBrush");

            foreach (var profile in PowerProfiles.MenuProfiles)
            {
                bool canHide = PowerProfiles.CanHide(profile);
                bool isVisible = !PowerProfiles.IsHidden(profile.Key, settings);

                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = 8,
                    Height = 8,
                    Fill = CreateFrozenBrush((Color)ColorConverter.ConvertFromString(profile.Palette.Accent)),
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                content.Children.Add(new TextBlock
                {
                    Text = LocalizationService.GetProfileName(profile),
                    Foreground = primaryBrush,
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center
                });

                var cb = new CheckBox
                {
                    Content = content,
                    ContentTemplate = null,
                    IsChecked = isVisible,
                    IsEnabled = canHide,
                    Opacity = canHide ? 1.0 : 0.72,
                    Tag = profile.Key,
                    Margin = new Thickness(0, 2, 0, 2),
                    VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetName(cb, LocalizationService.GetProfileName(profile));
                cb.Checked += BuiltInProfileVisibility_Changed;
                cb.Unchecked += BuiltInProfileVisibility_Changed;
                Grid.SetColumn(cb, 0);
                row.Children.Add(cb);

                string badgeText = canHide
                    ? LocalizationService.GetProfileBadge(profile)
                    : LocalizationService.Get("Settings_RequiredProfileBadge");
                var badge = new TextBlock
                {
                    Text = badgeText,
                    Foreground = canHide ? secondaryBrush : mutedBrush,
                    FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 2, 0)
                };
                Grid.SetColumn(badge, 1);
                row.Children.Add(badge);

                PnlBuiltInProfileVisibility.Children.Add(row);
            }
        }

        private void BtnShowAllProfiles_Click(object sender, RoutedEventArgs e)
        {
            var settings = SettingsService.Instance.Current;
            if (settings.HiddenPowerProfiles == null || settings.HiddenPowerProfiles.Count == 0)
            {
                return;
            }

            settings.HiddenPowerProfiles.Clear();
            SettingsService.Instance.Save();
            RefreshPowerProfileChoices();
            RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
        }

        private bool _isRefreshingExternalProfiles;

        private void RefreshExternalPowerProfilesUi(AppSettings settings)
        {
            if (!_isRefreshingExternalProfiles &&
                PowerPlanService.Instance.PruneMissingExternalProfiles(notify: false) > 0)
            {
                _isRefreshingExternalProfiles = true;
                bool previousBinding = _isBinding;
                _isBinding = true;
                try
                {
                    LoadPowerProfiles(settings);
                    RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
                }
                finally
                {
                    _isBinding = previousBinding;
                    _isRefreshingExternalProfiles = false;
                }
                return;
            }

            var installed = PowerPlanService.Instance.GetAvailableExternalSchemes();
            var installedByGuid = installed.ToDictionary(s => s.Guid);

            settings.ExternalPowerProfiles ??= new List<ExternalPowerProfileSetting>();
            var pinnedGuids = new HashSet<Guid>();
            foreach (var entry in settings.ExternalPowerProfiles)
            {
                if (Guid.TryParse(entry.Guid, out Guid parsed) && parsed != Guid.Empty)
                {
                    pinnedGuids.Add(parsed);
                }
            }

            var available = installed
                .Where(scheme => !pinnedGuids.Contains(scheme.Guid))
                .ToList();
            CmbAvailableWindowsPlans!.ItemsSource = available;
            CmbAvailableWindowsPlans.SelectedIndex = available.Count > 0 ? 0 : -1;
            CmbAvailableWindowsPlans.IsEnabled = available.Count > 0;
            BtnAddWindowsPlan!.IsEnabled = available.Count > 0;
            TxtNoAvailableWindowsPlans!.Visibility = available.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            PnlExternalPowerProfiles!.Children.Clear();
            var boxBackground = ThemeService.GetBrush("WindowBackgroundBrush");
            var boxBorder = ThemeService.GetBrush("InputBorderBrush");
            var primaryBrush = ThemeService.GetBrush("TextPrimaryBrush");
            var borderStrong = ThemeService.GetBrush("BorderStrongBrush");
            var dangerBrush = ThemeService.GetBrush("DangerTextBrush");

            foreach (var entry in settings.ExternalPowerProfiles)
            {
                if (!Guid.TryParse(entry.Guid, out Guid guid) || guid == Guid.Empty)
                {
                    continue;
                }

                string normalizedHex = ProfilePalette.NormalizeHex(entry.AccentColor);
                var row = new Grid { Margin = new Thickness(0, 4, 0, 4) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var swatchColor = (Color)ColorConverter.ConvertFromString(normalizedHex);
                var swatchBtn = new Button
                {
                    Width = 24,
                    Height = 22,
                    Margin = new Thickness(0, 0, 8, 0),
                    Background = CreateFrozenBrush(swatchColor),
                    BorderBrush = borderStrong,
                    BorderThickness = new Thickness(1),
                    Tag = entry.Guid,
                    Cursor = Cursors.Hand,
                    VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetName(
                    swatchBtn,
                    LocalizationService.Format("Settings_ExternalPlanColorAutomation", entry.Name));
                swatchBtn.Click += ExternalPlanColor_Click;
                Grid.SetColumn(swatchBtn, 0);
                row.Children.Add(swatchBtn);

                var nameBox = new TextBox
                {
                    Text = entry.Name,
                    Tag = entry.Guid,
                    MaxLength = 48,
                    Height = 24,
                    Padding = new Thickness(6, 2, 6, 2),
                    Background = boxBackground,
                    Foreground = primaryBrush,
                    BorderBrush = boxBorder,
                    BorderThickness = new Thickness(1),
                    VerticalContentAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                AutomationProperties.SetName(
                    nameBox,
                    LocalizationService.Format("Settings_ExternalPlanNameAutomation", entry.Name));
                nameBox.LostKeyboardFocus += ExternalPlanName_LostKeyboardFocus;
                nameBox.KeyDown += ExternalPlanName_KeyDown;
                Grid.SetColumn(nameBox, 1);
                row.Children.Add(nameBox);

                var modeCombo = new ComboBox
                {
                    Tag = entry.Guid,
                    Width = 106,
                    Height = 24,
                    Margin = new Thickness(0, 0, 6, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Style = (Style)FindResource("SettingsMiniComboStyle")
                };
                var offItem = new ComboBoxItem
                {
                    Content = LocalizationService.Get("Settings_ExternalPlanModeOff"),
                    Tag = "Off"
                };
                var coolingItem = new ComboBoxItem
                {
                    Content = LocalizationService.Get("Settings_ExternalPlanModeCooling"),
                    Tag = "Cooling"
                };
                modeCombo.Items.Add(offItem);
                modeCombo.Items.Add(coolingItem);
                modeCombo.SelectedItem = entry.IsCooling ? coolingItem : offItem;
                AutomationProperties.SetName(
                    modeCombo,
                    LocalizationService.Format("Settings_ExternalPlanModeAutomation", entry.Name));
                modeCombo.SelectionChanged += ExternalPlanMode_SelectionChanged;
                Grid.SetColumn(modeCombo, 2);
                row.Children.Add(modeCombo);

                if (!installedByGuid.ContainsKey(guid))
                {
                    var missing = new TextBlock
                    {
                        Text = LocalizationService.Get("Settings_ExternalPlanMissing"),
                        Foreground = dangerBrush,
                        FontSize = 10.5,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    Grid.SetColumn(missing, 3);
                    row.Children.Add(missing);
                }

                var removeBtn = new Button
                {
                    Content = "×",
                    Tag = entry.Guid,
                    Style = (Style)FindResource("AutopilotRemoveButton"),
                    ToolTip = LocalizationService.Get("Settings_ExternalPlanRemove")
                };
                AutomationProperties.SetName(removeBtn, LocalizationService.Get("Settings_ExternalPlanRemove"));
                removeBtn.Click += BtnRemoveExternalPlan_Click;
                Grid.SetColumn(removeBtn, 4);
                row.Children.Add(removeBtn);

                PnlExternalPowerProfiles.Children.Add(row);
            }

            TxtNoPinnedWindowsPlans!.Visibility = PnlExternalPowerProfiles.Children.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void BuiltInProfileVisibility_Changed(object sender, RoutedEventArgs e)
        {
            if (_isBinding || PnlBuiltInProfileVisibility == null)
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            var hidden = new List<string>();
            foreach (var cb in PnlBuiltInProfileVisibility.Children
                         .OfType<Grid>()
                         .SelectMany(g => g.Children.OfType<CheckBox>()))
            {
                if (cb.Tag is not string key)
                {
                    continue;
                }

                var profile = PowerProfiles.Get(key);
                if (PowerProfiles.CanHide(profile) && cb.IsChecked != true)
                {
                    hidden.Add(profile!.Key);
                }
            }

            settings.HiddenPowerProfiles = hidden;
            bool fallbackApplied = false;
            if (PowerProfiles.IsHidden(settings.PreferredCoolingProfile, settings))
            {
                settings.PreferredCoolingProfile = PowerProfiles.CoolingKey;
                fallbackApplied = true;
            }
            if (PowerProfiles.IsHidden(settings.PreferredGamingProfile, settings))
            {
                settings.PreferredGamingProfile = PowerProfiles.BalancedKey;
                fallbackApplied = true;
            }

            SettingsService.Instance.Save();
            RefreshPowerProfileChoices();
            RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
            if (fallbackApplied)
            {
                PowerPlanService.Instance.RefreshActiveProfile();
            }
        }

        private void BtnAddWindowsPlan_Click(object sender, RoutedEventArgs e)
        {
            if (CmbAvailableWindowsPlans?.SelectedItem is not PowerSchemeInfo scheme)
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            settings.ExternalPowerProfiles ??= new List<ExternalPowerProfileSetting>();
            if (settings.ExternalPowerProfiles.Any(entry =>
                    Guid.TryParse(entry.Guid, out Guid existing) && existing == scheme.Guid))
            {
                return;
            }

            settings.ExternalPowerProfiles.Add(new ExternalPowerProfileSetting
            {
                Guid = scheme.Guid.ToString("D"),
                Name = string.IsNullOrWhiteSpace(scheme.Name) ? scheme.Guid.ToString("D") : scheme.Name.Trim(),
                AccentColor = "#6E859E"
            });

            SettingsService.Instance.Save();
            RefreshPowerProfileChoices();
            RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
        }

        private void ExternalPlanColor_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string guidText })
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            var entry = FindExternalProfileEntry(settings, guidText);
            if (entry == null)
            {
                return;
            }

            PickColor(entry.AccentColor, "#6E859E", hex =>
            {
                entry.AccentColor = hex;
                RefreshPowerProfileChoices();
                RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
                PowerPlanService.Instance.ReapplyActiveProfileValues();
            });
        }

        private void ExternalPlanName_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (sender is TextBox tb)
            {
                SaveExternalPlanName(tb);
            }
        }

        private void ExternalPlanName_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter && sender is TextBox tb)
            {
                SaveExternalPlanName(tb);
                Keyboard.ClearFocus();
                e.Handled = true;
            }
        }

        private void SaveExternalPlanName(TextBox tb)
        {
            if (_isBinding || tb.Tag is not string guidText)
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            var entry = FindExternalProfileEntry(settings, guidText);
            if (entry == null)
            {
                return;
            }

            string trimmed = (tb.Text ?? "").Trim();
            if (trimmed.Length == 0 || string.Equals(trimmed, entry.Name, StringComparison.Ordinal))
            {
                tb.Text = entry.Name;
                return;
            }

            entry.Name = trimmed;
            SettingsService.Instance.Save();
            RefreshPowerProfileChoices();
            RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
            PowerPlanService.Instance.ReapplyActiveProfileValues();
        }

        private void ExternalPlanMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isBinding ||
                sender is not ComboBox { Tag: string guidText, SelectedItem: ComboBoxItem { Tag: string modeTag } })
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            var entry = FindExternalProfileEntry(settings, guidText);
            if (entry == null || !Guid.TryParse(entry.Guid, out Guid targetGuid))
            {
                return;
            }

            bool isCooling = string.Equals(modeTag, "Cooling", StringComparison.OrdinalIgnoreCase);
            if (entry.IsCooling == isCooling)
            {
                return;
            }

            entry.IsCooling = isCooling;
            string extKey = PowerProfiles.MakeExternalKey(targetGuid);
            bool resetPreferred = false;
            if (isCooling &&
                string.Equals(settings.PreferredGamingProfile, extKey, StringComparison.OrdinalIgnoreCase))
            {
                settings.PreferredGamingProfile = PowerProfiles.BalancedKey;
                resetPreferred = true;
            }
            else if (!isCooling &&
                     string.Equals(settings.PreferredCoolingProfile, extKey, StringComparison.OrdinalIgnoreCase))
            {
                settings.PreferredCoolingProfile = PowerProfiles.CoolingKey;
                resetPreferred = true;
            }

            SettingsService.Instance.Save();
            RefreshPowerProfileChoices();
            RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
            if (resetPreferred || PowerPlanService.Instance.GetActiveSchemeGuid() == targetGuid)
            {
                PowerPlanService.Instance.RefreshActiveProfile();
            }
        }

        private void BtnRemoveExternalPlan_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button { Tag: string guidText } ||
                !Guid.TryParse(guidText, out Guid targetGuid))
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            settings.ExternalPowerProfiles ??= new List<ExternalPowerProfileSetting>();
            settings.ExternalPowerProfiles.RemoveAll(entry =>
                Guid.TryParse(entry.Guid, out Guid parsed) && parsed == targetGuid);

            string extKey = PowerProfiles.MakeExternalKey(targetGuid);
            bool resetPreferred = false;
            if (string.Equals(settings.PreferredCoolingProfile, extKey, StringComparison.OrdinalIgnoreCase))
            {
                settings.PreferredCoolingProfile = PowerProfiles.CoolingKey;
                resetPreferred = true;
            }

            if (string.Equals(settings.PreferredGamingProfile, extKey, StringComparison.OrdinalIgnoreCase))
            {
                settings.PreferredGamingProfile = PowerProfiles.BalancedKey;
                resetPreferred = true;
            }

            if (settings.AutopilotAppProfiles != null)
            {
                foreach (var appKey in settings.AutopilotAppProfiles
                             .Where(pair => string.Equals(pair.Value, extKey, StringComparison.OrdinalIgnoreCase))
                             .Select(pair => pair.Key)
                             .ToList())
                {
                    settings.AutopilotAppProfiles.Remove(appKey);
                }
            }

            SettingsService.Instance.Save();
            RefreshPowerProfileChoices();
            RefreshAutopilotWhitelist();
            RefreshBgTrimExclusions();
            RefreshGameMemProfileTargets();
            if (resetPreferred || PowerPlanService.Instance.GetActiveSchemeGuid() == targetGuid)
            {
                PowerPlanService.Instance.RefreshActiveProfile();
            }
        }

        private static ExternalPowerProfileSetting? FindExternalProfileEntry(AppSettings settings, string guidText)
        {
            if (!Guid.TryParse(guidText, out Guid targetGuid) || settings.ExternalPowerProfiles == null)
            {
                return null;
            }

            return settings.ExternalPowerProfiles.FirstOrDefault(entry =>
                Guid.TryParse(entry.Guid, out Guid parsed) && parsed == targetGuid);
        }

        private static void UpdateProfileDescription(TextBlock? target, PowerProfileChoice? choice)
        {
            if (target != null)
            {
                target.Text = choice?.Description ?? "";
            }
        }

        private sealed class PowerProfileChoice
        {
            public string Key { get; init; } = "";
            public string DisplayName { get; init; } = "";
            public string Description { get; init; } = "";
            public Brush AccentBrush { get; init; } = Brushes.Transparent;
            public override string ToString() => DisplayName;
        }

        private void ChkLaunchStartup_Changed(object sender, RoutedEventArgs e)
        {
            if (_isBinding) return;
            _startupCheckboxTouched = true;
            _startupSyncGeneration++;
            bool enable = ChkLaunchStartup.IsChecked == true;
            if (!StartupTaskService.TrySetStartup(enable, out string? errorMessage))
            {
                _isBinding = true;
                ChkLaunchStartup.IsChecked = !enable;
                _isBinding = false;
                SaveUiIntoSettings();

                string detail = string.IsNullOrWhiteSpace(errorMessage) ? "" : $"\n\n{errorMessage}";
                MessageBox.Show(
                    LocalizationService.Format("Settings_StartupTaskFailed", detail).TrimEnd(),
                    LocalizationService.Get("App_Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }

            SaveUiIntoSettings();
        }

        private void BtnOpenStartupManager_Click(object sender, RoutedEventArgs e)
        {
            if (Owner is MainWindow mw)
            {
                mw.ShowStartupManagerDialog();
                return;
            }

            var win = new StartupManagerWindow();
            win.Show();
            win.Activate();
        }

        private void ChkUseHotkey_Changed(object sender, RoutedEventArgs e)
        {
            if (_isBinding) return;
            TxtHotkeyShortcut.IsEnabled = ChkUseHotkey.IsChecked == true;
            SaveUiIntoSettings();
            RefreshHotkeyFeedback();
            RefreshRamHotkeyFeedback();
        }

        private void ChkUseRamHotkey_Changed(object sender, RoutedEventArgs e)
        {
            if (_isBinding) return;
            TxtRamHotkeyShortcut.IsEnabled = ChkUseRamHotkey.IsChecked == true;
            SaveUiIntoSettings();
            RefreshHotkeyFeedback();
            RefreshRamHotkeyFeedback();
        }

        private void CmbOverlayStyle_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void CmbOverlayPosition_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void BtnOverlayPosReset_Click(object sender, RoutedEventArgs e)
        {
            var s = SettingsService.Instance.Current;
            s.OverlayPosition = "TopRight";
            s.OverlayLeft = null;
            s.OverlayTop = null;
            s.OverlayClickThrough = true;
            _isBinding = true;
            if (ChkOverlayClickThrough != null) ChkOverlayClickThrough.IsChecked = true;
            if (CmbOverlayPosition != null)
            {
                foreach (object obj in CmbOverlayPosition.Items)
                {
                    if (obj is ComboBoxItem ci && string.Equals(ci.Tag as string, "TopRight", StringComparison.OrdinalIgnoreCase))
                    {
                        CmbOverlayPosition.SelectedItem = ci;
                        break;
                    }
                }
            }
            _isBinding = false;
            SettingsService.Instance.Save();
        }

        private void NestedScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            if (sender is ScrollViewer inner && SettingsContentScroll != null)
            {
                bool canScrollInner = inner.ScrollableHeight > 0.5;
                bool atTop = inner.VerticalOffset <= 0.5 && e.Delta > 0;
                bool atBottom = inner.VerticalOffset >= inner.ScrollableHeight - 0.5 && e.Delta < 0;
                if (!canScrollInner || atTop || atBottom)
                {
                    e.Handled = true;
                    SettingsContentScroll.ScrollToVerticalOffset(SettingsContentScroll.VerticalOffset - e.Delta * 0.65);
                }
            }
        }

        private void BtnToggleOverlayFromSettings_Click(object sender, RoutedEventArgs e)
        {
            if (System.Windows.Application.Current is App app)
            {
                app.ToggleOverlay();
                UpdateOverlayToggleButtonText(SettingsService.Instance.Current.OverlayEnabled);
            }
        }

        private void UpdateOverlayToggleButtonText(bool enabled)
        {
            if (BtnToggleOverlayFromSettings == null) return;
            BtnToggleOverlayFromSettings.Content = LocalizationService.Get(
                enabled ? "Settings_OverlayHideBtn" : "Settings_OverlayShowBtn");
        }

        private void ChkUseOverlayHotkey_Changed(object sender, RoutedEventArgs e)
        {
            bool on = ChkUseOverlayHotkey?.IsChecked == true;
            if (TxtOverlayHotkeyShortcut != null) TxtOverlayHotkeyShortcut.IsEnabled = on;
            if (BtnOverlayHotkeyDefault != null) BtnOverlayHotkeyDefault.IsEnabled = on;
            if (!_isBinding) SaveUiIntoSettings();
            RefreshOverlayHotkeyFeedback();
        }

        private void BtnOverlayHotkeyDefault_Click(object sender, RoutedEventArgs e)
        {
            _overlayHotkeyModifiers = "Ctrl+Shift";
            _overlayHotkeyKey = "O";
            if (TxtOverlayHotkeyShortcut != null)
                TxtOverlayHotkeyShortcut.Text = GlobalHotkeyService.FormatShortcutDisplay(_overlayHotkeyModifiers, _overlayHotkeyKey);
            if (!_isBinding) SaveUiIntoSettings();
            RefreshOverlayHotkeyFeedback();
        }

        private void RefreshOverlayHotkeyFeedback()
        {
            if (TxtOverlayHotkeyFeedback == null) return;
            if (ChkUseOverlayHotkey?.IsChecked != true)
            {
                TxtOverlayHotkeyFeedback.Visibility = Visibility.Collapsed;
                return;
            }
            string formatted = GlobalHotkeyService.FormatShortcutDisplay(_overlayHotkeyModifiers, _overlayHotkeyKey);
            if (GlobalHotkeyService.Instance.IsOverlayHotkeyRegistered)
            {
                TxtOverlayHotkeyFeedback.Text = $"Active: {formatted}";
                TxtOverlayHotkeyFeedback.SetResourceReference(TextBlock.ForegroundProperty, "SuccessTextBrush");
            }
            else
            {
                TxtOverlayHotkeyFeedback.Text = LocalizationService.Format("Settings_HotkeyConflict", formatted);
                TxtOverlayHotkeyFeedback.SetResourceReference(TextBlock.ForegroundProperty, "DangerTextBrush");
            }
            TxtOverlayHotkeyFeedback.Visibility = Visibility.Visible;
        }

        private void TxtOverlayHotkeyShortcut_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            HandleHotkeyFocus(TxtOverlayHotkeyShortcut);
        }

        private void TxtOverlayHotkeyShortcut_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            HandleHotkeyBlur(TxtOverlayHotkeyShortcut, _overlayHotkeyModifiers, _overlayHotkeyKey, () => { });
        }

        private void TxtOverlayHotkeyShortcut_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            HandleHotkeyPreviewKeyDown(e, TxtOverlayHotkeyShortcut, ref _overlayHotkeyModifiers, ref _overlayHotkeyKey, () =>
            {
                SaveUiIntoSettings();
            });
        }

        private void ChkAutoRamEnabled_Changed(object sender, RoutedEventArgs e)
        {
            UpdateMemoryRuleControlStates();
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void SldAutoRamThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtAutoRamThreshold != null)
            {
                TxtAutoRamThreshold.Text = $"{(int)Math.Round(SldAutoRamThreshold.Value)}%";
            }
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void CmbAutoRamInterval_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void UpdateMemoryRuleControlStates()
        {
            if (ChkAutoRamEnabled == null || SldAutoRamThreshold == null || ChkAutoRamCpuIdle == null || CmbAutoRamInterval == null)
            {
                return;
            }

            bool autoEnabled = ChkAutoRamEnabled.IsChecked == true;
            SldAutoRamThreshold.IsEnabled = autoEnabled;
            ChkAutoRamCpuIdle.IsEnabled = autoEnabled;
            CmbAutoRamInterval.IsEnabled = autoEnabled;
        }

        private void SelectAutoRamInterval(int hours)
        {
            if (CmbAutoRamInterval == null)
            {
                return;
            }

            foreach (object item in CmbAutoRamInterval.Items)
            {
                if (item is ComboBoxItem cbi &&
                    int.TryParse(cbi.Tag?.ToString(), out int parsed) &&
                    parsed == hours)
                {
                    CmbAutoRamInterval.SelectedItem = cbi;
                    return;
                }
            }

            CmbAutoRamInterval.SelectedIndex = 0;
        }

        private int ReadSelectedAutoRamIntervalHours()
        {
            if (CmbAutoRamInterval?.SelectedItem is ComboBoxItem cbi &&
                int.TryParse(cbi.Tag?.ToString(), out int parsed))
            {
                return parsed;
            }

            return 0;
        }

        private void TxtHotkeyShortcut_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            HandleHotkeyFocus(TxtHotkeyShortcut);
        }

        private void TxtHotkeyShortcut_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            HandleHotkeyBlur(TxtHotkeyShortcut, _hotkeyModifiers, _hotkeyKey, RefreshHotkeyFeedback);
        }

        private void TxtHotkeyShortcut_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            HandleHotkeyPreviewKeyDown(e, TxtHotkeyShortcut, ref _hotkeyModifiers, ref _hotkeyKey, () =>
            {
                RefreshHotkeyFeedback();
                RefreshRamHotkeyFeedback();
            });
        }

        private void TxtRamHotkeyShortcut_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            HandleHotkeyFocus(TxtRamHotkeyShortcut);
        }

        private void TxtRamHotkeyShortcut_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            HandleHotkeyBlur(TxtRamHotkeyShortcut, _ramHotkeyModifiers, _ramHotkeyKey, RefreshRamHotkeyFeedback);
        }

        private void TxtRamHotkeyShortcut_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            HandleHotkeyPreviewKeyDown(e, TxtRamHotkeyShortcut, ref _ramHotkeyModifiers, ref _ramHotkeyKey, () =>
            {
                RefreshHotkeyFeedback();
                RefreshRamHotkeyFeedback();
            });
        }

        private static void HandleHotkeyFocus(TextBox box)
        {
            if (!box.IsEnabled)
            {
                return;
            }

            box.Text = LocalizationService.Get("Settings_HotkeyListening");
            box.BorderBrush = HotkeyActiveBorderBrush;
        }

        private static void HandleHotkeyBlur(TextBox box, string modifiers, string key, Action refreshFeedback)
        {
            box.Text = GlobalHotkeyService.FormatShortcutDisplay(modifiers, key);
            box.BorderBrush = HotkeyDefaultBorderBrush;
            refreshFeedback();
        }

        private void HandleHotkeyPreviewKeyDown(
            System.Windows.Input.KeyEventArgs e,
            TextBox box,
            ref string modifiers,
            ref string key,
            Action refreshFeedback)
        {
            if (e.Key == Key.Tab)
            {
                return;
            }

            e.Handled = true;
            if (e.Key == Key.Escape)
            {
                box.Text = GlobalHotkeyService.FormatShortcutDisplay(modifiers, key);
                box.BorderBrush = HotkeyDefaultBorderBrush;
                Keyboard.ClearFocus();
                return;
            }

            if (GlobalHotkeyService.TryCaptureShortcut(e.Key, e.SystemKey, Keyboard.Modifiers, out string mods, out string capturedKey))
            {
                modifiers = mods;
                key = capturedKey;
                box.Text = GlobalHotkeyService.FormatShortcutDisplay(modifiers, key);
                box.BorderBrush = HotkeyDefaultBorderBrush;
                SaveUiIntoSettings();
                refreshFeedback();
            }
        }

        private void RefreshHotkeyFeedback()
        {
            if (TxtHotkeyHint == null)
            {
                return;
            }

            string formatted = GlobalHotkeyService.FormatShortcutDisplay(_hotkeyModifiers, _hotkeyKey);
            if (ChkUseHotkey.IsChecked == true && !GlobalHotkeyService.Instance.IsRegistered)
            {
                TxtHotkeyHint.Text = LocalizationService.Format("Settings_HotkeyConflict", formatted);
                TxtHotkeyHint.Foreground = HotkeyWarningBrush;
                return;
            }

            TxtHotkeyHint.Text = LocalizationService.Get("Settings_HotkeyHint");
            TxtHotkeyHint.Foreground = HotkeyHintBrush;
        }

        private void RefreshRamHotkeyFeedback()
        {
            if (TxtRamHotkeyHint == null)
            {
                return;
            }

            string ramFormatted = GlobalHotkeyService.FormatShortcutDisplay(_ramHotkeyModifiers, _ramHotkeyKey);
            string coolingFormatted = GlobalHotkeyService.FormatShortcutDisplay(_hotkeyModifiers, _hotkeyKey);

            if (ChkUseRamHotkey.IsChecked == true &&
                ChkUseHotkey.IsChecked == true &&
                string.Equals(ramFormatted, coolingFormatted, StringComparison.OrdinalIgnoreCase))
            {
                TxtRamHotkeyHint.Text = LocalizationService.Get("Settings_RamHotkeyConflictCooling");
                TxtRamHotkeyHint.Foreground = HotkeyWarningBrush;
                return;
            }

            if (ChkUseRamHotkey.IsChecked == true && !GlobalHotkeyService.Instance.IsRamHotkeyRegistered)
            {
                TxtRamHotkeyHint.Text = LocalizationService.Format("Settings_HotkeyConflict", ramFormatted);
                TxtRamHotkeyHint.Foreground = HotkeyWarningBrush;
                return;
            }

            TxtRamHotkeyHint.Text = LocalizationService.Get("Settings_HotkeyHint");
            TxtRamHotkeyHint.Foreground = HotkeyHintBrush;
        }

        private void RefreshFanAliasListSafely()
        {
            bool previousBinding = _isBinding;
            _isBinding = true;
            try
            {
                RefreshFanAliasList();
            }
            finally
            {
                _isBinding = previousBinding;
            }
        }

        private void RefreshFanAliasList()
        {
            if (PnlFanAliases == null)
            {
                return;
            }

            PnlFanAliases.Children.Clear();
            _fanAliasBoxes.Clear();
            var statuses = (System.Windows.Application.Current as App)?.FanHealth?.GetStatuses();
            if (statuses == null || statuses.Count == 0)
            {
                PnlFanAliases.Children.Add(new TextBlock
                {
                    Text = LocalizationService.Get("System_FanHealthNoData"),
                    Foreground = ThemeService.GetBrush("TextMutedBrush"),
                    FontSize = 11,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 4)
                });
                return;
            }

            var aliases = SettingsService.Instance.Current.FanAliases;
            var labelBrush = ThemeService.GetBrush("TextSecondaryBrush");
            var boxBackground = ThemeService.GetBrush("InputBackgroundBrush");
            var boxBorder = ThemeService.GetBrush("InputBorderBrush");
            foreach (var status in statuses)
            {
                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var label = new TextBlock
                {
                    Text = status.IsGpuFan
                        ? LocalizationService.Get("FanHealth_GpuFan")
                        : status.Name,
                    Foreground = labelBrush,
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                Grid.SetColumn(label, 0);
                row.Children.Add(label);

                string alias = aliases != null &&
                               aliases.TryGetValue(status.Key, out string? value)
                    ? value
                    : "";
                var box = new TextBox
                {
                    Text = alias,
                    Tag = status.Key,
                    MaxLength = 32,
                    Height = 26,
                    Background = boxBackground,
                    Foreground = ThemeService.GetBrush("TextPrimaryBrush"),
                    BorderBrush = boxBorder,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(6, 0, 6, 0),
                    VerticalContentAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    MaxWidth = 220,
                    ToolTip = LocalizationService.Get("Settings_FanNamesDesc")
                };
                AutomationProperties.SetName(
                    box, LocalizationService.Format("Settings_FanNameAutomation", label.Text));
                box.LostFocus += FanAliasTextBox_LostFocus;
                box.PreviewKeyDown += FanAliasTextBox_PreviewKeyDown;
                Grid.SetColumn(box, 1);
                row.Children.Add(box);
                _fanAliasBoxes[status.Key] = box;
                PnlFanAliases.Children.Add(row);
            }
        }

        private void FanAliasTextBox_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is TextBox box)
            {
                SaveFanAlias(box);
            }
        }

        private void FanAliasTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter || sender is not TextBox box)
            {
                return;
            }

            SaveFanAlias(box);
            Keyboard.ClearFocus();
            e.Handled = true;
        }

        private void SaveFanAlias(TextBox box)
        {
            if (_isBinding || box.Tag is not string key || string.IsNullOrWhiteSpace(key))
            {
                return;
            }

            string alias = (box.Text ?? "")
                .Replace('\r', ' ')
                .Replace('\n', ' ')
                .Trim();
            var aliases = SettingsService.Instance.Current.FanAliases ??= new();
            string current = aliases.TryGetValue(key, out string? value) ? value : "";
            if (string.Equals(current, alias, StringComparison.Ordinal))
            {
                return;
            }

            if (alias.Length == 0)
            {
                aliases.Remove(key);
            }
            else
            {
                aliases[key] = alias;
            }

            SettingsService.Instance.Save();
        }

        private void RefreshDiskDriveListSafely()
        {
            bool previousBinding = _isBinding;
            _isBinding = true;
            try
            {
                RefreshDiskDriveList();
            }
            finally
            {
                _isBinding = previousBinding;
            }
        }

        private void RefreshDiskDriveList()
        {
            if (PnlDiskDrives == null || TxtNoDrivesDetected == null)
            {
                return;
            }

            PnlDiskDrives.Children.Clear();
            _diskDriveRows.Clear();
            var drives = HardwareMonitorService.Instance.CurrentSnapshot.StorageDrives;
            var s = SettingsService.Instance.Current;
            var excluded = s.ExcludedDrives;
            var graphDrives = s.DiskGraphDrives ?? new List<string>();
            var graphTimeframes = s.DiskGraphTimeframes ?? new Dictionary<string, int>();

            if (drives.Count == 0)
            {
                TxtNoDrivesDetected.Visibility = Visibility.Visible;
                return;
            }

            TxtNoDrivesDetected.Visibility = Visibility.Collapsed;
            var miniComboStyle = (Style)FindResource("SettingsMiniComboStyle");
            var dividerBrush = ThemeService.GetBrush("DividerBrush");

            for (int i = 0; i < drives.Count; i++)
            {
                var drive = drives[i];
                string key = HardwareMonitorService.GetDriveExclusionKey(drive);
                string model = string.IsNullOrWhiteSpace(drive.Model)
                    ? LocalizationService.Format("Alert_DriveName", drive.Index + 1)
                    : drive.Model.Trim();
                string label = string.IsNullOrWhiteSpace(drive.DriveLetters)
                    ? model
                    : $"{model} ({drive.DriveLetters.Trim()})";

                var container = new StackPanel { Margin = new Thickness(0, 4, 0, 6) };

                var visibleCb = new CheckBox
                {
                    Content = label,
                    Tag = key,
                    IsChecked = !HardwareMonitorService.IsDriveExcluded(drive, excluded),
                    Margin = new Thickness(0, 2, 0, 4)
                };
                AutomationProperties.SetAutomationId(visibleCb, $"ChkDriveVisible_{i}");

                var subGrid = new Grid { Margin = new Thickness(28, 2, 0, 2) };
                subGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                subGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                string graphText = drive.IsSolidState == false
                    ? LocalizationService.Get("Settings_ShowHddGraph")
                    : LocalizationService.Get("Settings_ShowSsdGraph");
                bool isGraphEnabled = graphDrives.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));

                var graphCb = new CheckBox
                {
                    Content = graphText,
                    IsChecked = isGraphEnabled,
                    Margin = new Thickness(0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                AutomationProperties.SetAutomationId(graphCb, $"ChkDriveGraph_{i}");
                Grid.SetColumn(graphCb, 0);

                var tfCombo = new ComboBox
                {
                    Style = miniComboStyle,
                    Margin = new Thickness(10, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                PopulateTimeframeComboItems(tfCombo);
                int savedMinutes = graphTimeframes.TryGetValue(key, out int mins) ? mins : 1;
                SelectTimeframeCombo(tfCombo, savedMinutes);
                AutomationProperties.SetAutomationId(tfCombo, $"CmbDriveTimeframe_{i}");
                AutomationProperties.SetName(tfCombo, $"{label} {graphText}");
                Grid.SetColumn(tfCombo, 1);

                subGrid.Children.Add(graphCb);
                subGrid.Children.Add(tfCombo);
                container.Children.Add(visibleCb);
                container.Children.Add(subGrid);

                if (i < drives.Count - 1)
                {
                    container.Children.Add(new System.Windows.Shapes.Rectangle
                    {
                        Height = 1,
                        Fill = dividerBrush,
                        Margin = new Thickness(0, 8, 0, 0)
                    });
                }

                visibleCb.Checked += (_, _) => { UpdateDiskControlStates(); if (!_isBinding) SaveUiIntoSettings(); };
                visibleCb.Unchecked += (_, _) => { UpdateDiskControlStates(); if (!_isBinding) SaveUiIntoSettings(); };
                graphCb.Checked += (_, _) => { UpdateDiskControlStates(); if (!_isBinding) SaveUiIntoSettings(); };
                graphCb.Unchecked += (_, _) => { UpdateDiskControlStates(); if (!_isBinding) SaveUiIntoSettings(); };
                tfCombo.SelectionChanged += (_, _) => { if (!_isBinding) SaveUiIntoSettings(); };

                _diskDriveRows.Add(new DiskDriveControlRow
                {
                    Key = key,
                    VisibleCheckBox = visibleCb,
                    GraphCheckBox = graphCb,
                    TimeframeCombo = tfCombo,
                    GraphSubRow = subGrid
                });
                PnlDiskDrives.Children.Add(container);
            }

            UpdateDiskControlStates();
        }

        private static void PopulateTimeframeComboItems(ComboBox combo)
        {
            (int minutes, string resourceKey)[] entries =
            {
                (1, "Main_Timeframe1"),
                (5, "Main_Timeframe5"),
                (10, "Main_Timeframe10"),
                (30, "Main_Timeframe30"),
                (60, "Main_Timeframe60")
            };

            foreach ((int minutes, string key) in entries)
            {
                var item = new ComboBoxItem { Tag = minutes.ToString(CultureInfo.InvariantCulture) };
                item.SetResourceReference(ContentControl.ContentProperty, key);
                combo.Items.Add(item);
            }
        }

        private void CmbPerfBoostMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void SldThrottle_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtThrottleVal != null)
            {
                TxtThrottleVal.Text = $"{(int)SldThrottle.Value}%";
            }
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void SldOverlayOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtOverlayOpacity != null)
            {
                TxtOverlayOpacity.Text = $"{(int)Math.Round(SldOverlayOpacity.Value)}%";
            }
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void SldCpuThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtCpuThreshold != null)
            {
                UpdateThresholdLabels();
            }
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void SldDiskThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtDiskThreshold != null)
            {
                UpdateThresholdLabels();
            }
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void SldGpuThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtGpuThreshold != null)
            {
                UpdateThresholdLabels();
            }
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void SldGpuDeltaThreshold_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (TxtGpuDeltaThreshold != null)
            {
                UpdateThresholdLabels();
            }
            if (!_isBinding) SaveUiIntoSettings();
        }

        private void CmbGpuGraphMetric_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isBinding)
            {
                SaveUiIntoSettings();
            }
        }

        private void BtnExport_Click(object sender, RoutedEventArgs e)
        {
            var sfd = new SaveFileDialog
            {
                Filter = LocalizationService.Get("Common_JsonFilter"),
                FileName = "CryoTray_Settings.json"
            };

            if (sfd.ShowDialog() == true)
            {
                SettingsService.Instance.Export(sfd.FileName);
            }
        }

        private void BtnImport_Click(object sender, RoutedEventArgs e)
        {
            var ofd = new OpenFileDialog
            {
                Filter = LocalizationService.Get("Common_JsonFilter")
            };

            if (ofd.ShowDialog() == true)
            {
                SettingsService.Instance.Import(ofd.FileName);
                StartupTaskService.TrySetStartup(SettingsService.Instance.Current.LaunchOnStartup, out _);
                PowerPlanService.Instance.RefreshActiveProfile();
                _isBinding = true;
                LoadSettingsIntoUI();
                _isBinding = false;
            }
        }

        private void BtnReset_Click(object sender, RoutedEventArgs e)
        {
            // Restore defaults in settings.json
            SettingsService.Instance.Reset();
            DownloadTimerService.Instance.CancelAndDisarm();
            _ = GpuPowerControlService.Instance.DisableAsync();
            StartupTaskService.TrySetStartup(SettingsService.Instance.Current.LaunchOnStartup, out _);

            // Restore CryoTray Cooling Windows power scheme defaults and reapply active plan
            PowerPlanService.Instance.ResetCryoTraySchemeToDefault();
            PowerPlanService.Instance.RefreshActiveProfile();

            _isBinding = true;
            LoadSettingsIntoUI();
            _isBinding = false;
        }

        public void ShowAvailableUpdate(ReleaseInfo release)
        {
            if (release == null)
            {
                return;
            }

            if (TabAbout.IsChecked != true)
            {
                TabAbout.IsChecked = true;
            }

            if (_updateBusy)
            {
                return;
            }

            _availableUpdate = release;
            (System.Windows.Application.Current as App)?.SetAvailableUpdate(release);
            SetUpdateNotes(release.ReleaseNotes);
            SetUpdateState("Settings_Available", "Settings_DownloadInstall", release.Version);
        }

        public void BeginUpdateInstall(ReleaseInfo release)
        {
            if (release == null || _updateBusy)
            {
                return;
            }

            ShowAvailableUpdate(release);
            _ = InstallUpdateAsync(release);
        }

        private async void BtnUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_updateBusy)
            {
                return;
            }

            if (_availableUpdate != null)
            {
                await InstallUpdateAsync(_availableUpdate);
                return;
            }

            await CheckForUpdatesAsync();
        }

        private void SetUpdateState(string statusKey, string buttonKey, params object?[] args)
        {
            _updateStatusKey = statusKey;
            _updateStatusArgs = args;
            _updateStatusLiteral = null;
            _updateButtonKey = buttonKey;
            ApplyUpdateState();
        }

        private void SetUpdateError(string message)
        {
            _updateStatusLiteral = message;
            _updateButtonKey = _availableUpdate != null ? "Settings_DownloadInstall" : "Settings_CheckAgain";
            ApplyUpdateState();
        }

        private void SetUpdateNotes(string? notes)
        {
            if (PnlUpdateNotes == null || TxtUpdateNotes == null)
            {
                return;
            }

            bool hasNotes = !string.IsNullOrWhiteSpace(notes);
            TxtUpdateNotes.Text = hasNotes ? notes!.Trim() : string.Empty;
            PnlUpdateNotes.Visibility = hasNotes ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshLastCheckedText()
        {
            if (TxtUpdateLastChecked == null)
            {
                return;
            }

            var lastChecked = UpdateStatusService.Instance.LastCheckedUtc;
            TxtUpdateLastChecked.Text = lastChecked.HasValue
                ? LocalizationService.Format(
                    "Settings_LastChecked",
                    lastChecked.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
                : LocalizationService.Get("Settings_LastCheckedNever");
        }

        private void ApplyStoredUpdateStatus()
        {
            var appUpdate = (System.Windows.Application.Current as App)?.AvailableUpdate;
            if (appUpdate != null)
            {
                _availableUpdate = appUpdate;
                SetUpdateState("Settings_Available", "Settings_DownloadInstall", appUpdate.Version);
                SetUpdateNotes(appUpdate.ReleaseNotes);
                return;
            }

            _availableUpdate = null;
            var status = UpdateStatusService.Instance;
            switch (status.Outcome)
            {
                case UpdateCheckOutcome.Available:
                    // The release object is not persisted. Re-check before offering install.
                    SetUpdateState("Settings_Available", "Settings_CheckAgain", status.Version);
                    SetUpdateNotes(string.Empty);
                    break;
                case UpdateCheckOutcome.UpToDate:
                    SetUpdateState("Settings_UpToDate", "Settings_CheckAgain", UpdateService.CurrentVersion);
                    SetUpdateNotes(string.Empty);
                    break;
                case UpdateCheckOutcome.NoReleases:
                    SetUpdateState("Settings_NoReleases", "Settings_CheckAgain");
                    SetUpdateNotes(string.Empty);
                    break;
                case UpdateCheckOutcome.Failed:
                    if (!string.IsNullOrWhiteSpace(status.Detail))
                    {
                        SetUpdateError(status.Detail);
                    }
                    else
                    {
                        SetUpdateState("Settings_CheckFailed", "Settings_CheckAgain");
                    }
                    SetUpdateNotes(string.Empty);
                    break;
                default:
                    SetUpdateState("Settings_UpdateDefault", "Settings_CheckUpdates");
                    SetUpdateNotes(string.Empty);
                    break;
            }
        }

        private void OnUpdateStatusChanged()
        {
            if (_isClosed)
            {
                return;
            }

            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(OnUpdateStatusChanged));
                return;
            }

            RefreshLastCheckedText();
            if (_updateBusy || PanelAbout.Visibility != Visibility.Visible)
            {
                return;
            }

            var appUpdate = (System.Windows.Application.Current as App)?.AvailableUpdate;
            if (appUpdate == null && _availableUpdate != null)
            {
                _availableUpdate = null;
                SetUpdateNotes(string.Empty);
            }

            if (appUpdate != null &&
                (_availableUpdate == null ||
                 !string.Equals(_availableUpdate.Version, appUpdate.Version, StringComparison.Ordinal)))
            {
                ShowAvailableUpdate(appUpdate);
                return;
            }

            if (_availableUpdate != null)
            {
                SetUpdateState("Settings_Available", "Settings_DownloadInstall", _availableUpdate.Version);
                SetUpdateNotes(_availableUpdate.ReleaseNotes);
                return;
            }

            ApplyStoredUpdateStatus();
        }

        private void ApplyUpdateState()
        {
            if (TxtUpdateStatus == null || BtnUpdate == null)
            {
                return;
            }

            TxtUpdateStatus.Text = _updateStatusLiteral ??
                LocalizationService.Format(_updateStatusKey, _updateStatusArgs);
            BtnUpdate.Content = LocalizationService.Get(_updateButtonKey);
        }

        private async Task CheckForUpdatesAsync()
        {
            CancellationToken cancellationToken = StartUpdateOperation();
            _updateBusy = true;
            BtnUpdate.IsEnabled = false;
            SetUpdateState("Settings_CheckingReleases", "Settings_Checking");

            try
            {
                var release = await UpdateService.Instance.GetLatestReleaseAsync(cancellationToken);

                if (_isClosed)
                {
                    return;
                }

                var app = System.Windows.Application.Current as App;
                if (release == null)
                {
                    _availableUpdate = null;
                    app?.SetAvailableUpdate(null);
                    UpdateStatusService.Instance.Record(UpdateCheckOutcome.NoReleases, string.Empty);
                    SetUpdateNotes(string.Empty);
                    SetUpdateState("Settings_NoReleases", "Settings_CheckAgain");
                }
                else if (!UpdateService.IsNewer(release.Version, UpdateService.CurrentVersion))
                {
                    _availableUpdate = null;
                    app?.SetAvailableUpdate(null);
                    UpdateStatusService.Instance.Record(
                        UpdateCheckOutcome.UpToDate, UpdateService.CurrentVersion);
                    SetUpdateNotes(string.Empty);
                    SetUpdateState("Settings_UpToDate", "Settings_CheckAgain", UpdateService.CurrentVersion);
                }
                else
                {
                    _availableUpdate = release;
                    app?.SetAvailableUpdate(release);
                    UpdateStatusService.Instance.Record(
                        UpdateCheckOutcome.Available, release.Version);
                    SetUpdateNotes(release.ReleaseNotes);
                    SetUpdateState("Settings_Available", "Settings_DownloadInstall", release.Version);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (!_isClosed)
                {
                    SetUpdateNotes(_availableUpdate?.ReleaseNotes ?? string.Empty);
                    SetUpdateState(
                        "Settings_CheckCancelled",
                        _availableUpdate != null
                            ? "Settings_DownloadInstall"
                            : "Settings_CheckAgain");
                }
            }
            catch (InvalidOperationException ex)
            {
                if (!_isClosed)
                {
                    UpdateStatusService.Instance.Record(
                        UpdateCheckOutcome.Failed, string.Empty, ex.Message);
                    SetUpdateError(ex.Message);
                    ActivityLogService.Instance.Record(
                        ActivitySeverity.Warning, "update", "Activity_UpdateCheckFailed", ex.Message);
                }
            }
            catch (Exception ex)
            {
                if (!_isClosed)
                {
                    UpdateStatusService.Instance.Record(
                        UpdateCheckOutcome.Failed, string.Empty, ex.Message);
                    SetUpdateState("Settings_CheckFailed", "Settings_CheckAgain");
                    ActivityLogService.Instance.Record(
                        ActivitySeverity.Warning, "update", "Activity_UpdateCheckFailed", ex.Message);
                }
            }
            finally
            {
                FinishUpdateOperation();
            }
        }

        private async Task InstallUpdateAsync(ReleaseInfo release)
        {
            CancellationToken cancellationToken = StartUpdateOperation();
            _updateBusy = true;
            BtnUpdate.IsEnabled = false;
            bool updateLaunched = false;
            bool backingUp = false;
            bool markerRecorded = false;
            bool saveRollback = SettingsService.Instance.Current.SaveRollbackOnUpdate;
            string? backupDirectory = null;

            if (ChkSaveRollbackOnUpdate != null)
            {
                ChkSaveRollbackOnUpdate.IsEnabled = false;
            }

            try
            {
                if (!UpdateStorage.IsSafeApplicationLocation(AppContext.BaseDirectory))
                {
                    throw new InvalidOperationException(
                        LocalizationService.Get("Update_UnsafeLocation"));
                }

                SetUpdateState("Settings_Downloading", "Settings_DownloadingButton", release.Version);

                var progress = new Progress<UpdateDownloadProgress>(download =>
                {
                    if (!_isClosed)
                    {
                        if (download.TotalBytes.HasValue && download.TotalBytes.Value > 0)
                        {
                            SetUpdateState(
                                "Settings_DownloadingDetail",
                                "Settings_DownloadingButton",
                                release.Version,
                                download.Percent,
                                FormatByteSize(download.TotalBytes.Value),
                                FormatSpeed(download.BytesPerSecond),
                                FormatRemaining(download.Remaining));
                        }
                        else
                        {
                            SetUpdateState(
                                "Settings_DownloadingDetailNoTotal",
                                "Settings_DownloadingButton",
                                release.Version,
                                FormatByteSize(download.ReceivedBytes),
                                FormatSpeed(download.BytesPerSecond));
                        }
                    }
                });

                PreparedUpdate update = await UpdateService.Instance.DownloadAsync(release, progress, cancellationToken);

                if (_isClosed)
                {
                    return;
                }

                if (BtnCancelUpdate != null)
                {
                    BtnCancelUpdate.Visibility = Visibility.Collapsed;
                }

                if (saveRollback)
                {
                    backingUp = true;
                    SetUpdateState("Settings_Backup", "Settings_DownloadInstall");
                    UpdateBackupService.CreateBackup(UpdateService.CurrentVersion);
                    var backup = UpdateBackupService.GetCurrent();
                    if (backup == null || !UpdateBackupService.VerifyBackup(backup))
                    {
                        throw new InvalidOperationException(
                            LocalizationService.Get("Update_BackupTampered"));
                    }
                    backupDirectory = backup.Path;
                    backingUp = false;
                }

                SetUpdateState("Settings_Restarting", "Settings_DownloadingButton");
                string? updateId = null;
                if (UpdateService.IsNewer(release.Version, UpdateService.CurrentVersion))
                {
                    updateId = UpdateCompletionService.RecordPending(
                        UpdateService.CurrentVersion, release.Version);
                    markerRecorded = updateId != null;
                }
                UpdateService.LaunchUpdater(update, updateId, backupDirectory);
                updateLaunched = true;
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Info,
                    "update",
                    "Activity_UpdateStarted",
                    release.Version);
                Application.Current.Shutdown();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                if (!_isClosed)
                {
                    SetUpdateNotes(release.ReleaseNotes);
                    SetUpdateState(
                        "Settings_UpdateCancelled", "Settings_DownloadInstall", release.Version);
                }
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Info, "update", "Activity_UpdateCancelled", release.Version);
            }
            catch (InvalidOperationException ex)
            {
                if (!_isClosed)
                {
                    SetUpdateError(ex.Message);
                }
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Error, "update", "Activity_UpdateInstallFailed", ex.Message);
            }
            catch (UnauthorizedAccessException)
            {
                string message = LocalizationService.Get(
                    backingUp ? "Settings_BackupFailed" : "Settings_DownloadFailed");
                if (!_isClosed)
                {
                    SetUpdateError(message);
                }
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Error, "update", "Activity_UpdateInstallFailed", message);
            }
            catch (IOException)
            {
                string message = LocalizationService.Get(
                    backingUp ? "Settings_BackupFailed" : "Settings_DownloadFailed");
                if (!_isClosed)
                {
                    SetUpdateError(message);
                }
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Error, "update", "Activity_UpdateInstallFailed", message);
            }
            catch (Exception ex)
            {
                if (!_isClosed)
                {
                    SetUpdateState("Settings_DownloadFailed", "Settings_DownloadInstall");
                }
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Error, "update", "Activity_UpdateInstallFailed", ex.Message);
            }
            finally
            {
                if (!updateLaunched && markerRecorded)
                {
                    UpdateCompletionService.Clear();
                }
                if (!_isClosed && ChkSaveRollbackOnUpdate != null)
                {
                    ChkSaveRollbackOnUpdate.IsEnabled = true;
                }
                if (!_isClosed && !updateLaunched)
                {
                    FinishUpdateOperation();
                    RefreshRollbackUi();
                }
            }
        }

        private void BtnCancelUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (!_updateBusy)
            {
                return;
            }

            BtnCancelUpdate.IsEnabled = false;
            _updateCancellation?.Cancel();
        }

        private void FinishUpdateOperation()
        {
            if (_isClosed)
            {
                return;
            }

            _updateBusy = false;
            BtnUpdate.IsEnabled = true;
            if (BtnCancelUpdate != null)
            {
                BtnCancelUpdate.Visibility = Visibility.Collapsed;
                BtnCancelUpdate.IsEnabled = true;
            }
            RefreshLastCheckedText();
            RefreshRollbackUi();
            RefreshDownloadCacheUi();
        }

        private void RefreshDownloadCacheUi()
        {
            if (BtnClearDownloads == null || TxtDownloadCacheStatus == null || _isClosed)
            {
                return;
            }

            int generation = ++_downloadCacheScanGeneration;
            _ = Task.Run(UpdateService.GetDownloadCacheSizeBytes).ContinueWith(task =>
            {
                if (task.IsFaulted || task.IsCanceled || _isClosed || Dispatcher.HasShutdownStarted)
                {
                    return;
                }

                long size = task.Result;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isClosed || generation != _downloadCacheScanGeneration ||
                        BtnClearDownloads == null || TxtDownloadCacheStatus == null)
                    {
                        return;
                    }

                    if (size <= 0)
                    {
                        BtnClearDownloads.Visibility = Visibility.Collapsed;
                        TxtDownloadCacheStatus.Visibility = Visibility.Collapsed;
                        return;
                    }

                    BtnClearDownloads.Visibility = Visibility.Visible;
                    BtnClearDownloads.IsEnabled = !_updateBusy;
                    TxtDownloadCacheStatus.Text = LocalizationService.Format(
                        "Settings_DownloadCacheSize", FormatByteSize(size));
                    TxtDownloadCacheStatus.Visibility = Visibility.Visible;
                }));
            }, TaskScheduler.Default);
        }

        private void BtnClearDownloads_Click(object sender, RoutedEventArgs e)
        {
            if (_updateBusy)
            {
                return;
            }

            long size = UpdateService.GetDownloadCacheSizeBytes();
            if (size <= 0)
            {
                RefreshDownloadCacheUi();
                return;
            }

            try
            {
                _downloadCacheScanGeneration++;
                UpdateService.ClearDownloadCache();
                BtnClearDownloads.Visibility = Visibility.Collapsed;
                TxtDownloadCacheStatus.Text = LocalizationService.Format(
                    "Settings_DownloadCacheCleared", FormatByteSize(size));
                TxtDownloadCacheStatus.Visibility = Visibility.Visible;
            }
            catch
            {
                TxtDownloadCacheStatus.Text = LocalizationService.Get(
                    "Settings_DownloadCacheClearFailed");
                TxtDownloadCacheStatus.Visibility = Visibility.Visible;
            }
        }

        private static string FormatByteSize(double bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            int unit = 0;
            double value = Math.Max(0, bytes);
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }

            string format = unit == 0 ? "0" : "0.0";
            return $"{value.ToString(format, CultureInfo.CurrentCulture)} {units[unit]}";
        }

        private static string FormatSpeed(double bytesPerSecond)
        {
            return FormatByteSize(bytesPerSecond);
        }

        private static string FormatRemaining(TimeSpan? remaining)
        {
            if (!remaining.HasValue)
            {
                return LocalizationService.Get("Settings_RemainingUnknown");
            }

            TimeSpan value = remaining.Value;
            if (value.TotalHours >= 1)
            {
                return $"{(int)value.TotalHours}h {value.Minutes}m";
            }
            if (value.TotalMinutes >= 1)
            {
                return $"{(int)value.TotalMinutes}m {value.Seconds}s";
            }
            return $"{Math.Max(1, (int)Math.Ceiling(value.TotalSeconds))}s";
        }

        private void RefreshRollbackUi()
        {
            if (TxtRollbackStatus == null || BtnRollback == null ||
                BtnDeleteRollback == null || BtnVerifyRollback == null || _isClosed)
            {
                return;
            }

            int generation = ++_rollbackScanGeneration;
            var backup = UpdateBackupService.GetCurrent();
            if (backup == null)
            {
                _cachedRollbackPath = null;
                _cachedRollbackSizeBytes = 0;
                TxtRollbackStatus.Visibility = Visibility.Collapsed;
                BtnRollback.Visibility = Visibility.Collapsed;
                BtnDeleteRollback.Visibility = Visibility.Collapsed;
                BtnVerifyRollback.Visibility = Visibility.Collapsed;
                TxtRollbackReadiness.Visibility = Visibility.Collapsed;
                return;
            }

            string createdText = backup.CreatedUtc == default
                ? LocalizationService.Get("Common_Unknown")
                : backup.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

            bool hasCachedSize = string.Equals(_cachedRollbackPath, backup.Path, StringComparison.OrdinalIgnoreCase);
            long initialSize = hasCachedSize ? _cachedRollbackSizeBytes : 0;
            string initialSizeText = initialSize > 0
                ? FormatByteSize(initialSize)
                : LocalizationService.Get("Common_Unknown");

            TxtRollbackStatus.Text = LocalizationService.Format(
                "Settings_RollbackAvailable", backup.Version, createdText, initialSizeText);
            TxtRollbackStatus.Visibility = Visibility.Visible;
            BtnRollback.Visibility = Visibility.Visible;
            BtnRollback.IsEnabled = !_updateBusy && !_rollbackVerifyBusy;
            BtnDeleteRollback.Visibility = Visibility.Visible;
            BtnDeleteRollback.IsEnabled = !_updateBusy && !_rollbackVerifyBusy;
            BtnVerifyRollback.Visibility = Visibility.Visible;
            BtnVerifyRollback.IsEnabled = !_updateBusy && !_rollbackVerifyBusy;

            if (hasCachedSize)
            {
                return;
            }

            _ = Task.Run(() => UpdateBackupService.GetSizeBytes(backup)).ContinueWith(task =>
            {
                if (task.IsFaulted || task.IsCanceled || _isClosed || Dispatcher.HasShutdownStarted)
                {
                    return;
                }

                long measuredSize = task.Result;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_isClosed || generation != _rollbackScanGeneration || TxtRollbackStatus == null)
                    {
                        return;
                    }

                    _cachedRollbackPath = backup.Path;
                    _cachedRollbackSizeBytes = measuredSize;
                    string sizeText = measuredSize > 0
                        ? FormatByteSize(measuredSize)
                        : LocalizationService.Get("Common_Unknown");
                    TxtRollbackStatus.Text = LocalizationService.Format(
                        "Settings_RollbackAvailable", backup.Version, createdText, sizeText);
                }));
            }, TaskScheduler.Default);
        }

        private async void BtnVerifyRollback_Click(object sender, RoutedEventArgs e)
        {
            if (_updateBusy || _rollbackVerifyBusy)
            {
                return;
            }

            _rollbackVerifyBusy = true;
            BtnRollback.IsEnabled = false;
            BtnDeleteRollback.IsEnabled = false;
            BtnVerifyRollback.IsEnabled = false;
            TxtRollbackReadiness.Text = LocalizationService.Get(
                "Settings_RollbackVerifyChecking");
            TxtRollbackReadiness.Visibility = Visibility.Visible;

            try
            {
                RollbackReadinessResult result = await Task.Run(
                    RollbackReadinessService.Verify);
                if (_isClosed || Dispatcher.HasShutdownStarted)
                {
                    return;
                }

                TxtRollbackReadiness.Visibility = Visibility.Visible;
                if (result.Ready)
                {
                    string readyKey = result.ApplicationLocationSafe
                        ? "Settings_ReadinessReady"
                        : "Settings_ReadinessVerifiedDevelopment";
                    string activityKey = result.ApplicationLocationSafe
                        ? "Activity_RollbackVerified"
                        : "Activity_RollbackVerifiedDevelopment";
                    TxtRollbackReadiness.Text = LocalizationService.Format(
                        readyKey,
                        result.FileCount,
                        FormatByteSize(result.SizeBytes));
                    ActivityLogService.Instance.Record(
                        ActivitySeverity.Info,
                        "update",
                        activityKey,
                        result.FileCount,
                        FormatByteSize(result.SizeBytes));
                }
                else
                {
                    TxtRollbackReadiness.Text = LocalizationService.Get(
                        result.ErrorKey ?? "Settings_ReadinessCorrupt");
                    ActivityLogService.Instance.Record(
                        ActivitySeverity.Warning,
                        "update",
                        "Activity_RollbackVerifyFailed",
                        TxtRollbackReadiness.Text);
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Rollback readiness error: {ex.Message}");
                if (!_isClosed && !Dispatcher.HasShutdownStarted)
                {
                    TxtRollbackReadiness.Text = LocalizationService.Get(
                        "Settings_ReadinessCorrupt");
                    TxtRollbackReadiness.Visibility = Visibility.Visible;
                    ActivityLogService.Instance.Record(
                        ActivitySeverity.Warning,
                        "update",
                        "Activity_RollbackVerifyFailed",
                        TxtRollbackReadiness.Text);
                }
            }
            finally
            {
                _rollbackVerifyBusy = false;
                if (!_isClosed && !Dispatcher.HasShutdownStarted)
                {
                    BtnRollback.IsEnabled = !_updateBusy;
                    BtnDeleteRollback.IsEnabled = !_updateBusy;
                    BtnVerifyRollback.IsEnabled = !_updateBusy;
                }
            }
        }

        private void BtnDeleteRollback_Click(object sender, RoutedEventArgs e)
        {
            if (_updateBusy || _rollbackVerifyBusy)
            {
                return;
            }

            var backup = UpdateBackupService.GetCurrent();
            if (backup == null)
            {
                RefreshRollbackUi();
                return;
            }

            var result = MessageBox.Show(
                LocalizationService.Format("Settings_RollbackDeleteConfirm", backup.Version),
                LocalizationService.Get("Settings_RollbackDeleteConfirmTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (result != MessageBoxResult.Yes)
            {
                return;
            }

            try
            {
                _rollbackScanGeneration++;
                _cachedRollbackPath = null;
                _cachedRollbackSizeBytes = 0;
                BtnRollback.IsEnabled = false;
                BtnDeleteRollback.IsEnabled = false;
                if (!UpdateBackupService.DeleteCurrent())
                {
                    throw new InvalidOperationException();
                }

                TxtRollbackStatus.Text = LocalizationService.Get("Settings_RollbackDeleted");
                TxtRollbackStatus.Visibility = Visibility.Visible;
                BtnRollback.Visibility = Visibility.Collapsed;
                BtnDeleteRollback.Visibility = Visibility.Collapsed;
                BtnVerifyRollback.Visibility = Visibility.Collapsed;
                TxtRollbackReadiness.Visibility = Visibility.Collapsed;
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Info, "update", "Activity_RollbackDeleted", backup.Version);
            }
            catch
            {
                RefreshRollbackUi();
                TxtRollbackStatus.Text = LocalizationService.Get("Settings_RollbackDeleteFailed");
                TxtRollbackStatus.Visibility = Visibility.Visible;
            }
        }

        private void BtnRollback_Click(object sender, RoutedEventArgs e)
        {
            if (_updateBusy || _rollbackVerifyBusy)
            {
                return;
            }

            var backup = UpdateBackupService.GetCurrent();
            if (backup == null)
            {
                SetUpdateError(LocalizationService.Get("Update_BackupMissing"));
                return;
            }

            var result = MessageBox.Show(
                LocalizationService.Format("Settings_RollbackConfirm", backup.Version),
                LocalizationService.Get("Settings_RollbackConfirmTitle"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (result != MessageBoxResult.Yes)
            {
                return;
            }

            try
            {
                _rollbackScanGeneration++;
                _cachedRollbackPath = null;
                _cachedRollbackSizeBytes = 0;
                BtnRollback.IsEnabled = false;
                TxtUpdateStatus.Text = LocalizationService.Get("Settings_RollbackRestarting");
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Info, "update", "Activity_RollbackStarted", backup.Version);
                UpdateService.LaunchRollback(backup.Path);
                Application.Current.Shutdown();
            }
            catch (InvalidOperationException ex)
            {
                SetUpdateError(ex.Message);
                BtnRollback.IsEnabled = true;
            }
            catch
            {
                SetUpdateError(LocalizationService.Get("Settings_RollbackFailed"));
                BtnRollback.IsEnabled = true;
            }
        }

        private CancellationToken StartUpdateOperation()
        {
            _updateCancellation?.Cancel();
            _updateCancellation?.Dispose();
            _updateCancellation = new CancellationTokenSource();
            if (BtnRollback != null)
            {
                BtnRollback.IsEnabled = false;
            }
            if (BtnClearDownloads != null)
            {
                BtnClearDownloads.IsEnabled = false;
            }
            if (BtnDeleteRollback != null)
            {
                BtnDeleteRollback.IsEnabled = false;
            }
            if (BtnVerifyRollback != null)
            {
                BtnVerifyRollback.IsEnabled = false;
            }
            if (BtnCancelUpdate != null)
            {
                BtnCancelUpdate.Visibility = Visibility.Visible;
                BtnCancelUpdate.IsEnabled = true;
            }
            return _updateCancellation.Token;
        }

        private void BtnSaveSupportBundle_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Filter = LocalizationService.Get("Common_ZipFilter"),
                FileName = $"CryoTray-Support-{DateTime.Now:yyyyMMdd-HHmm}.zip"
            };

            if (dialog.ShowDialog() != true)
            {
                return;
            }

            try
            {
                SupportBundleService.Create(dialog.FileName);
                TxtSupportBundleStatus.Text = LocalizationService.Format(
                    "Settings_ActivityBundleSaved", Path.GetFileName(dialog.FileName));
                MemoryTrimService.Instance.ScheduleTrim();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Support bundle error: {ex.Message}");
                TxtSupportBundleStatus.Text = LocalizationService.Get(
                    "Settings_ActivityBundleFailed");
            }
        }

        private void CmbUpdateChannel_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isBinding)
            {
                return;
            }

            SaveUiIntoSettings();
            UpdateService.Instance.ResetChannelCache();
            _availableUpdate = null;
            (System.Windows.Application.Current as App)?.SetAvailableUpdate(null);
            UpdateStatusService.Instance.Record(UpdateCheckOutcome.NoReleases, string.Empty);
            SetUpdateState("Settings_UpdateDefault", "Settings_CheckUpdates");
            SetUpdateNotes(string.Empty);
            RefreshLastCheckedText();
        }

        private void OnActivityChanged()
        {
            if (_isClosed || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(RefreshActivityUi));
        }

        private void RefreshActivityUi()
        {
            if (PnlActivity == null || TxtActivityEmpty == null)
            {
                return;
            }

            var events = ActivityLogService.Instance.Snapshot();
            PnlActivity.Children.Clear();
            TxtActivityEmpty.Visibility = events.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            foreach (CryoTray.Services.ActivityEvent item in events.Reverse().Take(8))
            {
                var row = new StackPanel
                {
                    Margin = new Thickness(0, 5, 0, 5)
                };
                var header = new TextBlock
                {
                    Text = item.TimestampUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                    Foreground = ThemeService.GetBrush("TextMutedBrush"),
                    FontSize = 10.5
                };
                var message = new TextBlock
                {
                    Text = ActivityLogService.Instance.Format(item),
                    Foreground = GetActivityBrush(item.Severity),
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 1, 0, 0)
                };
                row.Children.Add(header);
                row.Children.Add(message);
                PnlActivity.Children.Add(row);
            }
        }

        private static Brush GetActivityBrush(ActivitySeverity severity)
        {
            return severity switch
            {
                ActivitySeverity.Warning => CreateFrozenBrush(Color.FromRgb(0xF3, 0xC7, 0x65)),
                ActivitySeverity.Error => CreateFrozenBrush(Color.FromRgb(0xFA, 0xAA, 0x9A)),
                _ => ThemeService.GetBrush("TextSecondaryBrush")
            };
        }

        private void RepoLink_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo("https://github.com/ZerroDevs/CryoTray")
                {
                    UseShellExecute = true
                });
            }
            catch
            {
                if (!_isClosed)
                {
                    SetUpdateError(LocalizationService.Get("Settings_RepoError"));
                }
            }
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private bool _updatingAutoEcoUi;

        private void LoadAutoEcoIdleUi()
        {
            if (ChkAutoEcoOnIdle == null || CmbAutoEcoMinutes == null)
            {
                return;
            }

            _updatingAutoEcoUi = true;
            try
            {
                var s = SettingsService.Instance.Current;
                ChkAutoEcoOnIdle.IsChecked = s.AutoEcoOnIdleEnabled;
                int mins = AutoEcoIdleService.ClampMinutes(s.AutoEcoOnIdleMinutes);
                string targetTag = mins is 5 or 10 or 15 or 30 or 60 ? mins.ToString() : "Custom";
                foreach (var obj in CmbAutoEcoMinutes.Items)
                {
                    if (obj is ComboBoxItem item && string.Equals(item.Tag as string, targetTag, StringComparison.Ordinal))
                    {
                        CmbAutoEcoMinutes.SelectedItem = item;
                        break;
                    }
                }

                if (TxtAutoEcoCustomMinutes != null)
                {
                    TxtAutoEcoCustomMinutes.Text = mins.ToString();
                }

                if (AutoEcoCustomPanel != null)
                {
                    AutoEcoCustomPanel.Visibility = targetTag == "Custom" ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            finally
            {
                _updatingAutoEcoUi = false;
            }
        }

        private void ChkAutoEcoOnIdle_Changed(object sender, RoutedEventArgs e)
        {
            if (_updatingAutoEcoUi || ChkAutoEcoOnIdle == null)
            {
                return;
            }

            SettingsService.Instance.Current.AutoEcoOnIdleEnabled = ChkAutoEcoOnIdle.IsChecked == true;
            SettingsService.Instance.Save();
        }

        private void CmbAutoEcoMinutes_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingAutoEcoUi || CmbAutoEcoMinutes?.SelectedItem is not ComboBoxItem item)
            {
                return;
            }

            string tag = item.Tag as string ?? "15";
            if (tag == "Custom")
            {
                if (AutoEcoCustomPanel != null)
                {
                    AutoEcoCustomPanel.Visibility = Visibility.Visible;
                }

                if (TxtAutoEcoCustomMinutes != null)
                {
                    TxtAutoEcoCustomMinutes.Focus();
                    TxtAutoEcoCustomMinutes.SelectAll();
                    if (int.TryParse(TxtAutoEcoCustomMinutes.Text, out int customMins))
                    {
                        SettingsService.Instance.Current.AutoEcoOnIdleMinutes = AutoEcoIdleService.ClampMinutes(customMins);
                        SettingsService.Instance.Save();
                    }
                }

                return;
            }

            if (AutoEcoCustomPanel != null)
            {
                AutoEcoCustomPanel.Visibility = Visibility.Collapsed;
            }

            if (int.TryParse(tag, out int mins))
            {
                SettingsService.Instance.Current.AutoEcoOnIdleMinutes = AutoEcoIdleService.ClampMinutes(mins);
                SettingsService.Instance.Save();
                if (TxtAutoEcoCustomMinutes != null)
                {
                    _updatingAutoEcoUi = true;
                    TxtAutoEcoCustomMinutes.Text = mins.ToString();
                    _updatingAutoEcoUi = false;
                }
            }
        }

        private void TxtAutoEcoCustomMinutes_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_updatingAutoEcoUi || TxtAutoEcoCustomMinutes == null)
            {
                return;
            }

            if (int.TryParse(TxtAutoEcoCustomMinutes.Text, out int mins) && mins >= 1)
            {
                SettingsService.Instance.Current.AutoEcoOnIdleMinutes = AutoEcoIdleService.ClampMinutes(mins);
                SettingsService.Instance.Save();
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
