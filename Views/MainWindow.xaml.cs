using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using CryoTray.Models;
using CryoTray.Services;
using CryoTray.Tray;
using Microsoft.Win32;

namespace CryoTray.Views
{
    public partial class MainWindow : Window, INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        public ObservableCollection<CoreReadout> CoreItems { get; } = new();

        private readonly Storyboard _fanStoryboard = new();
        private DoubleAnimation? _fanAnimation;
        private bool _fanRunning;
        private int _timeframeSamples = 60; // Default 1 min
        private int _coreColumns = 4;
        private bool _isClosing;
        private bool _isExitConfirmationOpen;
        private bool _showKeyboardFocusCues;
        private bool _isApplyingSettings;
        private ReleaseInfo? _visibleUpdate;
        private DispatcherTimer? _updateSuccessTimer;
        private DispatcherTimer? _updateSnoozeTimer;

        private List<TelemetrySample> _cpuChartSamples = new();
        private List<TelemetrySample> _gpuChartSamples = new();
        private List<SessionChartEvent> _cpuChartEvents = new();
        private List<SessionChartEvent> _gpuChartEvents = new();
        private double _gpuChartMinimum = 30;
        private double _gpuChartMaximum = 90;
        private string _gpuChartMetric = "Temperature";
        private string? _gpuChartGpuIdentifier;
        private bool _cpuHoverActive;
        private bool _cpuHoverSmall;
        private bool _gpuHoverActive;
        private bool _chartsDirty;
        private double _cpuHoverX;
        private double _gpuHoverX;
        private IDisposable? _telemetryLease;
        private DispatcherTimer? _chartRenderTimer;
        private SeasonalOverlayController? _seasonalOverlay;
        private DateTime _lastChartRedrawUtc = DateTime.MinValue;
        private static readonly TimeSpan UnfocusedChartRedrawInterval = TimeSpan.FromSeconds(3);
        private static readonly Typeface ChartScaleTypeface = new("Segoe UI");
        private static readonly Dictionary<uint, SolidColorBrush> ChartSolidBrushCache = new();
        private static readonly Dictionary<ulong, LinearGradientBrush> ChartGradientBrushCache = new();
        private static readonly Dictionary<ulong, Pen> ChartPenCache = new();
        private static readonly Brush SsdChartAreaBrush = GetCachedVerticalGradient(
            Color.FromArgb(110, 176, 176, 176),
            Color.FromArgb(14, 176, 176, 176));
        private SsdRowView? _activeHoverDriveRow;
        private string _profileDurationKey = "";
        private DateTime _profileStartedUtc;
        private string _profileBaseText = "";
        private string _profileDurationText = "";
        private int _lastProfileDurationMinutes = -1;
        private string _lastActiveUtilitySignature = "";
        private string _activeUtilityPrimaryKind = "";

        private readonly List<SsdRowView> _ssdRows = new();
        private string? _ssdRowSignature;
        private DispatcherTimer? _ramFeedbackTimer;
        private DispatcherTimer? _copyFeedbackTimer;
        private bool _isCopyFeedbackActive;
        private bool _ramTooltipPinned;
        private DateTime? _vramHighSinceUtc;
        private bool _isMiniMode;
        private DashboardLayoutSnapshot? _previousLayoutSnapshot;
        private bool _topRamProcessesExpanded = true;
        private int _topRamScanGeneration;
        private readonly Dictionary<Color, SolidColorBrush> _frozenBrushCache = new();
        private readonly Dictionary<Color, (Pen LinePen, LinearGradientBrush FillBrush, SolidColorBrush DotBrush)> _miniSparklineBrushes = new();
        private static readonly Pen MiniSparklineGridPen = CreateMiniSparklineGridPen();
        private static Pen CreateMiniSparklineGridPen()
        {
            var brush = new SolidColorBrush(Color.FromArgb(24, 255, 255, 255));
            brush.Freeze();
            var pen = new Pen(brush, 1);
            pen.Freeze();
            return pen;
        }
        private SolidColorBrush GetFrozenBrush(Color color)
        {
            if (!_frozenBrushCache.TryGetValue(color, out var brush))
            {
                brush = new SolidColorBrush(color);
                brush.Freeze();
                _frozenBrushCache[color] = brush;
            }
            return brush;
        }
        private (Pen LinePen, LinearGradientBrush FillBrush, SolidColorBrush DotBrush) GetMiniSparklineBrushes(Color strokeColor)
        {
            if (!_miniSparklineBrushes.TryGetValue(strokeColor, out var entry))
            {
                var dotBrush = GetFrozenBrush(strokeColor);
                var linePen = new Pen(dotBrush, 1.6);
                linePen.Freeze();
                var fillBrush = new LinearGradientBrush(
                    Color.FromArgb(72, strokeColor.R, strokeColor.G, strokeColor.B),
                    Color.FromArgb(8, strokeColor.R, strokeColor.G, strokeColor.B),
                    90);
                fillBrush.Freeze();
                entry = (linePen, fillBrush, dotBrush);
                _miniSparklineBrushes[strokeColor] = entry;
            }
            return entry;
        }
        private List<TelemetrySample> _miniChartSamples = new();
        private double _miniCpuMinV = 25;
        private double _miniCpuMaxV = 90;
        private double _miniGpuMinV = 25;
        private double _miniGpuMaxV = 90;

        private static Brush SsdHealthGoodBrush => ThemeService.GetBrush("SuccessTextBrush");
        private static Brush SsdHealthFairBrush => ThemeService.GetBrush("WarningTextBrush");
        private static Brush SsdHealthWarnBrush => ThemeService.GetBrush("DangerTextBrush");
        private static Brush RamFooterMutedBrush => ThemeService.GetBrush("RamFooterMutedBrush");
        private static Brush RamFooterTextBrush => ThemeService.GetBrush("RamFooterTextBrush");
        private static Brush RamAccentBrush => ThemeService.GetBrush("RamAccentBrush");
        private static Brush RamWarnBrush => ThemeService.GetBrush("WarningTextBrush");

        private static Brush CreateFrozenBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        private static uint PackArgb(Color color) =>
            ((uint)color.A << 24) | ((uint)color.R << 16) | ((uint)color.G << 8) | color.B;

        private static SolidColorBrush GetCachedSolidBrush(Color color)
        {
            uint key = PackArgb(color);
            if (ChartSolidBrushCache.TryGetValue(key, out SolidColorBrush? cached))
            {
                return cached;
            }

            if (ChartSolidBrushCache.Count >= 64)
            {
                ChartSolidBrushCache.Clear();
            }

            var brush = new SolidColorBrush(color);
            brush.Freeze();
            ChartSolidBrushCache[key] = brush;
            return brush;
        }

        private static LinearGradientBrush GetCachedVerticalGradient(Color top, Color bottom)
        {
            ulong key = ((ulong)PackArgb(top) << 32) | PackArgb(bottom);
            if (ChartGradientBrushCache.TryGetValue(key, out LinearGradientBrush? cached))
            {
                return cached;
            }

            if (ChartGradientBrushCache.Count >= 64)
            {
                ChartGradientBrushCache.Clear();
            }

            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(0, 1)
            };
            brush.GradientStops.Add(new GradientStop(top, 0));
            brush.GradientStops.Add(new GradientStop(bottom, 1));
            brush.Freeze();
            ChartGradientBrushCache[key] = brush;
            return brush;
        }

        private static readonly DashStyle ChartThresholdDashStyle = CreateFrozenDashStyle();

        private static DashStyle CreateFrozenDashStyle()
        {
            var dash = new DashStyle(new[] { 4.0, 4.0 }, 0);
            dash.Freeze();
            return dash;
        }

        private static Pen GetCachedPen(Color color, double thickness, bool rounded = true, bool dashed = false)
        {
            ulong key = ((ulong)PackArgb(color) << 32)
                | ((ulong)(int)Math.Round(thickness * 100.0) << 2)
                | (rounded ? 1UL : 0UL)
                | (dashed ? 2UL : 0UL);
            if (ChartPenCache.TryGetValue(key, out Pen? cached))
            {
                return cached;
            }

            if (ChartPenCache.Count >= 64)
            {
                ChartPenCache.Clear();
            }

            var pen = new Pen(GetCachedSolidBrush(color), thickness);
            if (rounded)
            {
                pen.StartLineCap = PenLineCap.Round;
                pen.EndLineCap = PenLineCap.Round;
                pen.LineJoin = PenLineJoin.Round;
            }
            if (dashed)
            {
                pen.DashStyle = ChartThresholdDashStyle;
            }
            pen.Freeze();
            ChartPenCache[key] = pen;
            return pen;
        }

        internal sealed class ChartVisualHost : FrameworkElement
        {
            private readonly DrawingVisual _gridVisual = new();
            private readonly DrawingVisual _dataVisual = new();
            private readonly VisualCollection _visuals;
            private string _gridSignature = "";

            public ChartVisualHost(bool gridOnTop = false)
            {
                _visuals = new VisualCollection(this);
                if (gridOnTop)
                {
                    _visuals.Add(_dataVisual);
                    _visuals.Add(_gridVisual);
                }
                else
                {
                    _visuals.Add(_gridVisual);
                    _visuals.Add(_dataVisual);
                }
                IsHitTestVisible = false;
            }

            protected override int VisualChildrenCount => _visuals?.Count ?? 0;
            protected override Visual GetVisualChild(int index) => _visuals[index];

            public void RenderGridIfChanged(string signature, Action<DrawingContext, double> draw)
            {
                if (string.Equals(_gridSignature, signature, StringComparison.Ordinal))
                {
                    return;
                }

                _gridSignature = signature;
                double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
                using DrawingContext dc = _gridVisual.RenderOpen();
                draw(dc, pixelsPerDip);
            }

            public DrawingContext OpenData() => _dataVisual.RenderOpen();

            public double CurrentPixelsPerDip => VisualTreeHelper.GetDpi(this).PixelsPerDip;

            public void ClearData()
            {
                using DrawingContext _ = _dataVisual.RenderOpen();
            }

            public void ClearAll()
            {
                _gridSignature = "";
                using (DrawingContext _ = _gridVisual.RenderOpen()) { }
                using (DrawingContext _ = _dataVisual.RenderOpen()) { }
            }
        }

        internal static ChartVisualHost GetOrCreateChartHost(Canvas canvas, bool gridOnTop = false)
        {
            if (canvas.Children.Count == 1 && canvas.Children[0] is ChartVisualHost existing)
            {
                return existing;
            }

            canvas.Children.Clear();
            var host = new ChartVisualHost(gridOnTop);
            canvas.Children.Add(host);
            return host;
        }

        private static void ClearChartCanvas(Canvas canvas)
        {
            if (canvas.Children.Count == 1 && canvas.Children[0] is ChartVisualHost host)
            {
                host.ClearAll();
            }
            else if (canvas.Children.Count > 0)
            {
                canvas.Children.Clear();
            }
        }

        private sealed class SsdRowView
        {
            public required string DriveKey { get; init; }
            public required bool ShowGraph { get; init; }
            public required Grid Root { get; init; }
            public required TextBlock BadgeText { get; init; }
            public required TextBlock RowTitleText { get; init; }
            public required TextBlock HealthText { get; init; }
            public required TextBlock TooltipTitle { get; init; }
            public required TextBlock TooltipHealth { get; init; }
            public TextBlock? TooltipFreeSpace { get; init; }
            public Border? TempBorder { get; init; }
            public TextBlock? TempText { get; init; }
            public TextBlock? UnitText { get; init; }
            public Canvas? ChartCanvas { get; init; }
            public Canvas? ChartHoverCanvas { get; init; }
            public TextBlock? ChartUnavailableText { get; init; }
            public List<TelemetrySample> ChartSamples { get; } = new();
            public bool HoverActive { get; set; }
            public double HoverX { get; set; }
        }

        public int CoreColumns
        {
            get => _coreColumns;
            private set
            {
                if (_coreColumns == value)
                {
                    return;
                }

                _coreColumns = value;
                OnPropertyChanged();
            }
        }

        public bool ShowKeyboardFocusCues
        {
            get => _showKeyboardFocusCues;
            private set
            {
                if (_showKeyboardFocusCues == value)
                {
                    return;
                }

                _showKeyboardFocusCues = value;
                OnPropertyChanged();
            }
        }

        public MainWindow()
        {
            InitializeComponent();
            _isMiniMode = SettingsService.Instance.Current.CompactDockMode;
            UpdateTitleIconStates();
            _topRamProcessesExpanded = SettingsService.Instance.Current.TopRamProcessesExpanded;
            TextScaleService.Attach(this, scaleHeight: false);
            LocalizationService.Instance.ApplyWindow(this);
            DataContext = this;
            CpuCoresPopup.Opened += CpuCoresPopup_Opened;
            RamBreakdownToolTip.PlacementTarget = BtnRamBreakdown;
            SetupFanAnimation();
            _seasonalOverlay = new SeasonalOverlayController(SeasonalBannerCanvas, SantaHatOverlay);
            _seasonalOverlay.Apply(SettingsService.Instance.Current.SeasonalThemeMode, IsVisible, IsActive, AutopilotService.Instance.IsPauseConditionActive);

            _chartRenderTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(200)
            };
            _chartRenderTimer.Tick += ChartRenderTimer_Tick;

            Loaded += MainWindow_Loaded;
            IsVisibleChanged += MainWindow_IsVisibleChanged;
            Activated += MainWindow_Activated;
            Deactivated += MainWindow_Deactivated;
            StateChanged += MainWindow_StateChanged;
            Closing += MainWindow_Closing;
            Closed += MainWindow_Closed;
            AutopilotService.Instance.StateChanged += OnAutopilotStateChanged;
            UpdateCpuGhzTooltip(HardwareMonitorService.Instance.CurrentSnapshot);
            UpdateGpuOverviewTooltip(HardwareMonitorService.Instance.CurrentSnapshot);
        }

        private void SetupFanAnimation()
        {
            _fanAnimation = new DoubleAnimation
            {
                From = 0,
                To = 360,
                Duration = TimeSpan.FromSeconds(3.5),
                RepeatBehavior = RepeatBehavior.Forever
            };

            // The fan is decorative; 15 fps keeps it smooth with minimal SoftwareOnly CPU use.
            Timeline.SetDesiredFrameRate(_fanAnimation, 15);
            Storyboard.SetTarget(_fanAnimation, FanRotor);
            Storyboard.SetTargetProperty(_fanAnimation, new PropertyPath("(UIElement.RenderTransform).(RotateTransform.Angle)"));
            _fanStoryboard.Children.Add(_fanAnimation);
        }

        private void MainWindow_Activated(object? sender, EventArgs e)
        {
            StartFanAnimation();
            _seasonalOverlay?.SetWindowState(IsVisible, true, AutopilotService.Instance.IsPauseConditionActive);
            MemoryTrimService.Instance.PauseForInteraction(TimeSpan.FromSeconds(1.5));
            _lastChartRedrawUtc = DateTime.MinValue;
            if (IsLoaded)
            {
                UpdateTelemetryUI(HardwareMonitorService.Instance.CurrentSnapshot);
                if (IsVisible && WindowState != WindowState.Minimized)
                {
                    _chartsDirty = false;
                    _lastChartRedrawUtc = DateTime.UtcNow;
                    DrawCpuChart();
                    DrawGpuChart();
                }
            }
        }

        private void MainWindow_Deactivated(object? sender, EventArgs e)
        {
            StopFanAnimation();
            _seasonalOverlay?.SetWindowState(IsVisible, false, AutopilotService.Instance.IsPauseConditionActive);
            if (!_isClosing)
            {
                MemoryTrimService.Instance.ScheduleTrim(TimeSpan.FromSeconds(2), skipIfRecentlyTrimmed: true);
            }
        }

        private void MainWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            (System.Windows.Application.Current as App)?.OnDashboardVisibilityChanged(IsVisible);
            UpdateDashboardDemand();

            if (IsVisible)
            {
                MemoryTrimService.Instance.ResumeIdleMonitor();
                StartFanAnimation();
                _seasonalOverlay?.SetWindowState(true, IsActive, AutopilotService.Instance.IsPauseConditionActive);
                if (IsLoaded)
                {
                    UpdateTelemetryUI(HardwareMonitorService.Instance.CurrentSnapshot);
                }
            }
            else
            {
                StopFanAnimation();
                _seasonalOverlay?.SetWindowState(false, false, AutopilotService.Instance.IsPauseConditionActive);
                _miniChartSamples.Clear();
            }
        }

        private void MainWindow_StateChanged(object? sender, EventArgs e)
        {
            UpdateDashboardDemand();
            if (WindowState == WindowState.Minimized)
            {
                StopFanAnimation();
                _seasonalOverlay?.SetWindowState(false, false, AutopilotService.Instance.IsPauseConditionActive);
                if (!_isClosing)
                {
                    MemoryTrimService.Instance.ScheduleTrim(TimeSpan.FromMilliseconds(400));
                }
                return;
            }

            StartFanAnimation();
            _seasonalOverlay?.SetWindowState(IsVisible, IsActive, AutopilotService.Instance.IsPauseConditionActive);
            if (IsLoaded)
            {
                UpdateTelemetryUI(HardwareMonitorService.Instance.CurrentSnapshot);
            }
        }

        private void UpdateDashboardDemand()
        {
            bool active = !_isClosing && IsVisible && WindowState != WindowState.Minimized;
            if (active)
            {
                if (_telemetryLease == null)
                {
                    _telemetryLease = TelemetryDemandTracker.Instance.Acquire(
                        "MainWindow", TelemetryDemand.Dashboard);
                }

                _chartRenderTimer?.Start();
                return;
            }

            _telemetryLease?.Dispose();
            _telemetryLease = null;
            _chartsDirty = false;
            _chartRenderTimer?.Stop();
        }

        private bool CanAnimateFan =>
            IsVisible && IsActive && WindowState != WindowState.Minimized;

        private void StartFanAnimation()
        {
            if (_fanRunning || _fanAnimation == null || !CanAnimateFan)
            {
                return;
            }

            _fanStoryboard.Begin();
            _fanRunning = true;
        }

        private void StopFanAnimation()
        {
            if (!_fanRunning)
            {
                return;
            }

            _fanStoryboard.Stop();
            _fanRunning = false;
        }

        private void MainWindow_Loaded(object sender, RoutedEventArgs e)
        {
            ApplySettings();
            if (System.Windows.Application.Current is App app)
            {
                app.UpdateAvailabilityChanged += RefreshUpdateBanner;
            }
            UpdateStatusService.Instance.Changed += OnUpdateStatusChanged;
            RefreshUpdateBanner();
            RefreshSuccessBanner();
            if (System.Windows.Application.Current is App startupApp &&
                startupApp.TryConsumeStartupHealthCheck(out bool postUpdate, out bool firstRun))
            {
                Dispatcher.BeginInvoke(
                    new Action(() => ShowHealthCheckDialog(postUpdate, firstRun)),
                    DispatcherPriority.Background);
            }
            SettingsService.Instance.SettingsChanged += ApplySettings;
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
            ThemeService.ThemeChanged += OnThemeChanged;

            PowerPlanService.Instance.CoolingModeChanged += OnCoolingModeChanged;
            PowerPlanService.Instance.ProfileChanged += OnProfileChanged;
            HardwareMonitorService.Instance.TelemetryUpdated += OnTelemetryUpdated;
            KeepAwakeService.Instance.StatusChanged += OnUtilityTimerChanged;
            GameReadyService.Instance.StateChanged += OnGameReadyStateChanged;
            AutopilotService.AutoGameSuiteChanged += OnAutoGameSuiteChanged;
            DownloadTimerService.Instance.StatusChanged += OnDownloadTimerChanged;
            StartupDelayService.Instance.StatusChanged += OnCryoBootStatusChanged;
            if (System.Windows.Application.Current is App utilityApp)
            {
                utilityApp.CoolingPauseChanged += OnUtilityTimerChanged;
                utilityApp.OverlayVisibilityChanged += OnOverlayVisibilityChanged;
            }
            AutopilotActionsService.Instance.StateChanged += OnAutopilotActionsChanged;
            MemoryOptimizerService.Instance.OptimizingStateChanged += OnRamOptimizingStateChanged;
            MemoryOptimizerService.Instance.OptimizationCompleted += OnRamOptimizationCompleted;

            UpdateDashboardDemand();
            UpdateTheme(PowerPlanService.Instance.ActiveProfile, false);
            UpdateTelemetryUI(HardwareMonitorService.Instance.CurrentSnapshot);
            DrawCpuChart();
            DrawGpuChart();
            SetRamOptimizingVisualState(MemoryOptimizerService.Instance.IsOptimizing);
            StartFanAnimation();
            MemoryTrimService.Instance.ScheduleTrim(MemoryTrimService.LoadedDelay);
        }

        private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            _isClosing = true;
            MemoryTrimService.Instance.ScheduleTrim();
            HideChartTooltips();
            CloseRamBreakdownToolTip();
            if (RamScopeMenu != null)
            {
                RamScopeMenu.IsOpen = false;
            }
            if (ToolsContextMenu != null)
            {
                ToolsContextMenu.IsOpen = false;
            }
            if (PowerProfileMenu != null)
            {
                PowerProfileMenu.IsOpen = false;
            }
            CpuCoresPopup.IsOpen = false;
        }

        private void MainWindow_Closed(object? sender, EventArgs e)
        {
            Loaded -= MainWindow_Loaded;
            IsVisibleChanged -= MainWindow_IsVisibleChanged;
            Activated -= MainWindow_Activated;
            Deactivated -= MainWindow_Deactivated;
            StateChanged -= MainWindow_StateChanged;
            CpuCoresPopup.Opened -= CpuCoresPopup_Opened;
            if (System.Windows.Application.Current is App app)
            {
                app.UpdateAvailabilityChanged -= RefreshUpdateBanner;
            }
            UpdateStatusService.Instance.Changed -= OnUpdateStatusChanged;
            AutopilotService.Instance.StateChanged -= OnAutopilotStateChanged;
            _seasonalOverlay?.Detach();
            _seasonalOverlay = null;
            _updateSnoozeTimer?.Stop();
            _updateSnoozeTimer = null;
            if (UpdateSuccessBanner.Visibility == Visibility.Visible)
            {
                HideUpdateSuccessBanner(consume: true);
            }
            _updateSuccessTimer?.Stop();
            _updateSuccessTimer = null;
            _miniChartSamples.Clear();
            _frozenBrushCache.Clear();
            _miniSparklineBrushes.Clear();
            SettingsService.Instance.SettingsChanged -= ApplySettings;
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            ThemeService.ThemeChanged -= OnThemeChanged;
            PowerPlanService.Instance.CoolingModeChanged -= OnCoolingModeChanged;
            PowerPlanService.Instance.ProfileChanged -= OnProfileChanged;
            HardwareMonitorService.Instance.TelemetryUpdated -= OnTelemetryUpdated;
            KeepAwakeService.Instance.StatusChanged -= OnUtilityTimerChanged;
            GameReadyService.Instance.StateChanged -= OnGameReadyStateChanged;
            AutopilotService.AutoGameSuiteChanged -= OnAutoGameSuiteChanged;
            DownloadTimerService.Instance.StatusChanged -= OnDownloadTimerChanged;
            StartupDelayService.Instance.StatusChanged -= OnCryoBootStatusChanged;
            if (System.Windows.Application.Current is App pauseApp)
            {
                pauseApp.CoolingPauseChanged -= OnUtilityTimerChanged;
                pauseApp.OverlayVisibilityChanged -= OnOverlayVisibilityChanged;
            }
            AutopilotActionsService.Instance.StateChanged -= OnAutopilotActionsChanged;
            MemoryOptimizerService.Instance.OptimizingStateChanged -= OnRamOptimizingStateChanged;
            MemoryOptimizerService.Instance.OptimizationCompleted -= OnRamOptimizationCompleted;
            _ramFeedbackTimer?.Stop();
            _ramFeedbackTimer = null;
            _copyFeedbackTimer?.Stop();
            _copyFeedbackTimer = null;
            _chartRenderTimer?.Stop();
            _telemetryLease?.Dispose();
            _telemetryLease = null;
            _activeHoverDriveRow = null;
            _ssdRows.Clear();
            _cpuChartSamples.Clear();
            _gpuChartSamples.Clear();
            _cpuChartEvents.Clear();
            _gpuChartEvents.Clear();
            CpuChartCanvas?.Children.Clear();
            CpuChartHoverCanvas?.Children.Clear();
            GpuChartCanvas?.Children.Clear();
            GpuChartHoverCanvas?.Children.Clear();
            SsdRowsContainer?.Children.Clear();
            OptGlyphHost?.BeginAnimation(OpacityProperty, null);
            StopFanAnimation();
            DataContext = null;
            Content = null;
        }

        public void ApplySettings()
        {
            if (_isClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                ApplySettingsCore();
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosing)
                {
                    ApplySettingsCore();
                }
            }));
        }

        private void ApplySettingsCore()
        {
            var s = SettingsService.Instance.Current;
            _isApplyingSettings = true;
            UpdateActiveProfileLabel();
            RefreshPowerProfileMenuChecks();
            try
            {
                TxtAppTitle.Text = s.ShowComputerName
                    ? LocalizationService.Format("Main_AppWithPc", Environment.MachineName)
                    : LocalizationService.Get("App_Title");

                TxtCpuModel.TextAlignment = LocalizationService.Instance.IsArabic
                    ? TextAlignment.Right
                    : TextAlignment.Left;

                Topmost = s.AlwaysOnTop;
                ShowInTaskbar = s.PinToTaskbar;
                _seasonalOverlay?.Apply(s.SeasonalThemeMode, IsVisible, IsActive, AutopilotService.Instance.IsPauseConditionActive);

                _timeframeSamples = TimeframeMinutesToSamples(s.CpuGraphTimeframeMinutes);
                int targetIdx = TimeframeMinutesToIndex(s.CpuGraphTimeframeMinutes);
                if (CmbTimeframe != null && CmbTimeframe.SelectedIndex != targetIdx)
                {
                    CmbTimeframe.SelectedIndex = targetIdx;
                }

                ApplyTelemetryVisibility(s);
                _ssdRowSignature = null;

                RamRow.Visibility = s.ShowRamRow
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                RamSeparator.Visibility = RamRow.Visibility;
                OverlayRow.Visibility = Visibility.Collapsed;
                ReflowQuickActions(s);
                AutopilotRow.Visibility = Visibility.Collapsed;
                AutopilotSeparator.Visibility = Visibility.Collapsed;

                bool isFahrenheit = s.TemperatureUnit == "Fahrenheit";
                string unit = isFahrenheit ? "°F" : "°C";
                RenderSsdRows(HardwareMonitorService.Instance.CurrentSnapshot.StorageDrives, isFahrenheit, unit);
                RefreshActiveUtilityBar(updateHeight: false);
                UpdateOverlayRowActionText();
                RefreshQuickActions();
                RefreshLayoutMenuChecks();
                UpdateWindowHeight();
                DrawCpuChart();
            }
            finally
            {
                _isApplyingSettings = false;
            }
        }

        private void OnAutopilotStateChanged(AutopilotState state)
        {
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                RefreshAutopilotStatus();
                _seasonalOverlay?.SetWindowState(IsVisible, IsActive, AutopilotService.Instance.IsPauseConditionActive);
            }));
        }

        private void OnAutopilotActionsChanged()
        {
            if (_isClosing || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                RefreshAutopilotStatus();
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosing)
                {
                    RefreshAutopilotStatus();
                }
            }));
        }

        private void OnOverlayVisibilityChanged()
        {
            if (_isClosing || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                RefreshQuickActions();
                UpdateOverlayRowActionText();
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosing)
                {
                    RefreshQuickActions();
                    UpdateOverlayRowActionText();
                }
            }));
        }

        private void UpdateOverlayRowActionText()
        {
            if (TxtOverlayRowAction == null) return;
            bool visible = SettingsService.Instance.Current.OverlayEnabled;
            TxtOverlayRowAction.Text = LocalizationService.Get(visible ? "Overlay_ActionHide" : "Overlay_ActionShow");
        }

        private void ReflowQuickActions(AppSettings s)
        {
            if (BtnQuickGameReady == null || BtnQuickAutoGame == null || BtnQuickKeepAwake == null || BtnQuickOverlay == null)
            {
                return;
            }

            (System.Windows.Controls.Primitives.ToggleButton btn, ColumnDefinition col, bool visible)[] items =
            {
                (BtnQuickGameReady, ColQuickGameReady, s.ShowQuickGameReady),
                (BtnQuickAutoGame, ColQuickAutoGame, s.ShowQuickAutoBoost),
                (BtnQuickKeepAwake, ColQuickKeepAwake, s.ShowQuickKeepAwake),
                (BtnQuickOverlay, ColQuickOverlay, s.ShowOverlayRow)
            };

            int lastVisibleIdx = -1;
            for (int i = 0; i < items.Length; i++)
            {
                items[i].btn.Visibility = items[i].visible ? Visibility.Visible : Visibility.Collapsed;
                items[i].col.Width = items[i].visible ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
                if (items[i].visible) lastVisibleIdx = i;
            }

            for (int i = 0; i < items.Length; i++)
            {
                if (!items[i].visible) continue;
                items[i].btn.Margin = i == lastVisibleIdx ? new Thickness(0) : new Thickness(0, 0, 6, 0);
            }

            if (QuickActionsRow != null)
            {
                QuickActionsRow.Visibility = (s.ShowQuickActionsRow && lastVisibleIdx >= 0)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        private void RefreshAutopilotStatus()
        {
            if (TxtAutopilotStatus == null)
            {
                return;
            }

            AutopilotState state = AutopilotService.Instance.CurrentState;
            AutopilotActionsService actionsService = AutopilotActionsService.Instance;
            if (!state.IsActive)
            {
                TxtAutopilotStatus.Text = "";
                TxtAutopilotStatus.ToolTip = null;
                if (BtnAutopilotRestore != null)
                {
                    BtnAutopilotRestore.Visibility = Visibility.Collapsed;
                }
                return;
            }

            var resolvedProfile = PowerProfiles.Resolve(state.ProfileKey, SettingsService.Instance.Current);
            string profileName = resolvedProfile != null
                ? LocalizationService.GetProfileName(resolvedProfile)
                : LocalizationService.Get("Common_Unknown");
            string appName = string.IsNullOrWhiteSpace(state.ProcessName)
                ? LocalizationService.Get("Main_AutopilotFullscreen")
                : state.ProcessName;
            TxtAutopilotStatus.FlowDirection = LocalizationService.Instance.IsArabic
                ? FlowDirection.RightToLeft
                : FlowDirection.LeftToRight;

            var bgStatus = StandbyPurgeService.Instance.GetBackgroundTrimStatus();
            string bgSuffix = "";
            if (bgStatus.Enabled)
            {
                bgSuffix = bgStatus.LastAttemptUtc.HasValue && bgStatus.LastTrimmedCount > 0
                    ? LocalizationService.Format(
                        "Main_AutopilotBgTrimFreed",
                        appName,
                        MemoryTelemetryService.FormatBytes(bgStatus.LastFreedBytes))
                    : LocalizationService.Format("Main_AutopilotBgTrimProtected", appName);
            }

            if (actionsService.HasAppliedActions)
            {
                string label = string.IsNullOrWhiteSpace(actionsService.AppliedProcess)
                    ? appName
                    : actionsService.AppliedProcess;
                string summary = FormatAutopilotActionSummary(actionsService.AppliedActions);
                string line = summary.Length > 0 ? $"{label} · {summary}" : label;
                if (!string.IsNullOrEmpty(bgSuffix))
                {
                    line = $"{line} · {bgSuffix}";
                }
                TxtAutopilotStatus.Text = line;
                TxtAutopilotStatus.ToolTip = line;
                if (BtnAutopilotRestore != null)
                {
                    BtnAutopilotRestore.Visibility = Visibility.Visible;
                    BtnAutopilotRestore.IsEnabled = true;
                }
                return;
            }

            string gameModeText = LocalizationService.Format("Main_AutopilotGameMode", profileName);
            TxtAutopilotStatus.Text = !string.IsNullOrEmpty(bgSuffix)
                ? $"{gameModeText} · {bgSuffix}"
                : gameModeText;
            TxtAutopilotStatus.ToolTip = !string.IsNullOrEmpty(bgSuffix) ? bgSuffix : appName;
            if (BtnAutopilotRestore != null)
            {
                BtnAutopilotRestore.Visibility = Visibility.Collapsed;
            }
        }

        internal static string FormatAutopilotActionSummary(AutopilotAppActionSetting? actions)
        {
            if (actions == null || !actions.HasAny)
            {
                return "";
            }

            var parts = new List<string>(5);
            string gpu = (actions.GpuPowerPreset ?? "").Trim().ToLowerInvariant();
            if (gpu.Length > 0)
            {
                if (gpu == "off")
                {
                    parts.Add(LocalizationService.Get("Main_AutopilotActionGpuOff"));
                }
                else if (gpu == "default")
                {
                    parts.Add(LocalizationService.Get("Main_AutopilotActionGpuDefault"));
                }
                else if (AutopilotActionsService.TryParseGpuPreset(gpu, out double percent))
                {
                    parts.Add(LocalizationService.Format(
                        "Main_AutopilotActionGpu",
                        Math.Round(percent).ToString("0", CultureInfo.InvariantCulture)));
                }
                else
                {
                    parts.Add(LocalizationService.Format("Main_AutopilotActionGpuCustom", gpu));
                }
            }

            string overlay = (actions.OverlayMode ?? "").Trim().ToLowerInvariant();
            if (overlay == "on")
            {
                parts.Add(LocalizationService.Get("Main_AutopilotActionOverlayOn"));
            }
            else if (overlay == "off")
            {
                parts.Add(LocalizationService.Get("Main_AutopilotActionOverlayOff"));
            }

            string timer = (actions.TimerResolutionMode ?? "").Trim().ToLowerInvariant();
            if (timer == "on")
            {
                parts.Add(LocalizationService.Get("Main_AutopilotActionTimerOn"));
            }
            else if (timer == "off")
            {
                parts.Add(LocalizationService.Get("Main_AutopilotActionTimerOff"));
            }

            string keepAwake = (actions.KeepAwakeMode ?? "").Trim().ToLowerInvariant();
            if (keepAwake == "on")
            {
                parts.Add(LocalizationService.Get("Main_AutopilotActionKeepAwakeOn"));
            }
            else if (keepAwake == "off")
            {
                parts.Add(LocalizationService.Get("Main_AutopilotActionKeepAwakeOff"));
            }

            if (actions.MuteNotifications)
            {
                parts.Add(LocalizationService.Get("Main_AutopilotActionMute"));
            }

            return string.Join(" · ", parts);
        }

        private void UpdateWindowHeight()
        {
            var s = SettingsService.Instance.Current;
            double height = 2 + 34;

            if (_isMiniMode && MiniDockBar != null && MiniDockBar.Visibility == Visibility.Visible)
            {
                height += MiniDockBar.Height;
                height *= TextScaleService.Factor;
                Rect miniWorkArea = WindowPlacementHelper.GetMonitorWorkAreaDips(this);
                height = Math.Clamp(height, 140, Math.Max(140, miniWorkArea.Height - 24));
                if (Math.Abs(Height - height) >= 0.1)
                {
                    Height = height;
                    if (s.AnchorToTray)
                    {
                        Top = miniWorkArea.Bottom - Height - 12;
                    }
                }
                return;
            }
            if (PawnIoBanner.Visibility == Visibility.Visible)
            {
                height += PawnIoBanner.Height;
            }
            if (UpdateBanner.Visibility == Visibility.Visible)
            {
                height += UpdateBanner.Height;
            }
            if (UpdateSuccessBanner.Visibility == Visibility.Visible)
            {
                double bannerH = UpdateSuccessBanner.ActualHeight;
                if (bannerH <= 0 || double.IsNaN(bannerH))
                {
                    UpdateSuccessBanner.Measure(new Size(Math.Max(200, Width), double.PositiveInfinity));
                    bannerH = UpdateSuccessBanner.DesiredSize.Height;
                }
                height += bannerH > 0 ? bannerH : 44;
            }

            if (HeroCardBorder.Visibility == Visibility.Visible)
            {
                height += HeroRowDefinition.Height.Value;
            }
            if (CpuLargeChartContainer.Visibility == Visibility.Visible)
            {
                height += CpuLargeChartContainer.Height
                    + CpuLargeChartContainer.Margin.Top
                    + CpuLargeChartContainer.Margin.Bottom;
            }
            if (CoolingModeRow.Visibility == Visibility.Visible)
            {
                height += CoolingRowDefinition.Height.Value;
            }
            if (QuickActionsRow.Visibility == Visibility.Visible)
            {
                height += QuickActionsRow.Height;
            }

            height += TelemetryRowsPanel.Margin.Bottom;

            if (ActiveUtilityBar != null && ActiveUtilityBar.Visibility == Visibility.Visible)
            {
                height += ActiveUtilityBar.Height + ActiveUtilityBar.Margin.Top + ActiveUtilityBar.Margin.Bottom;
            }
            if (CpuSpeedRow.Visibility == Visibility.Visible)
            {
                height += CpuSpeedRow.Height
                    + CpuSpeedSeparator.Height
                    + CpuSpeedSeparator.Margin.Top
                    + CpuSpeedSeparator.Margin.Bottom;
            }
            if (RamRow.Visibility == Visibility.Visible)
            {
                height += RamRow.Height
                    + RamSeparator.Height
                    + RamSeparator.Margin.Top
                    + RamSeparator.Margin.Bottom;
            }
            if (CpuSmallChartRow.Visibility == Visibility.Visible)
            {
                height += CpuSmallChartRow.Height
                    + CpuSmallChartSeparator.Height
                    + CpuSmallChartSeparator.Margin.Top
                    + CpuSmallChartSeparator.Margin.Bottom;
            }
            if (GpuRow.Visibility == Visibility.Visible)
            {
                height += GpuRow.Height;
            }
            if (BdrBottleneckPill != null && BdrBottleneckPill.Visibility == Visibility.Visible)
            {
                height += 24;
            }
            if (GpuHealthRow.Visibility == Visibility.Visible)
            {
                height += GpuHealthRow.Height;
            }
            if (GpuDetailsRow.Visibility == Visibility.Visible)
            {
                height += GpuDetailsRow.Height;
            }
            if (SsdSeparator.Visibility == Visibility.Visible)
            {
                height += SsdSeparator.Height + SsdSeparator.Margin.Top + SsdSeparator.Margin.Bottom;
            }
            if (SsdRowsContainer.Visibility == Visibility.Visible && SsdRowsContainer.Children.Count > 0)
            {
                height += _ssdRows.Count == 0
                    ? 38
                    : _ssdRows.Sum(r => r.Root.Height) + 3;
            }
            if (OverlayRow.Visibility == Visibility.Visible)
            {
                height += OverlayRow.Height;
            }
            if (AutopilotSeparator.Visibility == Visibility.Visible)
            {
                height += AutopilotSeparator.Height
                    + AutopilotSeparator.Margin.Top
                    + AutopilotSeparator.Margin.Bottom;
            }
            if (AutopilotRow.Visibility == Visibility.Visible)
            {
                height += AutopilotRow.Height;
            }

            height *= TextScaleService.Factor;

            Rect monitorWorkArea = WindowPlacementHelper.GetMonitorWorkAreaDips(this);
            double maxWorkHeight = Math.Max(44, monitorWorkArea.Height - 24);
            height = Math.Clamp(height, 44, maxWorkHeight);

            if (Math.Abs(Height - height) < 0.1)
            {
                return;
            }

            Height = height;
            if (s.AnchorToTray)
            {
                Top = monitorWorkArea.Bottom - Height - 12;
            }
        }

        public void PositionAboveTray()
        {
            var s = SettingsService.Instance.Current;
            if (!s.AnchorToTray && s.WindowLeft.HasValue && s.WindowTop.HasValue)
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                Rect savedMonitor = WindowPlacementHelper.GetWorkAreaForSavedPositionDips(
                    s.WindowLeft.Value,
                    s.WindowTop.Value,
                    Width,
                    Height,
                    dpi.DpiScaleX,
                    dpi.DpiScaleY);
                var (clampedLeft, clampedTop) = WindowPlacementHelper.ClampToWorkArea(
                    savedMonitor,
                    s.WindowLeft.Value,
                    s.WindowTop.Value,
                    Width,
                    Height,
                    margin: 8);
                Left = clampedLeft;
                Top = clampedTop;
                return;
            }

            var workArea = SystemParameters.WorkArea;
            Left = workArea.Right - Width - 12;
            Top = workArea.Bottom - Height - 12;
        }

        private SettingsWindow? _settingsWindow;
        private SystemInfoWindow? _systemInfoWindow;
        private StorageCleanupWindow? _storageCleanupWindow;
        private StressTestWindow? _stressTestWindow;
        private HealthCheckWindow? _healthCheckWindow;
        private SessionReportWindow? _sessionReportWindow;
        private HistoryWindow? _historyWindow;
        private StartupManagerWindow? _startupManagerWindow;
        private bool _isChildDialogOpen;

        private void Window_Deactivated(object? sender, EventArgs e)
        {
            if (_isChildDialogOpen || _isClosing || _isExitConfirmationOpen) return;

            var s = SettingsService.Instance.Current;
            if (!s.HideOnFocusLoss || s.AlwaysOnTop) return;

            HideChartTooltips();
            CloseRamBreakdownToolTip();
            if (RamScopeMenu != null)
            {
                RamScopeMenu.IsOpen = false;
            }
            if (ToolsContextMenu != null)
            {
                ToolsContextMenu.IsOpen = false;
            }
            if (PowerProfileMenu != null)
            {
                PowerProfileMenu.IsOpen = false;
            }
            Close();
        }

        private void OnCoolingModeChanged(bool isCooling)
        {
            Dispatcher.Invoke(() =>
            {
                UpdateTheme(PowerPlanService.Instance.ActiveProfile, true);
                UpdateCpuGhzTooltip(HardwareMonitorService.Instance.CurrentSnapshot);
            });
        }

        private void OnProfileChanged()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                UpdateTheme(PowerPlanService.Instance.ActiveProfile, true);
                UpdateActiveProfileLabel();
                UpdateCpuGhzTooltip(HardwareMonitorService.Instance.CurrentSnapshot);
            }));
        }

        private void UpdateActiveProfileLabel()
        {
            var profile = PowerPlanService.Instance.ActiveProfile;
            if (TxtActivePowerProfile == null)
            {
                return;
            }

            string key = profile?.Key ?? "";
            DateTime serviceStartedUtc = PowerPlanService.Instance.ActiveProfileStartedUtc;
            bool planChanged = !string.Equals(_profileDurationKey, key, StringComparison.Ordinal);
            if (planChanged)
            {
                if (_isCopyFeedbackActive)
                {
                    _copyFeedbackTimer?.Stop();
                    _isCopyFeedbackActive = false;
                }
                _profileDurationKey = key;
                _profileStartedUtc = serviceStartedUtc != default ? serviceStartedUtc : DateTime.UtcNow;
                _profileDurationText = "";
                _lastProfileDurationMinutes = -1;
            }
            else if (serviceStartedUtc != default && serviceStartedUtc != _profileStartedUtc)
            {
                _profileStartedUtc = serviceStartedUtc;
                _profileDurationText = "";
                _lastProfileDurationMinutes = -1;
            }

            _profileBaseText = profile == null
                ? ""
                : $"{LocalizationService.GetProfileName(profile)} · {LocalizationService.GetProfileBadge(profile)}";
            _lastProfileDurationMinutes = -1;
            RefreshProfileDurationText();
            TxtActivePowerProfile.ToolTip = profile == null
                ? null
                : LocalizationService.GetProfileDescription(profile);
        }

        /// <summary>
        /// Appends how long the current profile has been active. Formatting runs once per
        /// minute, not per telemetry tick, and no timer or extra poll is involved.
        /// </summary>
        private void RefreshProfileDurationText()
        {
            if (_isCopyFeedbackActive ||
                TxtActivePowerProfile == null ||
                _profileStartedUtc == default ||
                string.IsNullOrEmpty(_profileDurationKey))
            {
                return;
            }

            int minutes = (int)(DateTime.UtcNow - _profileStartedUtc).TotalMinutes;
            if (minutes == _lastProfileDurationMinutes)
            {
                return;
            }

            _lastProfileDurationMinutes = minutes;
            _profileDurationText = minutes <= 0
                ? ""
                : minutes < 60
                    ? LocalizationService.Format("Main_ProfileDurationMinutes", minutes)
                    : LocalizationService.Format("Main_ProfileDurationHours", minutes / 60, minutes % 60);

            TxtActivePowerProfile.Text = _profileDurationText.Length == 0
                ? _profileBaseText
                : $"{_profileBaseText} · {_profileDurationText}";
        }

        private void BtnPowerProfileMenu_Click(object sender, RoutedEventArgs e)
        {
            if (PowerProfileMenu == null)
            {
                return;
            }

            PowerProfileMenu.PlacementTarget = BtnPowerProfileMenu;
            PowerProfileMenu.Placement = PlacementMode.Bottom;
            PowerProfileMenu.HorizontalOffset = 0;
            PowerProfileMenu.VerticalOffset = 2;
            PowerProfileMenu.FlowDirection = FlowDirection;
            PowerProfileMenu.IsOpen = true;
        }

        private void PowerProfileMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (PowerProfileMenu == null)
            {
                return;
            }

            PowerProfileMenu.FlowDirection = FlowDirection;
            BuildPowerProfileMenu();
        }

        private void BuildPowerProfileMenu()
        {
            if (PowerProfileMenu == null)
            {
                return;
            }

            PowerProfileMenu.Items.Clear();

            var settings = SettingsService.Instance.Current;
            string coolingKey = PowerProfiles.GetCooling(settings.PreferredCoolingProfile, settings).Key;
            string gamingKey = PowerProfiles.GetGaming(settings.PreferredGamingProfile, settings).Key;

            int rowIndex = 0;
            AddPowerProfileGroup("Main_ProfileMenu_Cooling", PowerProfiles.GetVisibleCoolingProfiles(settings), coolingKey, ref rowIndex);
            AddPowerProfileMenuSeparator();
            AddPowerProfileGroup("Main_ProfileMenu_CoolingOff", PowerProfiles.GetVisibleGamingProfiles(settings), gamingKey, ref rowIndex);
        }

        private void AddPowerProfileGroup(
            string headerKey,
            IReadOnlyList<PowerProfileDefinition> profiles,
            string selectedKey,
            ref int rowIndex)
        {
            if (PowerProfileMenu == null)
            {
                return;
            }

            string headerText = LocalizationService.Get(headerKey);
            var header = new TextBlock
            {
                Text = headerText,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 1, 0, 0)
            };
            header.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");

            var headerItem = new MenuItem
            {
                Header = header,
                IsEnabled = false,
                Focusable = false,
                Padding = new Thickness(10, 7, 10, 4)
            };
            AutomationProperties.SetName(headerItem, headerText);
            PowerProfileMenu.Items.Add(headerItem);

            foreach (var profile in profiles)
            {
                var item = new MenuItem
                {
                    Header = CreatePowerProfileMenuHeader(profile),
                    Tag = profile.Key,
                    IsCheckable = true,
                    IsChecked = string.Equals(profile.Key, selectedKey, StringComparison.OrdinalIgnoreCase),
                    Style = TryFindResource("PowerProfileMenuItemStyle") as Style
                };
                if (rowIndex % 2 == 1)
                {
                    item.SetResourceReference(Control.BackgroundProperty, "AlternateRowBrush");
                }
                AutomationProperties.SetName(
                    item,
                    $"{LocalizationService.GetProfileName(profile)} · {LocalizationService.GetProfileBadge(profile)}");
                AutomationProperties.SetHelpText(item, LocalizationService.GetProfileDescription(profile));
                item.Click += PowerProfileMenuItem_Click;
                PowerProfileMenu.Items.Add(item);
                rowIndex++;
            }
        }

        private void AddPowerProfileMenuSeparator()
        {
            if (PowerProfileMenu == null)
            {
                return;
            }

            var separator = new Separator();
            if (TryFindResource("DarkMenuSeparatorStyle") is Style separatorStyle)
            {
                separator.Style = separatorStyle;
            }
            PowerProfileMenu.Items.Add(separator);
        }

        private static Grid CreatePowerProfileMenuHeader(PowerProfileDefinition profile)
        {
            var header = new Grid
            {
                VerticalAlignment = VerticalAlignment.Center
            };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var dot = new Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = CreateFrozenBrush(profile.Palette.Accent),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(dot, 0);
            header.Children.Add(dot);

            var name = new TextBlock
            {
                Text = LocalizationService.GetProfileName(profile),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");
            Grid.SetColumn(name, 1);
            header.Children.Add(name);

            var badge = new TextBlock
            {
                Text = LocalizationService.GetProfileBadge(profile),
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            badge.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
            Grid.SetColumn(badge, 2);
            header.Children.Add(badge);

            return header;
        }

        private void PowerProfileMenuItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem { Tag: string key })
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            var profile = PowerProfiles.Resolve(key, settings);
            if (profile == null)
            {
                return;
            }

            if (profile.IsCooling)
            {
                settings.PreferredCoolingProfile = profile.Key;
            }
            else
            {
                settings.PreferredGamingProfile = profile.Key;
            }

            SettingsService.Instance.Save();
            PowerPlanService.Instance.RefreshActiveProfile();
            RefreshPowerProfileMenuChecks();
        }

        private void RefreshPowerProfileMenuChecks()
        {
            if (PowerProfileMenu == null)
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            string coolingKey = PowerProfiles.GetCooling(settings.PreferredCoolingProfile, settings).Key;
            string gamingKey = PowerProfiles.GetGaming(settings.PreferredGamingProfile, settings).Key;

            foreach (var item in PowerProfileMenu.Items.OfType<MenuItem>())
            {
                if (item.Tag is not string key)
                {
                    continue;
                }

                var profile = PowerProfiles.Resolve(key, settings);
                if (profile == null)
                {
                    continue;
                }

                item.IsChecked = string.Equals(
                    key,
                    profile.IsCooling ? coolingKey : gamingKey,
                    StringComparison.OrdinalIgnoreCase);
            }
        }

        internal static bool ShouldUseProfileCoolingToggleColors(PowerProfileDefinition? profile, bool isHighContrast) =>
            !isHighContrast &&
            profile is { IsCooling: true } &&
            !string.Equals(profile.Key, PowerProfiles.CoolingKey, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(profile.Key, PowerProfiles.LegacyKey, StringComparison.OrdinalIgnoreCase);

        private void UpdateTheme(PowerProfileDefinition? profile, bool animate)
        {
            bool isCooling = profile?.IsCooling == true;
            ProfilePalette palette = profile?.Palette ?? PowerProfiles.GamingHighProfile.Palette;

            Color target1 = ParseColor(palette.BannerTop);
            Color target2 = ParseColor(palette.BannerBottom);
            if (ThemeService.IsHighContrast)
            {
                target1 = SystemColors.WindowColor;
                target2 = SystemColors.WindowColor;
            }

            if (animate)
            {
                var anim1 = new ColorAnimation(target1, TimeSpan.FromMilliseconds(400));
                var anim2 = new ColorAnimation(target2, TimeSpan.FromMilliseconds(400));
                GradStop1.BeginAnimation(GradientStop.ColorProperty, anim1);
                GradStop2.BeginAnimation(GradientStop.ColorProperty, anim2);
            }
            else
            {
                GradStop1.Color = target1;
                GradStop2.Color = target2;
            }

            ApplyFanTheme(palette, isCooling);

            if (TxtMiniCoolingState != null && BtnMiniCoolingToggle != null)
            {
                TxtMiniCoolingState.Text = LocalizationService.Get(
                    isCooling ? "Main_MiniCoolingOn" : "Main_MiniCoolingOff");
                string profileLabel = profile != null
                    ? LocalizationService.GetProfileName(profile)
                    : LocalizationService.Get("Common_Unknown");
                BtnMiniCoolingToggle.ToolTip = $"{TxtMiniCoolingState.Text} · {profileLabel}";
                bool useProfileToggle = ShouldUseProfileCoolingToggleColors(profile, ThemeService.IsHighContrast);
                if (isCooling)
                {
                    BtnMiniCoolingToggle.Background = useProfileToggle
                        ? GetFrozenBrush(ParseColor(palette.ToggleTrack))
                        : ThemeService.GetBrush(ThemeService.IsHighContrast ? "AccentBrush" : "AccentButtonBrush");
                    BtnMiniCoolingToggle.Foreground = useProfileToggle
                        ? GetFrozenBrush(ParseColor(palette.ToggleText))
                        : ThemeService.GetBrush("AccentButtonTextBrush");
                }
                else
                {
                    BtnMiniCoolingToggle.Background = profile != null
                        ? GetFrozenBrush(ParseColor(palette.ToggleTrack))
                        : ThemeService.GetBrush("InputBackgroundBrush");
                    BtnMiniCoolingToggle.Foreground = profile != null
                        ? GetFrozenBrush(ParseColor(palette.ToggleText))
                        : ThemeService.GetBrush("TextPrimaryBrush");
                }
            }

            if (isCooling)
            {
                // Cooling and Legacy keep the exact original blue ON treatment; Eco uses its own palette.
                bool useProfileToggle = ShouldUseProfileCoolingToggleColors(profile, ThemeService.IsHighContrast);
                TogglePillBorder.Width = LocalizationService.Instance.IsArabic ? 68 : 48;
                TogglePillBorder.Background = useProfileToggle
                    ? GetFrozenBrush(ParseColor(palette.ToggleTrack))
                    : ThemeService.GetBrush(ThemeService.IsHighContrast ? "AccentBrush" : "AccentButtonBrush");
                TxtToggleState.Text = LocalizationService.Get("Common_On");
                TxtToggleState.Foreground = useProfileToggle
                    ? GetFrozenBrush(ParseColor(palette.ToggleText))
                    : ThemeService.GetBrush("AccentButtonTextBrush");
                TxtToggleState.HorizontalAlignment = HorizontalAlignment.Left;
                TxtToggleState.Margin = new Thickness(7, 0, 0, 0);

                ToggleThumb.Fill = useProfileToggle
                    ? GetFrozenBrush(ParseColor(palette.ToggleThumb))
                    : ThemeService.GetBrush("AccentButtonTextBrush");
                ToggleThumb.HorizontalAlignment = HorizontalAlignment.Right;
                ToggleThumb.Margin = new Thickness(0, 0, 0, 0);
            }
            else if (profile != null)
            {
                // Gaming profiles carry their own tier accent on the OFF toggle.
                TogglePillBorder.Width = LocalizationService.Instance.IsArabic ? 68 : 48;
                TogglePillBorder.Background = GetFrozenBrush(ParseColor(palette.ToggleTrack));
                TxtToggleState.Text = LocalizationService.Get("Common_Off");
                TxtToggleState.Foreground = GetFrozenBrush(ParseColor(palette.ToggleText));
                TxtToggleState.HorizontalAlignment = HorizontalAlignment.Right;
                TxtToggleState.Margin = new Thickness(0, 0, 7, 0);

                ToggleThumb.Fill = GetFrozenBrush(ParseColor(palette.ToggleThumb));
                ToggleThumb.HorizontalAlignment = HorizontalAlignment.Left;
                ToggleThumb.Margin = new Thickness(0, 0, 0, 0);
            }
            else
            {
                // No CryoTray profile is active; keep the original neutral OFF state.
                TogglePillBorder.Width = LocalizationService.Instance.IsArabic ? 68 : 48;
                TogglePillBorder.Background = ThemeService.GetBrush("ToggleOffTrackBrush");
                TxtToggleState.Text = LocalizationService.Get("Common_Off");
                TxtToggleState.Foreground = ThemeService.GetBrush("ToggleOffTextBrush");
                TxtToggleState.HorizontalAlignment = HorizontalAlignment.Right;
                TxtToggleState.Margin = new Thickness(0, 0, 7, 0);

                ToggleThumb.Fill = ThemeService.GetBrush("ToggleOffThumbBrush");
                ToggleThumb.HorizontalAlignment = HorizontalAlignment.Left;
                ToggleThumb.Margin = new Thickness(0, 0, 0, 0);
            }

            if (ThemeService.IsHighContrast && !isCooling)
            {
                TogglePillBorder.Background = ThemeService.GetBrush("WindowBackgroundBrush");
                TxtToggleState.Foreground = ThemeService.GetBrush("TextPrimaryBrush");
                ToggleThumb.Fill = ThemeService.GetBrush("TextPrimaryBrush");
            }

            DrawCpuChart();
        }

        private static Color ParseColor(string hex) =>
            (Color)ColorConverter.ConvertFromString(hex);

        private void ApplyFanTheme(ProfilePalette palette, bool isCooling)
        {
            Color accent = ParseColor(palette.FanAccent);
            Color ring = ParseColor(palette.FanRing);
            Color circuits = ParseColor(palette.FanCircuit);
            Color dots = ParseColor(palette.FanDots);
            Color tileTop = ParseColor(palette.FanTileTop);
            Color tileMiddle = ParseColor(palette.FanTileMiddle);
            Color tileBottom = ParseColor(palette.FanTileBottom);
            Color petalTop = ParseColor(palette.PetalTop);
            Color petalMiddle = ParseColor(palette.PetalMiddle);
            Color petalBottom = ParseColor(palette.PetalBottom);
            Color petalOutline = ParseColor(palette.PetalOutline);
            Color petalVein = ParseColor(palette.PetalVein);

            FanTile.BorderBrush = GetFrozenBrush(accent);
            FanGlowEffect.Color = accent;
            FanGlowEffect.Opacity = isCooling ? 0.55 : 0.5;
            FanTileStop1.Color = tileTop;
            FanTileStop2.Color = tileMiddle;
            FanTileStop3.Color = tileBottom;
            FanPetalStop1.Color = petalTop;
            FanPetalStop2.Color = petalMiddle;
            FanPetalStop3.Color = petalBottom;
            FanPetals.Stroke = GetFrozenBrush(petalOutline);
            FanPetalVeins.Stroke = GetFrozenBrush(petalVein);
            FanOuterRing.Stroke = GetFrozenBrush(accent);
            FanInnerRing.Stroke = GetFrozenBrush(ring);
            FanCircuitTraces.Stroke = GetFrozenBrush(circuits);
            FanRimDots.Fill = GetFrozenBrush(dots);
            FanPetalGlint.Opacity = isCooling ? 0.8 : 0.6;

            if (_fanAnimation != null)
            {
                StopFanAnimation();
                _fanAnimation.Duration = TimeSpan.FromSeconds(isCooling ? 0.9 : 3.5);
                StartFanAnimation();
            }
        }

        private void OnTelemetryUpdated(HardwareSnapshot snapshot)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsVisible || WindowState == WindowState.Minimized)
                {
                    return;
                }

                UpdateTelemetryUI(snapshot);
            }));
        }

        private void UpdateTelemetryUI(HardwareSnapshot snapshot)
        {
            var s = SettingsService.Instance.Current;
            bool isFahrenheit = s.TemperatureUnit == "Fahrenheit";
            string unit = isFahrenheit ? "°F" : "°C";

            PawnIoBanner.Visibility = snapshot.PawnIoInstalled
                ? Visibility.Collapsed
                : Visibility.Visible;

            // Hero Card
            TxtCpuModel.Text = string.IsNullOrWhiteSpace(snapshot.CpuName)
                ? LocalizationService.Get("Common_NotReported")
                : snapshot.CpuName;
            TxtCpuCores.Text = snapshot.CpuCores > 0
                ? LocalizationService.Format("Main_CpuProcessor", snapshot.CpuCores)
                : string.Empty;
            if (double.IsFinite(snapshot.CpuTemp) && snapshot.CpuTemp > 0)
            {
                double cpuT = isFahrenheit ? (snapshot.CpuTemp * 9 / 5 + 32) : snapshot.CpuTemp;
                TxtHeroTemp.Text = $"{Math.Round(cpuT)}";
            }
            else
            {
                TxtHeroTemp.Text = "--";
            }
            TxtHeroUnit.Text = unit;
            if (TxtMiniCpuTemp != null)
            {
                TxtMiniCpuTemp.Text = $"{TxtHeroTemp.Text}{unit}";
                bool cpuHot = double.IsFinite(snapshot.CpuTemp) && snapshot.CpuTemp >= s.HighTempThresholdCpu;
                TxtMiniCpuTemp.Foreground = ThemeService.GetBrush(cpuHot ? "DangerTextBrush" : "TextPrimaryBrush");
            }
            if (TxtMiniCpuSub != null)
            {
                string loadText = double.IsFinite(snapshot.CpuLoad) ? $"{Math.Round(snapshot.CpuLoad)}%" : "--%";
                string wattsText = snapshot.CpuPackageWatts.HasValue ? $"{snapshot.CpuPackageWatts.Value}W" : "--W";
                TxtMiniCpuSub.Text = $"{loadText} · {wattsText}";
            }

            // CPU Speed & Small CPU label
            TxtCpuSmallLabel.Text = FormatCpuSmallRowLabel(snapshot.CpuName, snapshot.CpuVendor);
            TxtCpuClockRatio.Text = FormatCpuClockReadout(
                snapshot.CpuGhz, snapshot.CpuBaseGhz, snapshot.CpuMaxGhz, s.ShowCpuBaseSpeed);
            UpdateCpuGhzTooltip(snapshot);
            TxtCpuLoad.Text = double.IsFinite(snapshot.CpuLoad)
                ? $"{Math.Round(snapshot.CpuLoad)}%"
                : "--%";
            RefreshProfileDurationText();
            TxtCpuPackageWatts.Text = snapshot.CpuPackageWatts.HasValue
                ? $"{snapshot.CpuPackageWatts.Value}W"
                : "--W";
            TxtCpuPackagePowerPopup.Text = FormatPackagePower(snapshot.CpuPackageWatts);

            // RAM Row
            if (double.IsFinite(snapshot.RamUsedGb) &&
                double.IsFinite(snapshot.RamTotalGb) &&
                snapshot.RamTotalGb > 0)
            {
                TxtRamRatio.Text = string.Format(
                    CultureInfo.InvariantCulture,
                    "{0:0.0} / {1:0.0}",
                    snapshot.RamUsedGb,
                    snapshot.RamTotalGb);
                TxtRamPercent.Text = double.IsFinite(snapshot.RamUsagePercent)
                    ? $"{Math.Round(snapshot.RamUsagePercent)}%"
                    : "--%";
            }
            else
            {
                TxtRamRatio.Text = "-- / --";
                TxtRamPercent.Text = "--%";
            }
            UpdateMemoryBreakdownUi(snapshot);
            if (TxtMiniRamPercent != null)
            {
                TxtMiniRamPercent.Text = TxtRamPercent.Text;
            }
            if (TxtMiniRamRatio != null)
            {
                TxtMiniRamRatio.Text = $"{TxtRamRatio.Text} GB";
            }

            // GPU Row
            TxtGpuLabel.Text = LocalizationService.Get("Main_GpuLabel");
            if (double.IsFinite(snapshot.GpuTemp) && snapshot.GpuTemp > 0)
            {
                double gpuT = isFahrenheit ? (snapshot.GpuTemp * 9 / 5 + 32) : snapshot.GpuTemp;
                TxtGpuTemp.Text = $"{Math.Round(gpuT)}{unit}";
            }
            else
            {
                TxtGpuTemp.Text = $"--{unit}";
            }
            TxtGpuPower.Text = snapshot.GpuPowerWatts.HasValue
                ? $"{snapshot.GpuPowerWatts.Value}W"
                : "--W";
            TxtGpuLoad.Text = double.IsFinite(snapshot.GpuLoad)
                ? $"{Math.Round(snapshot.GpuLoad)}%"
                : "--%";
            TxtGpuVendor.Text = snapshot.GpuVendor?.Trim() ?? "";
            TxtGpuVendor.Visibility = string.IsNullOrWhiteSpace(TxtGpuVendor.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
            string fullGpuName = snapshot.GpuName?.Trim() ?? "";
            TxtGpuName.Text = CompactGpuName(fullGpuName);
            TxtGpuName.ToolTip = string.IsNullOrWhiteSpace(fullGpuName)
                ? null
                : fullGpuName;
            if (TxtMiniGpuTemp != null)
            {
                TxtMiniGpuTemp.Text = TxtGpuTemp.Text;
                bool gpuHot = double.IsFinite(snapshot.GpuTemp) && snapshot.GpuTemp >= s.HighTempThresholdGpu;
                TxtMiniGpuTemp.Foreground = ThemeService.GetBrush(gpuHot ? "DangerTextBrush" : "TextPrimaryBrush");
            }
            if (TxtMiniGpuSub != null)
            {
                string loadText = double.IsFinite(snapshot.GpuLoad) ? $"{Math.Round(snapshot.GpuLoad)}%" : "--%";
                string wattsText = snapshot.GpuPowerWatts.HasValue ? $"{snapshot.GpuPowerWatts.Value}W" : "--W";
                TxtMiniGpuSub.Text = $"{loadText} · {wattsText}";
            }

            if (snapshot.CpuPackageWatts.HasValue || snapshot.GpuPowerWatts.HasValue)
            {
                double totalW = (snapshot.CpuPackageWatts ?? 0) + (snapshot.GpuPowerWatts ?? 0);
                int roundedTotalW = (int)Math.Round(totalW);
                string totalTip = LocalizationService.Format("Main_TotalPowerTooltip", roundedTotalW);
                TxtCpuPackageWatts.ToolTip = totalTip;
                if (MiniDockBar != null)
                {
                    MiniDockBar.ToolTip = totalTip;
                }
                if (TxtMiniTotalPower != null)
                {
                    TxtMiniTotalPower.Text = LocalizationService.Format("Main_TotalPowerFormat", roundedTotalW);
                    TxtMiniTotalPower.Visibility = Visibility.Visible;
                }
            }
            else
            {
                if (MiniDockBar != null)
                {
                    MiniDockBar.ToolTip = null;
                }
                if (TxtMiniTotalPower != null)
                {
                    TxtMiniTotalPower.Visibility = Visibility.Collapsed;
                }
            }

            double? hotspotT = snapshot.GpuHotspotTemp.HasValue
                ? (isFahrenheit ? snapshot.GpuHotspotTemp.Value * 9 / 5 + 32 : snapshot.GpuHotspotTemp.Value)
                : null;
            double? vramT = snapshot.GpuVramTemp.HasValue
                ? (isFahrenheit ? snapshot.GpuVramTemp.Value * 9 / 5 + 32 : snapshot.GpuVramTemp.Value)
                : null;
            TxtGpuHotspot.Text = hotspotT.HasValue
                ? $"{Math.Round(hotspotT.Value)}{unit}"
                : "--";
            TxtGpuVram.Text = vramT.HasValue
                ? $"{Math.Round(vramT.Value)}{unit}"
                : "--";
            TxtGpuFan.Text = snapshot.GpuFanRpm.HasValue
                ? $"{snapshot.GpuFanRpm.Value} {LocalizationService.Get("Main_RpmUnit")}"
                : "--";
            TxtGpuVramUsage.Text = FormatGpuVramUsage(snapshot);
            bool vramHigh = snapshot.GpuVramUsedMb.HasValue &&
                            snapshot.GpuVramTotalMb.HasValue &&
                            snapshot.GpuVramTotalMb.Value > 0 &&
                            (snapshot.GpuVramUsedMb.Value / snapshot.GpuVramTotalMb.Value) >= 0.92;
            if (vramHigh)
            {
                _vramHighSinceUtc ??= DateTime.UtcNow;
                bool sustained = (DateTime.UtcNow - _vramHighSinceUtc.Value).TotalSeconds >= 15.0;
                TxtGpuVramUsage.Foreground = ThemeService.GetBrush(sustained ? "WarningTextBrush" : "TextPrimaryBrush");
            }
            else
            {
                _vramHighSinceUtc = null;
                TxtGpuVramUsage.Foreground = ThemeService.GetBrush("TextPrimaryBrush");
            }
            TxtGpuClocks.Text = FormatGpuClocks(snapshot);
            TxtGpuThrottle.Text = CompactThrottleReason(snapshot.GpuThrottleReason);
            TxtGpuThrottle.ToolTip = string.IsNullOrWhiteSpace(snapshot.GpuThrottleReason)
                ? null
                : snapshot.GpuThrottleReason;
            UpdateGpuOverviewTooltip(snapshot);
            ApplyTelemetryVisibility(s);

            // SSD Rows (rendered before height update so height reflects visible & graphed drives)
            RenderSsdRows(snapshot.StorageDrives, isFahrenheit, unit);
            RefreshActiveUtilityBar(updateHeight: false);
            UpdateWindowHeight();

            InvalidateCharts();

            if (CpuCoresPopup.IsOpen)
            {
                UpdateCpuCoreItems(snapshot);
            }
        }

        private void InvalidateCharts()
        {
            _chartsDirty = true;
        }

        private bool ShouldThrottleUnfocusedChartRedraw()
        {
            if (IsActive || _cpuHoverActive || _gpuHoverActive || _activeHoverDriveRow != null)
            {
                return false;
            }

            return DateTime.UtcNow - _lastChartRedrawUtc < UnfocusedChartRedrawInterval;
        }

        private void ChartRenderTimer_Tick(object? sender, EventArgs e)
        {
            if (!_chartsDirty || !IsVisible || WindowState == WindowState.Minimized)
            {
                return;
            }

            if (ShouldThrottleUnfocusedChartRedraw())
            {
                return;
            }

            _chartsDirty = false;
            _lastChartRedrawUtc = DateTime.UtcNow;
            if (_isMiniMode)
            {
                DrawMiniCharts();
                return;
            }
            DrawCpuChart();
            DrawGpuChart();
        }

        private void DrawMiniCharts()
        {
            if (!_isMiniMode || MiniDockBar == null || MiniDockBar.Visibility != Visibility.Visible)
            {
                return;
            }

            var samples = HardwareMonitorService.Instance.RingBuffer.GetRecentSamples(_timeframeSamples);
            if (samples.Count == 0)
            {
                return;
            }

            _miniChartSamples = samples;
            var settings = SettingsService.Instance.Current;
            bool isFahrenheit = string.Equals(settings.TemperatureUnit, "Fahrenheit", StringComparison.OrdinalIgnoreCase);

            var activeProfile = GetCpuSampleProfile(samples[^1]);
            var cpuColor = ParseColor(activeProfile.Palette.ChartLine);
            var gpuColor = Color.FromRgb(124, 179, 66);

            DrawMiniSparkline(
                MiniCpuChartCanvas,
                samples,
                isCpu: true,
                isFahrenheit,
                cpuColor,
                out _miniCpuMinV,
                out _miniCpuMaxV);
            DrawMiniSparkline(
                MiniGpuChartCanvas,
                samples,
                isCpu: false,
                isFahrenheit,
                gpuColor,
                out _miniGpuMinV,
                out _miniGpuMaxV);
        }

        private void DrawMiniSparkline(
            Canvas? canvas,
            List<TelemetrySample> samples,
            bool isCpu,
            bool isFahrenheit,
            Color strokeColor,
            out double minOut,
            out double maxOut)
        {
            minOut = 25;
            maxOut = 90;
            if (canvas == null)
            {
                return;
            }

            double w = canvas.ActualWidth;
            double h = canvas.ActualHeight;
            if (w < 10 || h < 10)
            {
                return;
            }

            canvas.Children.Clear();
            int validCount = 0;
            double rawMin = double.MaxValue;
            double rawMax = double.MinValue;
            for (int i = 0; i < samples.Count; i++)
            {
                double v = isCpu ? samples[i].CpuTemp : samples[i].GpuTemp;
                if (!double.IsFinite(v) || v <= 0)
                {
                    continue;
                }
                if (isFahrenheit)
                {
                    v = v * 9.0 / 5.0 + 32.0;
                }
                if (v < rawMin) rawMin = v;
                if (v > rawMax) rawMax = v;
                validCount++;
            }

            if (validCount < 2)
            {
                return;
            }

            double minV = Math.Floor(rawMin - 4);
            double maxV = Math.Ceiling(rawMax + 4);
            if (maxV - minV < 10)
            {
                maxV = minV + 10;
            }

            minOut = minV;
            maxOut = maxV;

            double padTop = 6;
            double padBottom = 4;
            double plotH = Math.Max(4, h - padTop - padBottom);
            double stepX = w / Math.Max(1, validCount - 1);
            var brushes = GetMiniSparklineBrushes(strokeColor);

            var visual = new DrawingVisual();
            using (DrawingContext dc = visual.RenderOpen())
            {
                dc.DrawLine(MiniSparklineGridPen, new Point(0, padTop + plotH * 0.5), new Point(w, padTop + plotH * 0.5));

                var lineGeo = new StreamGeometry();
                var fillGeo = new StreamGeometry();
                Point lastPoint = default;
                double peakVal = double.MinValue;
                Point peakPoint = default;
                int idx = 0;

                using (var lg = lineGeo.Open())
                using (var fg = fillGeo.Open())
                {
                    for (int i = 0; i < samples.Count; i++)
                    {
                        double v = isCpu ? samples[i].CpuTemp : samples[i].GpuTemp;
                        if (!double.IsFinite(v) || v <= 0)
                        {
                            continue;
                        }
                        if (isFahrenheit)
                        {
                            v = v * 9.0 / 5.0 + 32.0;
                        }

                        double x = idx * stepX;
                        double norm = Math.Clamp((v - minV) / (maxV - minV), 0, 1);
                        double y = padTop + plotH * (1.0 - norm);
                        var pt = new Point(x, y);

                        if (v >= peakVal)
                        {
                            peakVal = v;
                            peakPoint = pt;
                        }

                        if (idx == 0)
                        {
                            lg.BeginFigure(pt, false, false);
                            fg.BeginFigure(new Point(x, h), true, true);
                            fg.LineTo(pt, false, false);
                        }
                        else
                        {
                            lg.LineTo(pt, true, false);
                            fg.LineTo(pt, false, false);
                        }

                        lastPoint = pt;
                        idx++;
                    }

                    fg.LineTo(new Point(lastPoint.X, h), false, false);
                }

                lineGeo.Freeze();
                fillGeo.Freeze();

                dc.DrawGeometry(brushes.FillBrush, null, fillGeo);
                dc.DrawGeometry(null, brushes.LinePen, lineGeo);
                dc.DrawEllipse(brushes.DotBrush, null, peakPoint, 2.5, 2.5);
            }

            canvas.Children.Add(new VisualHost(visual));
        }

        private sealed class VisualHost : FrameworkElement
        {
            private readonly Visual _visual;
            public VisualHost(Visual visual)
            {
                _visual = visual;
                AddVisualChild(_visual);
                IsHitTestVisible = false;
            }
            protected override int VisualChildrenCount => 1;
            protected override Visual GetVisualChild(int index) => _visual;
        }

        private static string FormatGpuVramUsage(HardwareSnapshot snapshot)
        {
            if (!snapshot.GpuVramUsedMb.HasValue ||
                !snapshot.GpuVramTotalMb.HasValue ||
                !double.IsFinite(snapshot.GpuVramUsedMb.Value) ||
                !double.IsFinite(snapshot.GpuVramTotalMb.Value) ||
                snapshot.GpuVramTotalMb.Value <= 0)
            {
                return "--";
            }

            return string.Format(
                CultureInfo.InvariantCulture,
                "{0:0.0} / {1:0.0} GB",
                snapshot.GpuVramUsedMb.Value / 1024.0,
                snapshot.GpuVramTotalMb.Value / 1024.0);
        }

        internal static string FormatGpuClocks(HardwareSnapshot snapshot)
        {
            if (!snapshot.GpuCoreClockMhz.HasValue && !snapshot.GpuMemoryClockMhz.HasValue)
            {
                return "--";
            }

            string core = snapshot.GpuCoreClockMhz.HasValue
                ? snapshot.GpuCoreClockMhz.Value.ToString("0", CultureInfo.InvariantCulture)
                : "--";
            string memory = snapshot.GpuMemoryClockMhz.HasValue
                ? snapshot.GpuMemoryClockMhz.Value.ToString("0", CultureInfo.InvariantCulture)
                : "--";
            return $"{core}/{memory} MHz";
        }

        internal static string CompactThrottleReason(string? reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
            {
                return "--";
            }

            string compact = reason.Trim();
            int separator = compact.LastIndexOf('-');
            if (separator >= 0 && separator + 1 < compact.Length)
            {
                compact = compact[(separator + 1)..].Trim();
            }

            return compact.Length > 18 ? compact[..18] : compact;
        }

        internal static string FormatCpuClockReadout(double cpuGhz, double cpuBaseGhz, double cpuMaxGhz, bool showBaseSpeed)
        {
            string clockNow = double.IsFinite(cpuGhz) && cpuGhz > 0
                ? cpuGhz.ToString("0.00", CultureInfo.InvariantCulture)
                : "--";
            if (!showBaseSpeed)
            {
                return clockNow;
            }

            double baseVal = double.IsFinite(cpuBaseGhz) && cpuBaseGhz > 0 ? cpuBaseGhz : cpuMaxGhz;
            string clockBase = double.IsFinite(baseVal) && baseVal > 0
                ? baseVal.ToString("0.00", CultureInfo.InvariantCulture)
                : "--";
            return $"{clockNow} / {clockBase}";
        }

        private void UpdateCpuGhzTooltip(HardwareSnapshot? snapshot)
        {
            if (TxtCpuGhzTooltipTitle == null || TxtCpuGhzTooltipDetail == null ||
                BdrCpuGhzUnit == null || CpuGhzToolTip == null)
            {
                return;
            }

            double baseGhz = snapshot != null && double.IsFinite(snapshot.CpuBaseGhz) && snapshot.CpuBaseGhz > 0
                ? snapshot.CpuBaseGhz
                : (snapshot != null && double.IsFinite(snapshot.CpuMaxGhz) && snapshot.CpuMaxGhz > 0
                    ? snapshot.CpuMaxGhz
                    : double.NaN);
            double boostPeakGhz = snapshot != null ? snapshot.CpuBoostPeakGhz : double.NaN;

            CpuPlanPowerLimits limits = PowerPlanService.Instance.GetActiveCpuPowerLimits();
            var (title, detail) = FormatCpuPlanSpeedTooltip(limits, baseGhz, boostPeakGhz);

            TxtCpuGhzTooltipTitle.Text = title;
            TxtCpuGhzTooltipDetail.Text = detail;
            CpuGhzToolTip.FlowDirection = LocalizationService.Instance.IsArabic
                ? System.Windows.FlowDirection.RightToLeft
                : System.Windows.FlowDirection.LeftToRight;
            AutomationProperties.SetHelpText(BdrCpuGhzUnit, $"{title}. {detail}");
        }

        private void UpdateGpuOverviewTooltip(HardwareSnapshot? snapshot)
        {
            if (TxtGpuOverviewTitle == null || TxtGpuOverviewDetail == null ||
                GpuOverviewPanel == null || GpuOverviewToolTip == null)
            {
                return;
            }

            var (title, detail) = FormatGpuOverviewTooltip(snapshot);
            TxtGpuOverviewTitle.Text = title;
            TxtGpuOverviewDetail.Text = detail;
            GpuOverviewToolTip.FlowDirection = LocalizationService.Instance.IsArabic
                ? System.Windows.FlowDirection.RightToLeft
                : System.Windows.FlowDirection.LeftToRight;
            AutomationProperties.SetHelpText(GpuOverviewPanel, $"{title}. {detail}");

            if (BdrBottleneckPill != null && TxtBottleneckPill != null)
            {
                Visibility prevVis = BdrBottleneckPill.Visibility;
                var bottleneck = BottleneckDetector.Classify(snapshot);
                if (bottleneck.Kind == BottleneckKind.None)
                {
                    BdrBottleneckPill.Visibility = Visibility.Collapsed;
                }
                else
                {
                    TxtBottleneckPill.Text = LocalizationService.Get(bottleneck.LocalizationKey);
                    var pillBrush = bottleneck.IsWarning
                        ? ThemeService.GetBrush("WarningTextBrush")
                        : ThemeService.GetBrush("AccentTextBrush");
                    TxtBottleneckPill.Foreground = pillBrush;
                    if (DotBottleneckStatus != null)
                    {
                        DotBottleneckStatus.Fill = pillBrush;
                    }
                    BdrBottleneckPill.BorderBrush = Brushes.Transparent;
                    BdrBottleneckPill.Background = Brushes.Transparent;
                    BdrBottleneckPill.Visibility = Visibility.Visible;
                }

                if (BdrBottleneckPill.Visibility != prevVis)
                {
                    UpdateWindowHeight();
                }
            }
        }

        internal static (string Title, string Detail) FormatGpuOverviewTooltip(HardwareSnapshot? snapshot)
        {
            string fullName = snapshot?.GpuName?.Trim() ?? "";
            string title = string.IsNullOrWhiteSpace(fullName)
                ? LocalizationService.Get("Main_GpuLabel")
                : fullName;

            if (snapshot == null)
            {
                return (title, LocalizationService.Get("Main_GpuDetailsUnavailable"));
            }

            var parts = new List<string>(3);
            string vram = FormatGpuVramUsage(snapshot);
            if (!string.Equals(vram, "--", StringComparison.Ordinal))
            {
                parts.Add($"{LocalizationService.Get("Main_GpuVramUsageLabel")}: {vram}");
            }

            if (snapshot.GpuVramSharedUsedMb.HasValue && snapshot.GpuVramSharedUsedMb.Value >= 64.0)
            {
                parts.Add($"{LocalizationService.Get("Main_GpuSharedVramLabel")}: {snapshot.GpuVramSharedUsedMb.Value / 1024.0:0.00} GB");
            }

            string clocks = FormatGpuClocks(snapshot);
            if (!string.Equals(clocks, "--", StringComparison.Ordinal))
            {
                parts.Add($"{LocalizationService.Get("Main_GpuClocksLabel")}: {clocks}");
            }

            string throttle = CompactThrottleReason(snapshot.GpuThrottleReason);
            if (!string.Equals(throttle, "--", StringComparison.Ordinal))
            {
                parts.Add($"{LocalizationService.Get("Main_GpuThrottleLabel")}: {throttle}");
            }

            var bottleneck = BottleneckDetector.Classify(snapshot);
            if (bottleneck.Kind != BottleneckKind.None)
            {
                parts.Add(LocalizationService.Get(bottleneck.LocalizationKey));
            }

            string detail = parts.Count > 0
                ? string.Join(" · ", parts)
                : LocalizationService.Get("Main_GpuDetailsUnavailable");
            return (title, detail);
        }

        private void OnUtilityTimerChanged()
        {
            if (_isClosing || Dispatcher.HasShutdownStarted)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                RefreshActiveUtilityBar(updateHeight: true);
                RefreshQuickActions();
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosing)
                {
                    RefreshActiveUtilityBar(updateHeight: true);
                    RefreshQuickActions();
                }
            }));
        }

        private void OnDownloadTimerChanged(DownloadTimerStatus _)
        {
            OnUtilityTimerChanged();
        }

        private void OnCryoBootStatusChanged(CryoBootQueueStatus _)
        {
            OnUtilityTimerChanged();
        }

        private void OnGameReadyStateChanged(bool _)
        {
            OnUtilityTimerChanged();
        }

        private void OnAutoGameSuiteChanged()
        {
            Dispatcher.BeginInvoke(RefreshQuickActions);
        }

        private void RefreshActiveUtilityBar(bool updateHeight)
        {
            if (ActiveUtilityBar == null || TxtActiveUtilityStatus == null)
            {
                return;
            }

            bool keepActive = KeepAwakeService.Instance.IsActive;
            bool gameReadyActive = GameReadyService.Instance.IsActive;
            bool downloadActive = DownloadTimerService.Instance.IsArmed;
            bool cryoBootActive = StartupDelayService.Instance.IsQueueActive;
            DateTime? pausedUntil = (System.Windows.Application.Current as App)?.CoolingPausedUntilUtc;
            TimeSpan? pauseRemaining = pausedUntil.HasValue && pausedUntil.Value > DateTime.UtcNow
                ? pausedUntil.Value - DateTime.UtcNow
                : null;

            void CollapseUtilityBar()
            {
                if (ActiveUtilityBar.Visibility == Visibility.Collapsed && _lastActiveUtilitySignature.Length == 0)
                {
                    return;
                }

                _lastActiveUtilitySignature = "";
                _activeUtilityPrimaryKind = "";
                TxtActiveUtilityStatus.Text = "";
                if (BtnStopActiveUtility != null)
                {
                    string fallback = LocalizationService.Get("Main_ActiveTimer_StopAutomation");
                    BtnStopActiveUtility.ToolTip = fallback;
                    AutomationProperties.SetName(BtnStopActiveUtility, fallback);
                }
                ActiveUtilityBar.Visibility = Visibility.Collapsed;
                if (updateHeight)
                {
                    UpdateWindowHeight();
                }
            }

            if (!SettingsService.Instance.Current.ShowActiveUtilityBar)
            {
                CollapseUtilityBar();
                return;
            }

            if (!keepActive && !gameReadyActive && !downloadActive && !cryoBootActive && !pauseRemaining.HasValue)
            {
                CollapseUtilityBar();
                return;
            }

            KeepAwakeStatus? keepStatus = keepActive ? KeepAwakeService.Instance.GetStatus() : null;
            DownloadTimerStatus? downloadStatus = downloadActive ? DownloadTimerService.Instance.CurrentStatus : null;
            CryoBootQueueStatus? cryoBootStatus = cryoBootActive ? StartupDelayService.Instance.CurrentStatus : null;
            var (text, primaryKind, anyActive) = FormatActiveUtilityDisplay(keepStatus, downloadStatus, pauseRemaining, cryoBootStatus, gameReadyActive);
            if (!anyActive)
            {
                CollapseUtilityBar();
                return;
            }

            _activeUtilityPrimaryKind = primaryKind;
            string signature = $"{primaryKind}|{text}";
            bool visibilityChanged = ActiveUtilityBar.Visibility != Visibility.Visible;
            if (!visibilityChanged && string.Equals(_lastActiveUtilitySignature, signature, StringComparison.Ordinal))
            {
                return;
            }

            _lastActiveUtilitySignature = signature;
            TxtActiveUtilityStatus.Text = text;
            TxtActiveUtilityStatus.ToolTip = text;
            if (BtnStopActiveUtility != null)
            {
                string stopTip = ResolveActiveUtilityStopTooltip(primaryKind);
                BtnStopActiveUtility.ToolTip = stopTip;
                AutomationProperties.SetName(BtnStopActiveUtility, stopTip);
            }
            if (visibilityChanged)
            {
                ActiveUtilityBar.Visibility = Visibility.Visible;
                if (updateHeight)
                {
                    UpdateWindowHeight();
                }
            }
        }

        internal static (string Text, string PrimaryKind, bool AnyActive) FormatActiveUtilityDisplay(
            KeepAwakeStatus? keepStatus,
            DownloadTimerStatus? downloadStatus,
            TimeSpan? pauseRemaining,
            CryoBootQueueStatus? cryoBootStatus = null,
            bool gameReadyActive = false)
        {
            var segments = new List<string>(4);
            string primaryKind = "";

            if (downloadStatus != null && downloadStatus.Phase != DownloadTimerPhase.Disarmed)
            {
                primaryKind = "download";
                segments.Add(FormatDownloadTimerSummary(downloadStatus));
            }

            if (cryoBootStatus != null && cryoBootStatus.IsActive)
            {
                if (primaryKind.Length == 0)
                {
                    primaryKind = "cryoboot";
                }

                segments.Add(cryoBootStatus.WaitingForIdle
                    ? LocalizationService.Format(
                        "Main_ActiveTimer_CryoBootIdleWait",
                        cryoBootStatus.RemainingCount,
                        cryoBootStatus.NextEntryName)
                    : LocalizationService.Format(
                        "Main_ActiveTimer_CryoBoot",
                        cryoBootStatus.RemainingCount,
                        Math.Max(0, cryoBootStatus.SecondsUntilNext)));
            }

            if (keepStatus != null && keepStatus.IsActive)
            {
                if (primaryKind.Length == 0)
                {
                    primaryKind = "keepawake";
                }

                segments.Add(keepStatus.Mode == KeepAwakeMode.Timed
                    ? LocalizationService.Format(
                        "Main_ActiveTimer_KeepAwake",
                        KeepAwakeService.FormatRemaining(keepStatus.Remaining ?? TimeSpan.Zero))
                    : LocalizationService.Get("Main_ActiveTimer_KeepAwakeOn"));
            }

            if (pauseRemaining.HasValue && pauseRemaining.Value > TimeSpan.Zero)
            {
                if (primaryKind.Length == 0)
                {
                    primaryKind = "pause";
                }

                int mins = Math.Max(1, (int)Math.Ceiling(pauseRemaining.Value.TotalMinutes));
                segments.Add(LocalizationService.Format("Main_ActiveTimer_CoolingPause", mins));
            }

            if (gameReadyActive)
            {
                if (primaryKind.Length == 0)
                {
                    primaryKind = "gameready";
                }

                segments.Add(LocalizationService.Get("Main_ActiveTimer_GameReady"));
            }

            return segments.Count == 0
                ? ("", "", false)
                : (string.Join(" · ", segments), primaryKind, true);
        }

        internal static string ResolveActiveUtilityStopTooltip(string primaryKind) => primaryKind switch
        {
            "download" => LocalizationService.Get("Main_ActiveTimer_StopDownload"),
            "cryoboot" => LocalizationService.Get("Main_ActiveTimer_StopCryoBoot"),
            "keepawake" => LocalizationService.Get("Tray_KeepAwakeStop"),
            "pause" => LocalizationService.Get("Tray_ResumeCoolingNow"),
            "gameready" => LocalizationService.Get("Main_ActiveTimer_StopGameReady"),
            _ => LocalizationService.Get("Main_ActiveTimer_StopAutomation")
        };

        private static string FormatDownloadTimerSummary(DownloadTimerStatus status)
        {
            switch (status.Phase)
            {
                case DownloadTimerPhase.Warning:
                    string actionName = status.Action switch
                    {
                        DownloadPowerAction.Hibernate => LocalizationService.Get("Settings_DownloadTimerHibernate"),
                        DownloadPowerAction.ShutDown => LocalizationService.Get("Settings_DownloadTimerShutDown"),
                        _ => LocalizationService.Get("Settings_DownloadTimerSleep")
                    };
                    return LocalizationService.Format(
                        "Main_ActiveTimer_DownloadWarning",
                        actionName,
                        Math.Max(0, status.WarningSecondsRemaining));
                case DownloadTimerPhase.WaitingForDownload:
                    return LocalizationService.Get("Main_ActiveTimer_DownloadWaiting");
                case DownloadTimerPhase.WaitingForDisk:
                    return LocalizationService.Get("Main_ActiveTimer_DownloadDisk");
                default:
                    TimeSpan remaining = status.QuietDuration > status.QuietElapsed
                        ? status.QuietDuration - status.QuietElapsed
                        : TimeSpan.Zero;
                    int mins = (int)remaining.TotalMinutes;
                    int secs = remaining.Seconds;
                    return LocalizationService.Format(
                        "Main_ActiveTimer_DownloadQuiet",
                        $"{mins}:{secs:00}");
            }
        }

        private void BtnStopActiveUtility_Click(object sender, RoutedEventArgs e)
        {
            switch (_activeUtilityPrimaryKind)
            {
                case "download":
                    DownloadTimerService.Instance.CancelAndDisarm();
                    break;
                case "cryoboot":
                    StartupDelayService.Instance.CancelPendingQueue();
                    break;
                case "keepawake":
                    KeepAwakeService.Instance.Stop();
                    break;
                case "pause":
                    (System.Windows.Application.Current as App)?.CancelCoolingPause(resumeCooling: true, forceResume: true);
                    break;
                case "gameready":
                    GameReadyService.Instance.SetActive(false);
                    break;
            }

            RefreshActiveUtilityBar(updateHeight: true);
        }

        private static string GetBoostModeResourceKey(int boostMode) => boostMode switch
        {
            0 => "Main_BoostModeDisabled",
            1 => "Main_BoostModeEnabled",
            2 or 5 => "Main_BoostModeAggressive",
            3 => "Main_BoostModeEfficientEnabled",
            4 or 6 => "Main_BoostModeEfficientAggressive",
            _ => "Main_BoostModeEnabled"
        };

        internal static (string Title, string Detail) FormatCpuPlanSpeedTooltip(
            CpuPlanPowerLimits limits,
            double baseGhz,
            double boostPeakGhz)
        {
            string planName = string.IsNullOrWhiteSpace(limits.PlanName)
                ? LocalizationService.Get("Common_Unknown")
                : limits.PlanName.Trim();
            string powerSource = LocalizationService.Get(
                limits.IsOnBattery ? "Main_PowerSourceBattery" : "Main_PowerSourceAc");

            bool hasBase = double.IsFinite(baseGhz) && baseGhz > 0;
            bool hasBoostPeak = double.IsFinite(boostPeakGhz) &&
                boostPeakGhz > 0 &&
                (!hasBase || boostPeakGhz > baseGhz * 1.02);

            double? freqCapGhz = limits.MaxFrequencyMhz > 0
                ? Math.Round(limits.MaxFrequencyMhz / 1000.0, 2)
                : null;
            double? pctCapGhz = hasBase
                ? Math.Round(baseGhz * (Math.Clamp(limits.MaxThrottlePercent, 0, 100) / 100.0), 2)
                : null;

            bool boostAllowed = limits.BoostMode > 0 &&
                limits.MaxThrottlePercent >= 100 &&
                (!freqCapGhz.HasValue || !hasBase || freqCapGhz.Value > baseGhz * 1.01);

            if (boostAllowed)
            {
                double? upperGhz = null;
                if (freqCapGhz.HasValue && hasBoostPeak)
                {
                    upperGhz = Math.Min(freqCapGhz.Value, boostPeakGhz);
                }
                else if (freqCapGhz.HasValue)
                {
                    upperGhz = freqCapGhz.Value;
                }
                else if (hasBoostPeak)
                {
                    upperGhz = boostPeakGhz;
                }

                string title = upperGhz.HasValue
                    ? LocalizationService.Format(
                        "Main_CpuPlanBoostPeakTitle",
                        planName,
                        upperGhz.Value.ToString("0.00", CultureInfo.InvariantCulture))
                    : hasBase
                        ? LocalizationService.Format(
                            "Main_CpuPlanBoostAboveTitle",
                            planName,
                            baseGhz.ToString("0.00", CultureInfo.InvariantCulture))
                        : LocalizationService.Format("Main_CpuPlanBoostTitle", planName);

                string boostLabel = LocalizationService.Get(GetBoostModeResourceKey(limits.BoostMode));
                string detail = hasBase
                    ? LocalizationService.Format(
                        "Main_CpuPlanDetailBoost",
                        baseGhz.ToString("0.00", CultureInfo.InvariantCulture),
                        boostLabel,
                        limits.MinThrottlePercent,
                        limits.MaxThrottlePercent,
                        powerSource)
                    : LocalizationService.Format(
                        "Main_CpuPlanDetailFallback",
                        limits.MinThrottlePercent,
                        limits.MaxThrottlePercent,
                        boostLabel,
                        powerSource);

                return (title, detail);
            }

            double? cappedGhz = pctCapGhz.HasValue && freqCapGhz.HasValue
                ? Math.Min(pctCapGhz.Value, freqCapGhz.Value)
                : pctCapGhz ?? freqCapGhz;

            string capTitle = cappedGhz.HasValue
                ? LocalizationService.Format(
                    "Main_CpuPlanCapTitle",
                    planName,
                    cappedGhz.Value.ToString("0.00", CultureInfo.InvariantCulture))
                : LocalizationService.Format("Main_CpuPlanCapPercentTitle", planName, limits.MaxThrottlePercent);

            string capDetail;
            if (hasBase && freqCapGhz.HasValue && (!pctCapGhz.HasValue || freqCapGhz.Value <= pctCapGhz.Value))
            {
                capDetail = LocalizationService.Format(
                    "Main_CpuPlanDetailFreqCap",
                    baseGhz.ToString("0.00", CultureInfo.InvariantCulture),
                    freqCapGhz.Value.ToString("0.00", CultureInfo.InvariantCulture),
                    powerSource);
            }
            else if (hasBase && limits.BoostMode == 0)
            {
                capDetail = LocalizationService.Format(
                    "Main_CpuPlanDetailCapped",
                    baseGhz.ToString("0.00", CultureInfo.InvariantCulture),
                    limits.MaxThrottlePercent,
                    powerSource);
            }
            else if (hasBase)
            {
                capDetail = LocalizationService.Format(
                    "Main_CpuPlanDetailCappedPct",
                    baseGhz.ToString("0.00", CultureInfo.InvariantCulture),
                    limits.MinThrottlePercent,
                    limits.MaxThrottlePercent,
                    powerSource);
            }
            else
            {
                capDetail = LocalizationService.Format(
                    "Main_CpuPlanDetailFallback",
                    limits.MinThrottlePercent,
                    limits.MaxThrottlePercent,
                    LocalizationService.Get(GetBoostModeResourceKey(limits.BoostMode)),
                    powerSource);
            }

            return (capTitle, capDetail);
        }

        internal static string FormatCpuSmallRowLabel(string? cpuName, string? cpuVendor = null)
        {
            string vendor = !string.IsNullOrWhiteSpace(cpuVendor)
                ? cpuVendor.Trim()
                : HardwareMonitorService.ResolveCpuVendor(null, cpuName);

            return !string.IsNullOrWhiteSpace(vendor)
                ? LocalizationService.Format("Main_CpuVendorFormat", vendor)
                : LocalizationService.Get("Common_Cpu");
        }

        private void RenderSsdRows(List<DriveTelemetry> drives, bool isFahrenheit, string unit)
        {
            var s = SettingsService.Instance.Current;
            if (!s.ShowDiskTemp)
            {
                SsdChartTooltip.IsOpen = false;
                _activeHoverDriveRow = null;
                if (_ssdRowSignature != "HIDDEN")
                {
                    SsdRowsContainer.Children.Clear();
                    _ssdRows.Clear();
                    _ssdRowSignature = "HIDDEN";
                }
                return;
            }

            var excluded = s.ExcludedDrives;
            var graphDrives = s.DiskGraphDrives ?? new List<string>();
            var graphTimeframes = s.DiskGraphTimeframes ?? new Dictionary<string, int>();
            var visibleDrives = drives
                .Where(d => !HardwareMonitorService.IsDriveExcluded(d, excluded))
                .ToList();

            string signature = $"1|{drives.Count}|" + string.Join("\n", visibleDrives.Select(drive =>
            {
                string key = HardwareMonitorService.GetDriveExclusionKey(drive);
                bool showGraph = graphDrives.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                int tf = graphTimeframes.TryGetValue(key, out int mins) ? mins : 1;
                return $"{key}|{drive.Model}|{drive.DriveLetters}|{drive.IsSolidState}|{showGraph}|{tf}";
            }));

            if (!string.Equals(signature, _ssdRowSignature, StringComparison.Ordinal))
            {
                BuildSsdRows(visibleDrives, drives.Count, graphDrives);
                _ssdRowSignature = signature;
            }

            for (int i = 0; i < _ssdRows.Count && i < visibleDrives.Count; i++)
            {
                var row = _ssdRows[i];
                var drive = visibleDrives[i];
                int tfMinutes = graphTimeframes.TryGetValue(row.DriveKey, out int mins) ? mins : 1;
                UpdateSsdRow(row, drive, tfMinutes, isFahrenheit, unit);
            }
        }

        private static string[] ParseDriveLetterTokens(string? driveLetters)
        {
            if (string.IsNullOrWhiteSpace(driveLetters))
            {
                return Array.Empty<string>();
            }

            return driveLetters
                .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(token => token.Trim().TrimEnd(':').ToUpperInvariant())
                .Where(token => token.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        internal static string FormatSsdBadgeText(DriveTelemetry drive)
        {
            string[] tokens = ParseDriveLetterTokens(drive.DriveLetters);
            return tokens.Length > 0
                ? tokens[0]
                : (drive.Index + 1).ToString(CultureInfo.InvariantCulture);
        }

        internal static string FormatSsdRowLabel(DriveTelemetry drive)
        {
            bool isHdd = drive.IsSolidState == false;
            string[] tokens = ParseDriveLetterTokens(drive.DriveLetters);
            if (tokens.Length > 0)
            {
                string formatted = string.Join(", ", tokens.Select(t => $"{t}:"));
                return LocalizationService.Format(isHdd ? "Main_HddWithDrive" : "Main_SsdWithDrive", formatted);
            }

            return LocalizationService.Format(isHdd ? "Main_HddIndexed" : "Main_SsdIndexed", drive.Index + 1);
        }

        internal static string FormatSsdFreeSpaceText(DriveTelemetry drive)
        {
            if (!double.IsFinite(drive.FreeSpaceGb) ||
                !double.IsFinite(drive.MountedTotalSpaceGb) ||
                drive.FreeSpaceGb < 0 ||
                drive.MountedTotalSpaceGb <= 0)
            {
                return "";
            }

            int freePercent = Math.Clamp(
                (int)Math.Round(drive.FreeSpaceGb / drive.MountedTotalSpaceGb * 100.0),
                0,
                100);
            return LocalizationService.Format(
                "Main_SsdFreeSpace",
                drive.FreeSpaceGb.ToString("0.0", CultureInfo.InvariantCulture),
                drive.MountedTotalSpaceGb.ToString("0.0", CultureInfo.InvariantCulture),
                freePercent);
        }

        private void BuildSsdRows(List<DriveTelemetry> visibleDrives, int totalDetectedDrives, IReadOnlyCollection<string> graphDrives)
        {
            SsdChartTooltip.IsOpen = false;
            _activeHoverDriveRow = null;
            SsdRowsContainer.Children.Clear();
            _ssdRows.Clear();

            if (totalDetectedDrives == 0)
            {
                var empty = new Grid { Height = 38 };
                empty.Children.Add(new TextBlock
                {
                    Text = LocalizationService.Get("Main_StorageUnavailable"),
                    Foreground = ThemeService.GetBrush("TextMutedBrush"),
                    FontSize = 12,
                    VerticalAlignment = VerticalAlignment.Center
                });
                SsdRowsContainer.Children.Add(empty);
                return;
            }

            if (visibleDrives.Count == 0)
            {
                return;
            }

            foreach (var drive in visibleDrives)
            {
                string key = HardwareMonitorService.GetDriveExclusionKey(drive);
                bool showGraph = graphDrives.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
                SsdRowView row = BuildSsdRow(drive, key, showGraph);
                _ssdRows.Add(row);
                SsdRowsContainer.Children.Add(row.Root);
            }

            SsdRowsContainer.Children.Add(new Rectangle
            {
                Height = 1,
                Fill = ThemeService.GetBrush("DividerBrush"),
                Margin = new Thickness(0, 1, 0, 1)
            });
        }

        private SsdRowView BuildSsdRow(DriveTelemetry drive, string driveKey, bool showGraph)
        {
            var grid = new Grid { Height = showGraph ? 46 : 38 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var leftStack = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Background = Brushes.Transparent
            };
            Grid.SetColumn(leftStack, 0);

            var iconHost = new Grid
            {
                Width = 26,
                Height = 26,
                Margin = new Thickness(0, 0, 10, 0),
                UseLayoutRounding = true,
                SnapsToDevicePixels = true,
                FlowDirection = System.Windows.FlowDirection.LeftToRight
            };

            iconHost.Children.Add(new System.Windows.Shapes.Path
            {
                Data = Geometry.Parse("M3,5 L23,5 L23,20 L3,20 Z M18,5 L18,20"),
                Stroke = ThemeService.GetBrush("TextTitleBrush"),
                StrokeThickness = 1.25,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round,
                Stretch = Stretch.Uniform,
                Width = 20,
                Height = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });

            var badgeText = new TextBlock
            {
                Text = FormatSsdBadgeText(drive),
                Foreground = ThemeService.GetBrush("TextTitleBrush"),
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0)
            };
            iconHost.Children.Add(badgeText);

            var iconLines = new StackPanel
            {
                Orientation = Orientation.Vertical,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 3, 0)
            };
            for (int line = 0; line < 3; line++)
            {
                iconLines.Children.Add(new Rectangle
                {
                    Width = 1,
                    Height = 4,
                    Fill = ThemeService.GetBrush("TextTertiaryBrush"),
                    Margin = new Thickness(0, line == 1 ? 1 : 0, 0, line == 1 ? 0 : 1)
                });
            }
            iconHost.Children.Add(iconLines);
            leftStack.Children.Add(iconHost);

            var rowTitleText = new TextBlock
            {
                Text = FormatSsdRowLabel(drive),
                Foreground = ThemeService.GetBrush("TextTitleBrush"),
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                FlowDirection = System.Windows.FlowDirection.LeftToRight
            };
            leftStack.Children.Add(rowTitleText);

            var healthText = new TextBlock
            {
                Foreground = SsdHealthGoodBrush,
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                FlowDirection = System.Windows.FlowDirection.LeftToRight,
                Margin = new Thickness(8, 0, 0, 0),
                Visibility = Visibility.Collapsed
            };
            leftStack.Children.Add(healthText);
            grid.Children.Add(leftStack);

            var tooltipTitle = new TextBlock
            {
                Foreground = ThemeService.GetBrush("TextPrimaryBrush"),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 280
            };
            var tooltipHealth = new TextBlock
            {
                Foreground = ThemeService.GetBrush("TextSecondaryBrush"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 280,
                Margin = new Thickness(0, 2, 0, 0)
            };
            var tooltipFreeSpace = new TextBlock
            {
                Foreground = ThemeService.GetBrush("TextSecondaryBrush"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = 280,
                Margin = new Thickness(0, 2, 0, 0),
                Visibility = Visibility.Collapsed
            };

            var tooltipContent = new StackPanel
            {
                FlowDirection = LocalizationService.Instance.IsArabic
                    ? System.Windows.FlowDirection.RightToLeft
                    : System.Windows.FlowDirection.LeftToRight
            };
            tooltipContent.Children.Add(tooltipTitle);
            tooltipContent.Children.Add(tooltipHealth);
            tooltipContent.Children.Add(tooltipFreeSpace);

            var tooltip = new ToolTip
            {
                Style = (Style)FindResource("SsdToolTipStyle"),
                Content = tooltipContent,
                Placement = PlacementMode.Top,
                VerticalOffset = -6
            };

            Border? valBorder = null;
            TextBlock? txtVal = null;
            TextBlock? txtUnit = null;
            Canvas? chartCanvas = null;
            Canvas? chartHoverCanvas = null;
            TextBlock? chartUnavailableText = null;

            SsdRowView row;
            if (showGraph)
            {
                ToolTipService.SetInitialShowDelay(leftStack, 250);
                ToolTipService.SetShowDuration(leftStack, 8000);
                leftStack.ToolTip = tooltip;

                var chartHostGrid = new Grid();
                chartCanvas = new Canvas
                {
                    FlowDirection = System.Windows.FlowDirection.LeftToRight,
                    Background = Brushes.Transparent,
                    ClipToBounds = true
                };
                chartHoverCanvas = new Canvas
                {
                    FlowDirection = System.Windows.FlowDirection.LeftToRight,
                    IsHitTestVisible = false,
                    ClipToBounds = true
                };
                chartUnavailableText = new TextBlock
                {
                    Text = "--",
                    Foreground = ThemeService.GetBrush("TextTertiaryBrush"),
                    FontSize = 10.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false,
                    Visibility = Visibility.Collapsed
                };

                chartHostGrid.Children.Add(chartCanvas);
                chartHostGrid.Children.Add(chartHoverCanvas);
                chartHostGrid.Children.Add(chartUnavailableText);

                var chartBorder = new Border
                {
                    Width = 238,
                    Height = 36,
                    Background = ThemeService.GetBrush("InsetBackgroundBrush"),
                    BorderBrush = ThemeService.GetBrush("BorderStrongBrush"),
                    BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    FlowDirection = System.Windows.FlowDirection.LeftToRight,
                    Child = chartHostGrid
                };
                Grid.SetColumn(chartBorder, 1);
                grid.Children.Add(chartBorder);

                row = new SsdRowView
                {
                    DriveKey = driveKey,
                    ShowGraph = true,
                    Root = grid,
                    BadgeText = badgeText,
                    RowTitleText = rowTitleText,
                    HealthText = healthText,
                    TooltipTitle = tooltipTitle,
                    TooltipHealth = tooltipHealth,
                    TooltipFreeSpace = tooltipFreeSpace,
                    ChartCanvas = chartCanvas,
                    ChartHoverCanvas = chartHoverCanvas,
                    ChartUnavailableText = chartUnavailableText
                };

                chartCanvas.SizeChanged += (_, _) =>
                {
                    var s = SettingsService.Instance.Current;
                    bool isF = s.TemperatureUnit == "Fahrenheit";
                    int tf = s.DiskGraphTimeframes != null && s.DiskGraphTimeframes.TryGetValue(row.DriveKey, out int m) ? m : 1;
                    DrawDriveChart(row, drive, tf, isF, isF ? "°F" : "°C");
                };
                chartCanvas.MouseMove += (_, e) =>
                {
                    if (_activeHoverDriveRow != null && !ReferenceEquals(_activeHoverDriveRow, row))
                    {
                        _activeHoverDriveRow.HoverActive = false;
                        _activeHoverDriveRow.ChartHoverCanvas?.Children.Clear();
                    }
                    _activeHoverDriveRow = row;
                    row.HoverActive = true;
                    row.HoverX = e.GetPosition(chartCanvas).X;
                    UpdateDriveChartTooltip(row);
                };
                chartCanvas.MouseLeave += (_, _) =>
                {
                    row.HoverActive = false;
                    chartHoverCanvas.Children.Clear();
                    if (ReferenceEquals(_activeHoverDriveRow, row))
                    {
                        _activeHoverDriveRow = null;
                        SsdChartTooltip.IsOpen = false;
                    }
                };
            }
            else
            {
                var rightStack = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center,
                    FlowDirection = System.Windows.FlowDirection.LeftToRight
                };
                Grid.SetColumn(rightStack, 1);

                valBorder = new Border
                {
                    Background = ThemeService.GetBrush("CardBackgroundBrush"),
                    BorderBrush = ThemeService.GetBrush("BorderSubtleBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(12, 3, 12, 3),
                    Margin = new Thickness(0, 0, 6, 0)
                };

                txtVal = new TextBlock
                {
                    Foreground = ThemeService.GetBrush("TextPrimaryBrush"),
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold
                };
                valBorder.Child = txtVal;
                rightStack.Children.Add(valBorder);

                var unitBorder = new Border
                {
                    Background = Brushes.Transparent,
                    BorderBrush = ThemeService.GetBrush("InputBorderBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(3),
                    Padding = new Thickness(7, 3, 7, 3)
                };

                txtUnit = new TextBlock
                {
                    Foreground = ThemeService.GetBrush("TextTertiaryBrush"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold
                };
                unitBorder.Child = txtUnit;
                rightStack.Children.Add(unitBorder);
                grid.Children.Add(rightStack);

                ToolTipService.SetInitialShowDelay(valBorder, 250);
                ToolTipService.SetShowDuration(valBorder, 8000);
                valBorder.ToolTip = tooltip;

                row = new SsdRowView
                {
                    DriveKey = driveKey,
                    ShowGraph = false,
                    Root = grid,
                    BadgeText = badgeText,
                    RowTitleText = rowTitleText,
                    HealthText = healthText,
                    TooltipTitle = tooltipTitle,
                    TooltipHealth = tooltipHealth,
                    TooltipFreeSpace = tooltipFreeSpace,
                    TempBorder = valBorder,
                    TempText = txtVal,
                    UnitText = txtUnit
                };
            }

            return row;
        }

        private void UpdateSsdRow(SsdRowView row, DriveTelemetry drive, int timeframeMinutes, bool isFahrenheit, string unit)
        {
            row.BadgeText.Text = FormatSsdBadgeText(drive);
            row.RowTitleText.Text = FormatSsdRowLabel(drive);

            if (drive.SmartHealthPercent.HasValue)
            {
                int pct = drive.SmartHealthPercent.Value;
                row.HealthText.Text = $"{pct}%";
                row.HealthText.Foreground = pct >= 80
                    ? SsdHealthGoodBrush
                    : pct >= 50
                        ? SsdHealthFairBrush
                        : SsdHealthWarnBrush;
                row.HealthText.Visibility = Visibility.Visible;
            }
            else
            {
                row.HealthText.Visibility = Visibility.Collapsed;
            }

            bool hasTemperature = double.IsFinite(drive.Temperature) && drive.Temperature > 0;
            double displayTemp = hasTemperature
                ? (isFahrenheit ? (drive.Temperature * 9 / 5 + 32) : drive.Temperature)
                : 0;

            string model = !string.IsNullOrWhiteSpace(drive.Model)
                ? drive.Model.Trim()
                : drive.IsSolidState == false
                    ? "HDD"
                    : drive.IsSolidState == true
                        ? "SSD"
                        : LocalizationService.Format("Alert_DriveName", drive.Index + 1);
            row.TooltipTitle.Text = hasTemperature
                ? LocalizationService.Format("Main_SsdModelTemp", model, Math.Round(displayTemp), unit)
                : model;
            row.TooltipHealth.Text = drive.SmartHealthPercent.HasValue
                ? LocalizationService.Format(
                    "Main_SsdHealth",
                    drive.SmartHealthPercent.Value,
                    LocalizationService.Health(drive.StatusText))
                : LocalizationService.Get("Main_SsdHealthUnknown");
            string freeSpaceText = FormatSsdFreeSpaceText(drive);
            if (row.TooltipFreeSpace != null)
            {
                row.TooltipFreeSpace.Text = freeSpaceText;
                row.TooltipFreeSpace.Visibility = string.IsNullOrEmpty(freeSpaceText)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }

            if (row.ShowGraph && !ShouldThrottleUnfocusedChartRedraw())
            {
                DrawDriveChart(row, drive, timeframeMinutes, isFahrenheit, unit);
            }
            else if (row.TempBorder != null && row.TempText != null && row.UnitText != null)
            {
                row.TempText.Text = hasTemperature ? $"{Math.Round(displayTemp)}" : "--";
                row.UnitText.Text = unit;
                string helpText = string.IsNullOrEmpty(freeSpaceText)
                    ? $"{row.RowTitleText.Text} {row.TempText.Text}{row.UnitText.Text}. {row.TooltipTitle.Text}. {row.TooltipHealth.Text}"
                    : $"{row.RowTitleText.Text} {row.TempText.Text}{row.UnitText.Text}. {row.TooltipTitle.Text}. {row.TooltipHealth.Text}. {freeSpaceText}";
                AutomationProperties.SetHelpText(row.TempBorder, helpText);
            }
        }

        private void DrawDriveChart(SsdRowView row, DriveTelemetry drive, int timeframeMinutes, bool isFahrenheit, string unit)
        {
            if (row.ChartCanvas == null || row.ChartHoverCanvas == null || row.ChartUnavailableText == null)
            {
                return;
            }

            Canvas canvas = row.ChartCanvas;
            row.ChartHoverCanvas.Children.Clear();
            double w = canvas.ActualWidth;
            double h = canvas.ActualHeight;
            if (w <= 0 || h <= 0)
            {
                ClearChartCanvas(canvas);
                return;
            }

            ChartVisualHost host = GetOrCreateChartHost(canvas);
            Color gridColor = ThemeService.GetColor("ChartGridBrush");
            string gridSig = $"SSD|{w:F1}|{h:F1}|{PackArgb(gridColor)}";
            host.RenderGridIfChanged(gridSig, (dc, _) =>
                DrawGridLinesCore(dc, w, h, horizontalBands: 4, verticalBands: 4, GetCachedPen(gridColor, 1, rounded: false)));

            int windowSamples = TimeframeMinutesToSamples(timeframeMinutes);
            var samples = HardwareMonitorService.Instance.RingBuffer.GetRecentSamples(windowSamples)
                .Where(sample => sample.TryGetDriveTemp(row.DriveKey, out _))
                .ToList();

            if (samples.Count == 1)
            {
                samples.Add(samples[0]);
            }
            else if (samples.Count == 0 && double.IsFinite(drive.Temperature) && drive.Temperature > 0)
            {
                var fallback = TelemetrySample.FromSnapshot(HardwareMonitorService.Instance.CurrentSnapshot);
                samples.Add(fallback);
                samples.Add(fallback);
            }

            row.ChartSamples.Clear();
            row.ChartSamples.AddRange(samples);

            if (samples.Count < 2)
            {
                host.ClearData();
                row.ChartUnavailableText.Visibility = Visibility.Visible;
                if (ReferenceEquals(_activeHoverDriveRow, row))
                {
                    SsdChartTooltip.IsOpen = false;
                }
                return;
            }

            row.ChartUnavailableText.Visibility = Visibility.Collapsed;

            const double minT = 20;
            const double maxT = 80;
            double stepX = w / Math.Max(1, samples.Count - 1);
            var points = new List<Point>(samples.Count);

            for (int i = 0; i < samples.Count; i++)
            {
                samples[i].TryGetDriveTemp(row.DriveKey, out double t);
                double norm = Math.Clamp((t - minT) / (maxT - minT), 0, 1);
                double y = h - (norm * (h - 8) + 4);
                points.Add(new Point(i * stepX, y));
            }

            Color lineColor = ThemeService.GetColor("ChartLineBrush");
            using (DrawingContext dc = host.OpenData())
            {
                dc.DrawGeometry(SsdChartAreaBrush, null, CreateSmoothAreaGeometry(points, h));
                dc.DrawGeometry(null, GetCachedPen(lineColor, 1.5, rounded: true), CreateSmoothLineGeometry(points));
            }

            if (row.HoverActive && ReferenceEquals(_activeHoverDriveRow, row))
            {
                UpdateDriveChartTooltip(row);
            }
        }

        private void UpdateDriveChartTooltip(SsdRowView row)
        {
            if (row.ChartCanvas == null || row.ChartHoverCanvas == null || row.ChartSamples.Count < 2)
            {
                return;
            }

            double width = row.ChartCanvas.ActualWidth;
            double height = row.ChartCanvas.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            int count = row.ChartSamples.Count;
            double stepX = width / Math.Max(1, count - 1);
            int index = Math.Clamp((int)Math.Round(row.HoverX / stepX), 0, count - 1);
            var sample = row.ChartSamples[index];
            if (!sample.TryGetDriveTemp(row.DriveKey, out double temperature))
            {
                SsdChartTooltip.IsOpen = false;
                return;
            }

            double x = index * stepX;
            double normalized = Math.Clamp((temperature - 20) / (80 - 20), 0, 1);
            double y = height - (normalized * (height - 8) + 4);

            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            double displayTemp = isFahrenheit ? (temperature * 9 / 5) + 32 : temperature;
            string unit = isFahrenheit ? "°F" : "°C";

            TxtSsdChartTooltipValue.Text = $"{Math.Round(displayTemp)}{unit}";
            TxtSsdChartTooltipTime.Text = sample.Timestamp.ToString("h:mm:ss tt", CultureInfo.CurrentCulture);

            DrawChartHoverMarker(row.ChartHoverCanvas, x, y, height, ThemeService.GetColor("ChartLineBrush"));
            ShowChartTooltip(SsdChartTooltip, row.ChartCanvas, x, y, width);
        }

        private static void DrawGridLinesCore(DrawingContext dc, double w, double h, int horizontalBands, int verticalBands, Pen pen)
        {
            for (int i = 1; i < horizontalBands; i++)
            {
                double y = (h / horizontalBands) * i;
                dc.DrawLine(pen, new Point(0, y), new Point(w, y));
            }

            for (int i = 1; i < verticalBands; i++)
            {
                double x = (w / verticalBands) * i;
                dc.DrawLine(pen, new Point(x, 0), new Point(x, h));
            }
        }

        private void DrawCpuChart()
        {
            var s = SettingsService.Instance.Current;
            if (!s.ShowCpuGraph)
            {
                ClearChartCanvas(CpuChartCanvas);
                CpuChartHoverCanvas.Children.Clear();
                ClearChartCanvas(CpuSmallChartCanvas);
                CpuSmallChartHoverCanvas.Children.Clear();
                _cpuChartEvents.Clear();
                CpuChartTooltip.IsOpen = false;
                return;
            }

            if (s.CpuGraphSmall)
            {
                ClearChartCanvas(CpuChartCanvas);
                CpuChartHoverCanvas.Children.Clear();
                DrawCpuChartCore(CpuSmallChartCanvas, CpuSmallChartHoverCanvas, TxtCpuSmallChartUnavailable, isSmall: true);
            }
            else
            {
                ClearChartCanvas(CpuSmallChartCanvas);
                CpuSmallChartHoverCanvas.Children.Clear();
                DrawCpuChartCore(CpuChartCanvas, CpuChartHoverCanvas, TxtCpuChartUnavailable, isSmall: false);
            }
        }

        private void DrawCpuChartCore(Canvas plotCanvas, Canvas hoverCanvas, TextBlock unavailableText, bool isSmall)
        {
            hoverCanvas.Children.Clear();
            double w = plotCanvas.ActualWidth;
            double h = plotCanvas.ActualHeight;
            if (w <= 0 || h <= 0)
            {
                ClearChartCanvas(plotCanvas);
                return;
            }

            double plotH = isSmall ? h : Math.Max(10, h - 26);
            const double minT = 25;
            const double maxT = 90;
            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            string maxLabel = isSmall ? "" : FormatScaleTemperature(maxT, isFahrenheit);
            string minLabel = isSmall ? "" : FormatScaleTemperature(minT, isFahrenheit);
            Color gridColor = ThemeService.GetColor("ChartGridBrush");
            Color labelColor = ThemeService.GetColor("TextTertiaryBrush");

            var currentSettings = SettingsService.Instance.Current;
            double cpuThresholdC = Math.Clamp(currentSettings.HighTempThresholdCpu, 40, 110);
            bool cpuAlertsEnabled = !currentSettings.MuteTemperatureAlerts;
            Color thresholdBaseColor = ThemeService.GetColor("WarningTextBrush");
            Color thresholdColor = Color.FromArgb(cpuAlertsEnabled ? (byte)118 : (byte)52, thresholdBaseColor.R, thresholdBaseColor.G, thresholdBaseColor.B);
            string thresholdTag = !isSmall && cpuAlertsEnabled ? FormatScaleTemperature(cpuThresholdC, isFahrenheit) : "";

            ChartVisualHost host = GetOrCreateChartHost(plotCanvas);
            string gridSig = $"CPU|{isSmall}|{w:F1}|{h:F1}|{PackArgb(gridColor)}|{PackArgb(labelColor)}|{maxLabel}|{minLabel}|{cpuThresholdC:F0}|{cpuAlertsEnabled}|{PackArgb(thresholdColor)}";
            double padY = isSmall ? 4.0 : 8.0;
            host.RenderGridIfChanged(gridSig, (dc, dpi) =>
            {
                Pen gridPen = GetCachedPen(gridColor, 1, rounded: false);
                if (isSmall)
                {
                    DrawGridLinesCore(dc, w, plotH, horizontalBands: 4, verticalBands: 4, gridPen);
                }
                else
                {
                    DrawGridLinesCore(dc, w, plotH, horizontalBands: 4, verticalBands: 3, gridPen);
                    Brush labelBrush = GetCachedSolidBrush(Color.FromArgb((byte)Math.Round(labelColor.A * 0.7), labelColor.R, labelColor.G, labelColor.B));
                    DrawChartScaleLabel(dc, maxLabel, 1, labelBrush, dpi);
                    DrawChartScaleLabel(dc, minLabel, plotH - 13, labelBrush, dpi);
                }

                DrawChartThresholdGuide(dc, w, plotH, padY, minT, maxT, cpuThresholdC, thresholdColor, thresholdTag, dpi);
            });

            var samples = HardwareMonitorService.Instance.RingBuffer.GetRecentSamples(_timeframeSamples)
                .Where(sample => double.IsFinite(sample.CpuTemp) && sample.CpuTemp > 0)
                .ToList();
            _cpuChartSamples = samples;
            if (samples.Count < 2)
            {
                host.ClearData();
                _cpuChartEvents.Clear();
                CpuChartTooltip.IsOpen = false;
                var current = HardwareMonitorService.Instance.CurrentSnapshot;
                bool cpuUnavailable = !(double.IsFinite(current.CpuTemp) && current.CpuTemp > 0);
                unavailableText.Visibility = cpuUnavailable
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                return;
            }

            unavailableText.Visibility = Visibility.Collapsed;

            int n = samples.Count;
            double stepX = w / Math.Max(1, n - 1);
            int maxPoints = Math.Max(16, (int)Math.Ceiling(w * 2));
            _cpuChartEvents = SessionReportService.GetChartEvents(samples).ToList();

            var peak = FindChartPeak(samples, sample => sample.CpuTemp);
            double chartDpi = !isSmall ? host.CurrentPixelsPerDip : 1.0;

            using (DrawingContext dc = host.OpenData())
            {
                int start = 0;
                while (start < n - 1)
                {
                    PowerProfileDefinition segmentProfile = GetCpuSampleProfile(samples[start]);
                    string segmentKey = segmentProfile.Key;
                    int end = start;
                    while (end < n - 1 &&
                           string.Equals(GetCpuSampleProfile(samples[end + 1]).Key, segmentKey, StringComparison.Ordinal))
                    {
                        end++;
                    }

                    int segEnd = Math.Min(end + 1, n - 1);
                    int segmentLength = segEnd - start + 1;
                    int segmentBudget = Math.Max(4,
                        (int)Math.Ceiling(maxPoints * segmentLength / (double)n));
                    var indices = ChartSampleReducer.ReduceRange(
                        samples, start, segEnd, segmentBudget, sample => sample.CpuTemp);
                    DrawCpuSegment(dc, samples, indices, segmentProfile, minT, maxT, stepX, plotH, padY, h, includeGlow: !isSmall);
                    start = end + 1;
                }

                DrawChartEventMarkers(dc, w, samples, _cpuChartEvents, stepX, plotH, isSmall);

                if (peak.Index >= 0)
                {
                    PowerProfileDefinition peakProfile = GetCpuSampleProfile(samples[peak.Index]);
                    Color dotColor = cpuAlertsEnabled && peak.Value >= cpuThresholdC
                        ? ThemeService.GetColor("DangerTextBrush")
                        : (SystemParameters.HighContrast ? ThemeService.GetColor("ChartLineBrush") : ParseColor(peakProfile.Palette.ChartLine));
                    double px = peak.Index * stepX;
                    double py = MapChartValueToY(peak.Value, minT, maxT, plotH, padY);
                    string peakLabel = !isSmall && w >= 120 ? FormatScaleTemperature(peak.Value, isFahrenheit) : "";
                    DrawChartPeakMarker(dc, px, py, w, plotH, dotColor, ThemeService.GetColor("CardBackgroundBrush"), peakLabel, chartDpi);
                }
            }

            if (_cpuHoverActive && _cpuHoverSmall == isSmall)
            {
                UpdateCpuChartTooltip(_cpuHoverX, isSmall);
            }
            else if (!_cpuHoverActive)
            {
                CpuChartTooltip.IsOpen = false;
            }
        }

        private static string FormatScaleTemperature(double celsius, bool isFahrenheit)
        {
            double value = isFahrenheit ? (celsius * 9 / 5) + 32 : celsius;
            return $"{Math.Round(value)}°";
        }

        /// <summary>Draws muted scale tag directly into the cached grid DrawingVisual.</summary>
        private static void DrawChartScaleLabel(DrawingContext dc, string text, double top, Brush foreground, double pixelsPerDip)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            var ft = new FormattedText(
                text,
                CultureInfo.InvariantCulture,
                FlowDirection.LeftToRight,
                ChartScaleTypeface,
                9.0,
                foreground,
                pixelsPerDip);
            dc.DrawText(ft, new Point(4, top));
        }

        internal static double MapChartValueToY(double value, double minValue, double maxValue, double plotHeight, double padY)
        {
            double span = Math.Max(1.0, maxValue - minValue);
            double norm = Math.Clamp((value - minValue) / span, 0.0, 1.0);
            double usable = Math.Max(1.0, plotHeight - (padY * 2.0));
            return plotHeight - (norm * usable + padY);
        }

        internal static (int Index, double Value) FindChartPeak(
            IReadOnlyList<TelemetrySample> samples,
            Func<TelemetrySample, double> selector)
        {
            if (samples == null || samples.Count == 0)
            {
                return (-1, double.NaN);
            }

            int bestIndex = -1;
            double bestValue = double.NegativeInfinity;
            for (int i = 0; i < samples.Count; i++)
            {
                double val = selector(samples[i]);
                if (double.IsFinite(val) && val > bestValue)
                {
                    bestValue = val;
                    bestIndex = i;
                }
            }

            return bestIndex >= 0 ? (bestIndex, bestValue) : (-1, double.NaN);
        }

        private static void DrawChartThresholdGuide(
            DrawingContext dc,
            double width,
            double plotHeight,
            double padY,
            double minValue,
            double maxValue,
            double thresholdValue,
            Color lineColor,
            string? tagLabel,
            double pixelsPerDip)
        {
            if (width <= 8 ||
                plotHeight <= 8 ||
                !double.IsFinite(thresholdValue) ||
                thresholdValue <= minValue ||
                thresholdValue >= maxValue)
            {
                return;
            }

            double y = MapChartValueToY(thresholdValue, minValue, maxValue, plotHeight, padY);
            Pen guidePen = GetCachedPen(lineColor, 1.0, rounded: false, dashed: true);
            dc.DrawLine(guidePen, new Point(0, y), new Point(width, y));

            if (!string.IsNullOrEmpty(tagLabel) && width >= 90)
            {
                var ft = new FormattedText(
                    tagLabel,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    ChartScaleTypeface,
                    8.5,
                    GetCachedSolidBrush(lineColor),
                    pixelsPerDip);
                double labelTop = y >= ft.Height + 3 ? y - ft.Height - 1 : y + 2;
                double labelLeft = Math.Max(4.0, width - ft.Width - 4.0);
                dc.DrawText(ft, new Point(labelLeft, labelTop));
            }
        }

        private static void DrawChartPeakMarker(
            DrawingContext dc,
            double x,
            double y,
            double width,
            double plotHeight,
            Color dotColor,
            Color haloColor,
            string? label,
            double pixelsPerDip)
        {
            if (width <= 8 || plotHeight <= 8 || !double.IsFinite(x) || !double.IsFinite(y))
            {
                return;
            }

            var center = new Point(Math.Clamp(x, 3.0, width - 3.0), Math.Clamp(y, 3.0, plotHeight - 3.0));
            dc.DrawEllipse(
                GetCachedSolidBrush(dotColor),
                GetCachedPen(haloColor, 1.25, rounded: true),
                center,
                3.0,
                3.0);

            if (!string.IsNullOrEmpty(label) && width >= 90)
            {
                var ft = new FormattedText(
                    label,
                    CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight,
                    ChartScaleTypeface,
                    9.0,
                    GetCachedSolidBrush(dotColor),
                    pixelsPerDip);
                double labelLeft = center.X + 6.0 + ft.Width <= width - 26.0
                    ? center.X + 6.0
                    : Math.Max(26.0, center.X - ft.Width - 6.0);
                double labelTop = Math.Clamp(center.Y - (ft.Height * 0.5), 1.0, Math.Max(1.0, plotHeight - ft.Height - 1.0));
                dc.DrawText(ft, new Point(labelLeft, labelTop));
            }
        }

        private static PowerProfileDefinition GetCpuSampleProfile(TelemetrySample sample)
        {
            return PowerProfiles.Resolve(sample.PowerProfileKey, SettingsService.Instance.Current)
                ?? (sample.CoolingModeActive ? PowerProfiles.CoolingProfile : PowerProfiles.BalancedProfile);
        }

        private static void DrawCpuSegment(
            DrawingContext dc,
            List<TelemetrySample> samples,
            IReadOnlyList<int> indices,
            PowerProfileDefinition profile,
            double minT,
            double maxT,
            double stepX,
            double h,
            double padY,
            double fillBottom,
            bool includeGlow)
        {
            var points = new List<Point>(indices.Count);
            foreach (int index in indices)
            {
                double t = samples[index].CpuTemp;
                double norm = (t - minT) / (maxT - minT);
                norm = Math.Clamp(norm, 0, 1);
                double y = h - (norm * (h - (padY * 2)) + padY);
                double x = index * stepX;
                points.Add(new Point(x, y));
            }

            if (points.Count < 2)
            {
                return;
            }

            Color lineColor = SystemParameters.HighContrast
                ? ThemeService.GetColor("ChartLineBrush")
                : ParseColor(profile.Palette.ChartLine);
            Color areaTop = SystemParameters.HighContrast
                ? ThemeService.GetColor("ChartBackgroundBrush")
                : ParseColor(profile.Palette.ChartArea);

            Brush areaBrush = GetCachedVerticalGradient(
                Color.FromArgb(160, areaTop.R, areaTop.G, areaTop.B),
                Color.FromArgb(0, areaTop.R, areaTop.G, areaTop.B));

            dc.DrawGeometry(areaBrush, null, CreateSmoothAreaGeometry(points, fillBottom));

            Geometry lineGeometry = CreateSmoothLineGeometry(points);
            if (includeGlow)
            {
                Pen glowPen = GetCachedPen(Color.FromArgb(42, lineColor.R, lineColor.G, lineColor.B), 3.4, rounded: true);
                dc.DrawGeometry(null, glowPen, lineGeometry);
            }

            Pen linePen = GetCachedPen(lineColor, 1.5, rounded: true);
            dc.DrawGeometry(null, linePen, lineGeometry);
        }

        private static Geometry CreateSmoothLineGeometry(IReadOnlyList<Point> points)
        {
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(points[0], false, false);
                AddSmoothCurve(context, points);
            }
            geometry.Freeze();
            return geometry;
        }

        private static Geometry CreateSmoothAreaGeometry(IReadOnlyList<Point> points, double baseline)
        {
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                var first = points[0];
                var last = points[points.Count - 1];
                context.BeginFigure(new Point(first.X, baseline), true, true);
                context.LineTo(first, false, false);
                AddSmoothCurve(context, points);
                context.LineTo(new Point(last.X, baseline), false, false);
            }
            geometry.Freeze();
            return geometry;
        }

        private static void AddSmoothCurve(StreamGeometryContext context, IReadOnlyList<Point> points)
        {
            for (int i = 0; i < points.Count - 1; i++)
            {
                var p0 = i > 0 ? points[i - 1] : points[i];
                var p1 = points[i];
                var p2 = points[i + 1];
                var p3 = i + 2 < points.Count ? points[i + 2] : p2;

                var cp1 = new Point(
                    p1.X + (p2.X - p0.X) / 6.0,
                    p1.Y + (p2.Y - p0.Y) / 6.0);
                var cp2 = new Point(
                    p2.X - (p3.X - p1.X) / 6.0,
                    p2.Y - (p3.Y - p1.Y) / 6.0);

                context.BezierTo(cp1, cp2, p2, true, false);
            }
        }

        private static string NormalizeGpuGraphMetric(string? metric)
        {
            return metric switch
            {
                "Power" => "Power",
                "Load" => "Load",
                _ => "Temperature"
            };
        }

        private static bool TryGetGpuChartValue(
            TelemetrySample sample, string metric, string? gpuIdentifier, out double value)
        {
            switch (metric)
            {
                case "Power":
                    return sample.TryGetGpuPower(gpuIdentifier, out value);
                case "Load":
                    return sample.TryGetGpuLoad(gpuIdentifier, out value);
                default:
                    return sample.TryGetGpuTemp(gpuIdentifier, out value);
            }
        }

        private static bool IsGpuChartMetricAvailable(HardwareSnapshot snapshot, string metric)
        {
            return metric switch
            {
                "Power" => snapshot.GpuPowerWatts.HasValue,
                "Load" => double.IsFinite(snapshot.GpuLoad),
                _ => double.IsFinite(snapshot.GpuTemp) && snapshot.GpuTemp > 0
            };
        }

        private static Color ResolveGpuChartColor(string metric)
        {
            if (SystemParameters.HighContrast)
            {
                return ThemeService.GetColor("ChartLineBrush");
            }

            return metric switch
            {
                "Power" => ThemeService.GetColor("CoolingOffTextBrush"),
                "Load" => ThemeService.GetColor("AccentTextBrush"),
                _ => ThemeService.GetColor("GpuAccentBrush")
            };
        }

        private static string FormatGpuChartValue(double value, string metric)
        {
            if (metric == "Power")
            {
                return $"{Math.Round(value)}W";
            }

            if (metric == "Load")
            {
                return $"{Math.Round(value)}%";
            }

            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            double displayTemp = isFahrenheit ? (value * 9 / 5) + 32 : value;
            return $"{Math.Round(displayTemp)}°{(isFahrenheit ? "F" : "C")}";
        }

        private static Geometry CreateSharpLineGeometry(IReadOnlyList<Point> points)
        {
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(points[0], false, false);
                for (int i = 1; i < points.Count; i++)
                {
                    context.LineTo(points[i], true, false);
                }
            }
            geometry.Freeze();
            return geometry;
        }

        private static Geometry CreateSharpAreaGeometry(IReadOnlyList<Point> points, double width, double baseline)
        {
            var geometry = new StreamGeometry();
            using (var context = geometry.Open())
            {
                context.BeginFigure(new Point(0, baseline), true, true);
                for (int i = 0; i < points.Count; i++)
                {
                    context.LineTo(points[i], false, false);
                }
                context.LineTo(new Point(width, baseline), false, false);
            }
            geometry.Freeze();
            return geometry;
        }

        private void DrawGpuChart()
        {
            GpuChartHoverCanvas.Children.Clear();
            double w = GpuChartCanvas.ActualWidth;
            double h = GpuChartCanvas.ActualHeight;
            if (w <= 0 || h <= 0)
            {
                ClearChartCanvas(GpuChartCanvas);
                return;
            }

            ChartVisualHost host = GetOrCreateChartHost(GpuChartCanvas, gridOnTop: true);
            string metric = NormalizeGpuGraphMetric(SettingsService.Instance.Current.GpuGraphMetric);
            var current = HardwareMonitorService.Instance.CurrentSnapshot;
            string? activeGpuId = string.IsNullOrWhiteSpace(current.GpuIdentifier)
                ? null
                : current.GpuIdentifier;

            var samples = HardwareMonitorService.Instance.RingBuffer.GetRecentSamples(_timeframeSamples)
                .Where(sample => TryGetGpuChartValue(sample, metric, activeGpuId, out _))
                .ToList();
            _gpuChartSamples = samples;
            _gpuChartMetric = metric;
            _gpuChartGpuIdentifier = activeGpuId;
            if (samples.Count < 2)
            {
                host.ClearAll();
                _gpuChartEvents.Clear();
                GpuChartTooltip.IsOpen = false;
                bool gpuUnavailable = !IsGpuChartMetricAvailable(current, metric);
                TxtGpuChartUnavailable.Visibility = gpuUnavailable
                    ? Visibility.Visible
                    : Visibility.Collapsed;
                return;
            }

            TxtGpuChartUnavailable.Visibility = Visibility.Collapsed;

            double minValue = metric == "Temperature" ? 30 : 0;
            double maxValue = metric switch
            {
                "Temperature" => 90,
                "Load" => 100,
                _ => Math.Max(
                    50,
                    Math.Ceiling(
                        samples.Max(sample => TryGetGpuChartValue(
                            sample, metric, activeGpuId, out double power) ? power : 0) / 50.0) * 50)
            };
            _gpuChartMinimum = minValue;
            _gpuChartMaximum = maxValue;

            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            string GpuScaleText(double value) => metric switch
            {
                "Temperature" => FormatScaleTemperature(value, isFahrenheit),
                "Load" => $"{Math.Round(value)}%",
                _ => $"{Math.Round(value)}W"
            };
            string maxLabel = GpuScaleText(maxValue);
            string minLabel = GpuScaleText(minValue);
            Color gridColor = ThemeService.GetColor("ChartGridBrush");
            Color labelColor = ThemeService.GetColor("TextTertiaryBrush");
            var currentSettings = SettingsService.Instance.Current;
            bool showGpuThreshold = metric == "Temperature";
            double gpuThresholdC = Math.Clamp(currentSettings.HighTempThresholdGpu, 40, 110);
            bool gpuAlertsEnabled = !currentSettings.MuteTemperatureAlerts;
            Color thresholdBaseColor = ThemeService.GetColor("WarningTextBrush");
            Color thresholdColor = Color.FromArgb(gpuAlertsEnabled ? (byte)112 : (byte)50, thresholdBaseColor.R, thresholdBaseColor.G, thresholdBaseColor.B);
            string thresholdTag = showGpuThreshold && gpuAlertsEnabled && w >= 120
                ? FormatScaleTemperature(gpuThresholdC, isFahrenheit)
                : "";

            string gridSig = $"GPU|{metric}|{w:F1}|{h:F1}|{PackArgb(gridColor)}|{PackArgb(labelColor)}|{maxLabel}|{minLabel}|{(showGpuThreshold ? gpuThresholdC.ToString("F0", CultureInfo.InvariantCulture) : "none")}|{gpuAlertsEnabled}|{PackArgb(thresholdColor)}";
            host.RenderGridIfChanged(gridSig, (dc, dpi) =>
            {
                DrawGridLinesCore(dc, w, h, horizontalBands: 2, verticalBands: 4, GetCachedPen(gridColor, 1, rounded: false));
                Brush labelBrush = GetCachedSolidBrush(Color.FromArgb((byte)Math.Round(labelColor.A * 0.7), labelColor.R, labelColor.G, labelColor.B));
                DrawChartScaleLabel(dc, maxLabel, 1, labelBrush, dpi);
                DrawChartScaleLabel(dc, minLabel, h - 13, labelBrush, dpi);
                if (showGpuThreshold)
                {
                    DrawChartThresholdGuide(dc, w, h, 4.0, minValue, maxValue, gpuThresholdC, thresholdColor, thresholdTag, dpi);
                }
            });

            double stepX = w / Math.Max(1, samples.Count - 1);
            int maxPoints = Math.Max(16, (int)Math.Ceiling(w * 2));
            var reducedIndices = ChartSampleReducer.ReduceRange(
                samples,
                0,
                samples.Count - 1,
                maxPoints,
                sample =>
                {
                    TryGetGpuChartValue(sample, metric, activeGpuId, out double value);
                    return value;
                });

            var linePoints = new List<Point>(reducedIndices.Count);
            foreach (int index in reducedIndices)
            {
                TryGetGpuChartValue(samples[index], metric, activeGpuId, out double value);
                double y = MapChartValueToY(value, minValue, maxValue, h, 4.0);
                double x = index * stepX;
                linePoints.Add(new Point(x, y));
            }

            Color accent = ResolveGpuChartColor(metric);
            _gpuChartEvents = SessionReportService.GetChartEvents(samples).ToList();
            var gpuPeak = FindChartPeak(samples, sample =>
                TryGetGpuChartValue(sample, metric, activeGpuId, out double val) ? val : double.NaN);
            double gpuDpi = host.CurrentPixelsPerDip;

            using (DrawingContext dc = host.OpenData())
            {
                if (linePoints.Count >= 2)
                {
                    dc.DrawGeometry(
                        GetCachedSolidBrush(Color.FromArgb(100, accent.R, accent.G, accent.B)),
                        null,
                        CreateSharpAreaGeometry(linePoints, w, h));
                    dc.DrawGeometry(
                        null,
                        GetCachedPen(accent, 1.5, rounded: false),
                        CreateSharpLineGeometry(linePoints));
                }

                DrawChartEventMarkers(dc, w, samples, _gpuChartEvents, stepX, h, compact: true);

                if (gpuPeak.Index >= 0)
                {
                    Color peakDotColor = showGpuThreshold && gpuAlertsEnabled && gpuPeak.Value >= gpuThresholdC
                        ? ThemeService.GetColor("DangerTextBrush")
                        : accent;
                    double px = gpuPeak.Index * stepX;
                    double py = MapChartValueToY(gpuPeak.Value, minValue, maxValue, h, 4.0);
                    string peakText = w >= 120 ? GpuScaleText(gpuPeak.Value) : "";
                    DrawChartPeakMarker(dc, px, py, w, h, peakDotColor, ThemeService.GetColor("CardBackgroundBrush"), peakText, gpuDpi);
                }
            }

            if (_gpuHoverActive)
            {
                UpdateGpuChartTooltip(_gpuHoverX);
            }
            else
            {
                GpuChartTooltip.IsOpen = false;
            }
        }

        private static int TimeframeMinutesToSamples(int minutes) => minutes switch
        {
            5 => 300,
            10 => 600,
            30 => 1800,
            60 => 3600,
            _ => 60
        };

        private static int TimeframeMinutesToIndex(int minutes) => minutes switch
        {
            5 => 1,
            10 => 2,
            30 => 3,
            60 => 4,
            _ => 0
        };

        private static int IndexToTimeframeMinutes(int index) => index switch
        {
            1 => 5,
            2 => 10,
            3 => 30,
            4 => 60,
            _ => 1
        };

        private void CpuChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            DrawCpuChart();
        }

        private void CpuSmallChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            DrawCpuChart();
        }

        private void CmbTimeframe_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            int minutes = IndexToTimeframeMinutes(CmbTimeframe.SelectedIndex);
            _timeframeSamples = TimeframeMinutesToSamples(minutes);

            // The initial selection fires while XAML is still creating the GPU chart.
            if (CpuChartCanvas == null || CpuChartHoverCanvas == null ||
                GpuChartCanvas == null || GpuChartHoverCanvas == null)
            {
                return;
            }

            if (!_isApplyingSettings && IsLoaded)
            {
                var settings = SettingsService.Instance.Current;
                if (settings.CpuGraphTimeframeMinutes != minutes)
                {
                    settings.CpuGraphTimeframeMinutes = minutes;
                    SettingsService.Instance.Save();
                }
            }

            DrawCpuChart();
            DrawGpuChart();
        }

        private void CpuChartCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            Point pos = e.GetPosition(CpuChartCanvas);
            _cpuHoverActive = true;
            _cpuHoverSmall = false;
            _cpuHoverX = pos.X;
            Cursor = FindChartEventAtPoint(
                _cpuChartSamples, _cpuChartEvents, pos.X, pos.Y, CpuChartCanvas.ActualWidth, 24) != null
                ? Cursors.Hand
                : Cursors.Arrow;
            UpdateCpuChartTooltip(_cpuHoverX, false);
        }

        private void CpuChartCanvas_MouseLeave(object sender, MouseEventArgs e)
        {
            _cpuHoverActive = false;
            Cursor = Cursors.Arrow;
            CpuChartTooltip.IsOpen = false;
            CpuChartHoverCanvas.Children.Clear();
        }

        private void CpuChartCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            Point pos = e.GetPosition(CpuChartCanvas);
            if (TryOpenChartEventReport(_cpuChartSamples, _cpuChartEvents, pos, CpuChartCanvas.ActualWidth, 24))
            {
                e.Handled = true;
            }
        }

        private void CpuChartCanvas_KeyDown(object sender, KeyEventArgs e)
        {
            if ((e.Key == Key.Enter || e.Key == Key.Space) && _cpuChartEvents.Count > 0)
            {
                ShowSessionReportDialog();
                e.Handled = true;
            }
        }

        private void CpuSmallChartCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            Point pos = e.GetPosition(CpuSmallChartCanvas);
            _cpuHoverActive = true;
            _cpuHoverSmall = true;
            _cpuHoverX = pos.X;
            Cursor = FindChartEventAtPoint(
                _cpuChartSamples, _cpuChartEvents, pos.X, pos.Y, CpuSmallChartCanvas.ActualWidth, 24) != null
                ? Cursors.Hand
                : Cursors.Arrow;
            UpdateCpuChartTooltip(_cpuHoverX, true);
        }

        private void CpuSmallChartCanvas_MouseLeave(object sender, MouseEventArgs e)
        {
            _cpuHoverActive = false;
            Cursor = Cursors.Arrow;
            CpuChartTooltip.IsOpen = false;
            CpuSmallChartHoverCanvas.Children.Clear();
        }

        private void CpuSmallChartCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            Point pos = e.GetPosition(CpuSmallChartCanvas);
            if (TryOpenChartEventReport(_cpuChartSamples, _cpuChartEvents, pos, CpuSmallChartCanvas.ActualWidth, 24))
            {
                e.Handled = true;
            }
        }

        private void GpuChartCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            Point pos = e.GetPosition(GpuChartCanvas);
            _gpuHoverActive = true;
            _gpuHoverX = pos.X;
            Cursor = FindChartEventAtPoint(
                _gpuChartSamples, _gpuChartEvents, pos.X, pos.Y, GpuChartCanvas.ActualWidth, 24) != null
                ? Cursors.Hand
                : Cursors.Arrow;
            UpdateGpuChartTooltip(_gpuHoverX);
        }

        private void GpuChartCanvas_MouseLeave(object sender, MouseEventArgs e)
        {
            _gpuHoverActive = false;
            Cursor = Cursors.Arrow;
            GpuChartTooltip.IsOpen = false;
            GpuChartHoverCanvas.Children.Clear();
        }

        private void GpuChartCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            Point pos = e.GetPosition(GpuChartCanvas);
            if (TryOpenChartEventReport(_gpuChartSamples, _gpuChartEvents, pos, GpuChartCanvas.ActualWidth, 24))
            {
                e.Handled = true;
            }
        }

        private void GpuChartCanvas_KeyDown(object sender, KeyEventArgs e)
        {
            if ((e.Key == Key.Enter || e.Key == Key.Space) && _gpuChartEvents.Count > 0)
            {
                ShowSessionReportDialog();
                e.Handled = true;
            }
        }

        private bool TryOpenChartEventReport(
            IReadOnlyList<TelemetrySample> samples,
            IReadOnlyList<SessionChartEvent> events,
            Point position,
            double width,
            double markerBandHeight)
        {
            if (FindChartEventAtPoint(samples, events, position.X, position.Y, width, markerBandHeight) == null)
            {
                return false;
            }

            ShowSessionReportDialog();
            return true;
        }

        internal static SessionChartEvent? FindChartEventAtPoint(
            IReadOnlyList<TelemetrySample> samples,
            IReadOnlyList<SessionChartEvent> events,
            double x,
            double y,
            double width,
            double markerBandHeight)
        {
            if (samples.Count < 2 || events.Count == 0 || width <= 0 || y < 0 || y > markerBandHeight)
            {
                return null;
            }

            double stepX = width / Math.Max(1, samples.Count - 1);
            SessionChartEvent? best = null;
            double bestDistance = double.MaxValue;
            foreach (SessionChartEvent item in events)
            {
                int index = FindNearestSampleIndex(samples, item.TimestampLocal);
                if (index < 0)
                {
                    continue;
                }

                double markerX = index * stepX;
                if (markerX < 2 || markerX > width - 2)
                {
                    continue;
                }

                double distance = Math.Abs(x - markerX);
                if (distance <= 8 && distance < bestDistance)
                {
                    bestDistance = distance;
                    best = item;
                }
            }

            return best;
        }

        private void UpdateCpuChartTooltip(double hoverX, bool isSmall)
        {
            if (_cpuChartSamples.Count < 2)
            {
                return;
            }

            Canvas targetCanvas = isSmall ? CpuSmallChartCanvas : CpuChartCanvas;
            Canvas hoverCanvas = isSmall ? CpuSmallChartHoverCanvas : CpuChartHoverCanvas;
            double width = targetCanvas.ActualWidth;
            double height = targetCanvas.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            double plotH = isSmall ? height : Math.Max(10, height - 26);
            double padY = isSmall ? 4.0 : 8.0;
            int count = _cpuChartSamples.Count;
            double stepX = width / Math.Max(1, count - 1);
            int index = Math.Clamp((int)Math.Round(hoverX / stepX), 0, count - 1);
            var sample = _cpuChartSamples[index];
            double x = index * stepX;
            double temperature = sample.CpuTemp;
            if (!double.IsFinite(temperature) || temperature <= 0)
            {
                CpuChartTooltip.IsOpen = false;
                return;
            }
            double normalized = Math.Clamp((temperature - 25) / (90 - 25), 0, 1);
            double y = plotH - (normalized * (plotH - (padY * 2)) + padY);

            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            double displayTemp = isFahrenheit ? (temperature * 9 / 5) + 32 : temperature;
            string unit = isFahrenheit ? "°F" : "°C";

            TxtCpuChartTooltipValue.Text = LocalizationService.Format(
                "Main_CpuChartValue", Math.Round(displayTemp), unit);
            TxtCpuChartTooltipTime.Text = sample.Timestamp.ToString("h:mm:ss tt", CultureInfo.CurrentCulture);
            UpdateChartEventTooltip(TxtCpuChartTooltipEvent, _cpuChartEvents, sample.Timestamp);

            PowerProfileDefinition hoverProfile = GetCpuSampleProfile(sample);
            DrawChartHoverMarker(hoverCanvas, x, y, plotH, ParseColor(hoverProfile.Palette.ChartLine));
            ShowChartTooltip(CpuChartTooltip, targetCanvas, x, y, width);
        }

        private void UpdateGpuChartTooltip(double hoverX)
        {
            if (_gpuChartSamples.Count < 2)
            {
                return;
            }

            double width = GpuChartCanvas.ActualWidth;
            double height = GpuChartCanvas.ActualHeight;
            if (width <= 0 || height <= 0)
            {
                return;
            }

            int count = _gpuChartSamples.Count;
            double stepX = width / Math.Max(1, count - 1);
            int index = Math.Clamp((int)Math.Round(hoverX / stepX), 0, count - 1);
            var sample = _gpuChartSamples[index];
            double x = index * stepX;
            if (!TryGetGpuChartValue(
                sample, _gpuChartMetric, _gpuChartGpuIdentifier, out double value))
            {
                GpuChartTooltip.IsOpen = false;
                return;
            }
            double normalized = Math.Clamp(
                (value - _gpuChartMinimum) / Math.Max(1, _gpuChartMaximum - _gpuChartMinimum),
                0,
                1);
            double y = height - (normalized * (height - 8) + 4);

            TxtGpuChartTooltipValue.Text = FormatGpuChartValue(value, _gpuChartMetric);
            TxtGpuChartTooltipTime.Text = sample.Timestamp.ToString("h:mm:ss tt", CultureInfo.CurrentCulture);
            UpdateChartEventTooltip(TxtGpuChartTooltipEvent, _gpuChartEvents, sample.Timestamp);

            DrawChartHoverMarker(
                GpuChartHoverCanvas,
                x,
                y,
                height,
                ResolveGpuChartColor(_gpuChartMetric));
            ShowChartTooltip(GpuChartTooltip, GpuChartCanvas, x, y, width);
        }

        private static void DrawChartHoverMarker(Canvas overlay, double x, double y, double height, Color accent)
        {
            overlay.Children.Clear();

            overlay.Children.Add(new Line
            {
                X1 = x,
                X2 = x,
                Y1 = 0,
                Y2 = height,
                Stroke = ThemeService.GetBrush("ChartHoverLineBrush"),
                StrokeThickness = 1,
                Opacity = 0.55
            });

            var dot = new Ellipse
            {
                Width = 7,
                Height = 7,
                Fill = Brushes.White,
                Stroke = new SolidColorBrush(accent),
                StrokeThickness = 2
            };
            Canvas.SetLeft(dot, x - 3.5);
            Canvas.SetTop(dot, y - 3.5);
            overlay.Children.Add(dot);
        }

        private static void DrawChartEventMarkers(
            DrawingContext dc,
            double width,
            IReadOnlyList<TelemetrySample> samples,
            IReadOnlyList<SessionChartEvent> events,
            double stepX,
            double height,
            bool compact)
        {
            if (events.Count == 0 || samples.Count == 0)
            {
                return;
            }

            double tipHeight = compact ? 4 : 5;
            foreach (SessionChartEvent item in events)
            {
                int index = FindNearestSampleIndex(samples, item.TimestampLocal);
                if (index < 0)
                {
                    continue;
                }

                double x = index * stepX;
                if (x < 2 || x > width - 2)
                {
                    continue;
                }

                Color color = ResolveChartEventColor(item);
                if (!compact)
                {
                    Pen linePen = GetCachedPen(Color.FromArgb(46, color.R, color.G, color.B), 1, rounded: false);
                    dc.DrawLine(linePen, new Point(x, 0), new Point(x, height));
                }

                var markerGeo = new StreamGeometry();
                using (var context = markerGeo.Open())
                {
                    context.BeginFigure(new Point(x - 3, 0), true, true);
                    context.LineTo(new Point(x + 3, 0), false, false);
                    context.LineTo(new Point(x, tipHeight), false, false);
                }
                markerGeo.Freeze();
                dc.DrawGeometry(GetCachedSolidBrush(color), null, markerGeo);
            }
        }

        private static Color ResolveChartEventColor(SessionChartEvent item)
        {
            string key = item.Kind switch
            {
                "alert" => "DangerTextBrush",
                "fan" => "WarningTextBrush",
                "update" => "SuccessTextBrush",
                "profile" => "AccentBrush",
                "cooling" => "CoolingOnTextBrush",
                "heldback" => "WarningTextBrush",
                _ => "TextSecondaryBrush"
            };
            Brush brush = ThemeService.GetBrush(key);
            return brush is SolidColorBrush solid ? solid.Color : Colors.Gray;
        }

        private static int FindNearestSampleIndex(
            IReadOnlyList<TelemetrySample> samples,
            DateTime timestamp)
        {
            int bestIndex = -1;
            long bestTicks = long.MaxValue;
            for (int i = 0; i < samples.Count; i++)
            {
                long ticks = Math.Abs((samples[i].Timestamp - timestamp).Ticks);
                if (ticks < bestTicks)
                {
                    bestTicks = ticks;
                    bestIndex = i;
                }
            }

            return bestIndex;
        }

        private static void UpdateChartEventTooltip(
            TextBlock target,
            IReadOnlyList<SessionChartEvent> events,
            DateTime timestamp)
        {
            SessionChartEvent? nearest = null;
            long bestTicks = TimeSpan.FromSeconds(30).Ticks;
            foreach (SessionChartEvent item in events)
            {
                long ticks = Math.Abs((item.TimestampLocal - timestamp).Ticks);
                if (ticks <= bestTicks)
                {
                    bestTicks = ticks;
                    nearest = item;
                }
            }

            if (nearest == null)
            {
                target.Text = "";
                target.Visibility = Visibility.Collapsed;
                return;
            }

            target.Text = LocalizationService.Format("Main_ChartEventTooltip", nearest.Text);
            target.Visibility = Visibility.Visible;
        }

        private static void ShowChartTooltip(Popup popup, Canvas target, double x, double y, double chartWidth)
        {
            popup.PlacementTarget = target;
            popup.Placement = PlacementMode.Relative;

            if (popup.Child is FrameworkElement child)
            {
                child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                double popupWidth = child.DesiredSize.Width;
                double popupHeight = child.DesiredSize.Height;
                double maxLeft = chartWidth - popupWidth - 4;
                double left = maxLeft >= 4
                    ? Math.Clamp(x - (popupWidth / 2), 4, maxLeft)
                    : Math.Max(0, (chartWidth - popupWidth) / 2);

                popup.HorizontalOffset = left;
                popup.VerticalOffset = y - popupHeight - 8;
            }

            popup.IsOpen = true;
        }

        private void HideChartTooltips()
        {
            _cpuHoverActive = false;
            _gpuHoverActive = false;
            CpuChartTooltip.IsOpen = false;
            GpuChartTooltip.IsOpen = false;
            SsdChartTooltip.IsOpen = false;
            CpuChartHoverCanvas.Children.Clear();
            CpuSmallChartHoverCanvas.Children.Clear();
            GpuChartHoverCanvas.Children.Clear();
            foreach (var row in _ssdRows)
            {
                row.HoverActive = false;
                row.ChartHoverCanvas?.Children.Clear();
            }
            _activeHoverDriveRow = null;
        }

        private void BtnCoolingToggle_Click(object sender, RoutedEventArgs e)
        {
            PowerPlanService.Instance.ToggleCoolingMode();
        }

        private void MiniCpuChartCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (_miniChartSamples.Count < 2 || MiniCpuChartCanvas == null || MiniCpuChartHoverCanvas == null)
            {
                return;
            }

            double w = MiniCpuChartCanvas.ActualWidth;
            double h = MiniCpuChartCanvas.ActualHeight;
            if (w <= 0 || h <= 0)
            {
                return;
            }

            double hoverX = e.GetPosition(MiniCpuChartCanvas).X;
            double stepX = w / Math.Max(1, _miniChartSamples.Count - 1);
            int index = Math.Clamp((int)Math.Round(hoverX / stepX), 0, _miniChartSamples.Count - 1);
            var sample = _miniChartSamples[index];
            double temperature = sample.CpuTemp;
            if (!double.IsFinite(temperature) || temperature <= 0)
            {
                CpuChartTooltip.IsOpen = false;
                return;
            }

            bool isFahrenheit = string.Equals(SettingsService.Instance.Current.TemperatureUnit, "Fahrenheit", StringComparison.OrdinalIgnoreCase);
            double displayTemp = isFahrenheit ? (temperature * 9.0 / 5.0) + 32.0 : temperature;
            string unit = isFahrenheit ? "°F" : "°C";
            double plotH = Math.Max(4, h - 10);
            double norm = Math.Clamp((displayTemp - _miniCpuMinV) / Math.Max(1, _miniCpuMaxV - _miniCpuMinV), 0, 1);
            double x = index * stepX;
            double y = 6 + plotH * (1.0 - norm);

            TxtCpuChartTooltipValue.Text = LocalizationService.Format("Main_CpuChartValue", Math.Round(displayTemp), unit);
            TxtCpuChartTooltipTime.Text = sample.Timestamp.ToString("h:mm:ss tt", CultureInfo.CurrentCulture);
            UpdateChartEventTooltip(TxtCpuChartTooltipEvent, _cpuChartEvents, sample.Timestamp);

            var profile = GetCpuSampleProfile(sample);
            DrawChartHoverMarker(MiniCpuChartHoverCanvas, x, y, h, ParseColor(profile.Palette.ChartLine));
            ShowChartTooltip(CpuChartTooltip, MiniCpuChartCanvas, x, y, w);
        }

        private void MiniCpuChartCanvas_MouseLeave(object sender, MouseEventArgs e)
        {
            CpuChartTooltip.IsOpen = false;
            MiniCpuChartHoverCanvas?.Children.Clear();
        }

        private void MiniGpuChartCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (_miniChartSamples.Count < 2 || MiniGpuChartCanvas == null || MiniGpuChartHoverCanvas == null)
            {
                return;
            }

            double w = MiniGpuChartCanvas.ActualWidth;
            double h = MiniGpuChartCanvas.ActualHeight;
            if (w <= 0 || h <= 0)
            {
                return;
            }

            double hoverX = e.GetPosition(MiniGpuChartCanvas).X;
            double stepX = w / Math.Max(1, _miniChartSamples.Count - 1);
            int index = Math.Clamp((int)Math.Round(hoverX / stepX), 0, _miniChartSamples.Count - 1);
            var sample = _miniChartSamples[index];
            double temperature = sample.GpuTemp;
            if (!double.IsFinite(temperature) || temperature <= 0)
            {
                GpuChartTooltip.IsOpen = false;
                return;
            }

            bool isFahrenheit = string.Equals(SettingsService.Instance.Current.TemperatureUnit, "Fahrenheit", StringComparison.OrdinalIgnoreCase);
            double displayTemp = isFahrenheit ? (temperature * 9.0 / 5.0) + 32.0 : temperature;
            string unit = isFahrenheit ? "°F" : "°C";
            double plotH = Math.Max(4, h - 10);
            double norm = Math.Clamp((displayTemp - _miniGpuMinV) / Math.Max(1, _miniGpuMaxV - _miniGpuMinV), 0, 1);
            double x = index * stepX;
            double y = 6 + plotH * (1.0 - norm);

            TxtGpuChartTooltipValue.Text = $"GPU {Math.Round(displayTemp)}{unit}";
            TxtGpuChartTooltipTime.Text = sample.Timestamp.ToString("h:mm:ss tt", CultureInfo.CurrentCulture);
            UpdateChartEventTooltip(TxtGpuChartTooltipEvent, _gpuChartEvents, sample.Timestamp);

            DrawChartHoverMarker(MiniGpuChartHoverCanvas, x, y, h, Color.FromRgb(124, 179, 66));
            ShowChartTooltip(GpuChartTooltip, MiniGpuChartCanvas, x, y, w);
        }

        private void MiniGpuChartCanvas_MouseLeave(object sender, MouseEventArgs e)
        {
            GpuChartTooltip.IsOpen = false;
            MiniGpuChartHoverCanvas?.Children.Clear();
        }

        public void SetCompactDockMode(bool compact)
        {
            _isMiniMode = compact;
            var settings = SettingsService.Instance.Current;
            settings.CompactDockMode = _isMiniMode;
            SettingsService.Instance.Save();
            ApplyTelemetryVisibility(settings);
            UpdateWindowHeight();
            UpdateTitleIconStates();
            if (_isMiniMode)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(DrawMiniCharts));
            }
            else
            {
                _miniChartSamples.Clear();
            }
        }

        private void BtnMiniMode_Click(object sender, RoutedEventArgs e)
        {
            SetCompactDockMode(!_isMiniMode);
        }

        private void BtnToggleGpuDetails_Click(object sender, RoutedEventArgs e)
        {
            var settings = SettingsService.Instance.Current;
            settings.ShowGpuDetails = !settings.ShowGpuDetails;
            SettingsService.Instance.Save();
            ApplyTelemetryVisibility(settings);
            UpdateWindowHeight();
        }

        private void BtnStressTest_Click(object sender, RoutedEventArgs e)
        {
            ToggleStressTestDialog();
        }

        private void BtnToolsMenu_Click(object sender, RoutedEventArgs e)
        {
            if (ToolsContextMenu == null)
            {
                return;
            }

            ToolsContextMenu.PlacementTarget = BtnToolsMenu;
            ToolsContextMenu.Placement = PlacementMode.Bottom;
            ToolsContextMenu.HorizontalOffset = 0;
            ToolsContextMenu.VerticalOffset = 4;
            ToolsContextMenu.FlowDirection = FlowDirection;
            ToolsContextMenu.IsOpen = true;
        }

        private void ToolsContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            if (ToolsContextMenu == null)
            {
                return;
            }

            ToolsContextMenu.FlowDirection = FlowDirection;
            bool isRecordingCsv = TelemetryCsvService.Instance.IsRecording;
            MenuToolsRecordCsv.Header = LocalizationService.Get(isRecordingCsv ? "Main_ToolsStopCsvLog" : "Main_ToolsStartCsvLog");
            if (MenuToolsCompactDock != null)
            {
                MenuToolsCompactDock.IsChecked = _isMiniMode;
            }
            RefreshLayoutMenuChecks();
        }

        private void RefreshLayoutMenuChecks()
        {
            if (MenuToolsLayoutMinimal == null ||
                MenuToolsLayoutGaming == null ||
                MenuToolsLayoutDiagnostics == null)
            {
                return;
            }

            string preset = DashboardLayoutPresets.Detect(SettingsService.Instance.Current);
            MenuToolsLayoutMinimal.IsChecked = string.Equals(preset, DashboardLayoutPresets.Minimal, StringComparison.Ordinal);
            MenuToolsLayoutGaming.IsChecked = string.Equals(preset, DashboardLayoutPresets.Gaming, StringComparison.Ordinal);
            MenuToolsLayoutDiagnostics.IsChecked = string.Equals(preset, DashboardLayoutPresets.Diagnostics, StringComparison.Ordinal);
        }

        private void MenuToolsLayoutPreset_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not MenuItem { Tag: string preset })
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            string current = DashboardLayoutPresets.Detect(settings);
            if (string.Equals(current, preset, StringComparison.Ordinal))
            {
                if (_previousLayoutSnapshot != null)
                {
                    DashboardLayoutPresets.Restore(settings, _previousLayoutSnapshot);
                    _previousLayoutSnapshot = null;
                    SettingsService.Instance.Save();
                }

                RefreshLayoutMenuChecks();
                return;
            }

            if (_previousLayoutSnapshot == null)
            {
                _previousLayoutSnapshot = DashboardLayoutPresets.Capture(settings);
            }

            DashboardLayoutPresets.Apply(settings, preset);
            SettingsService.Instance.Save();
            RefreshLayoutMenuChecks();
        }

        private void MenuToolsStress_Click(object sender, RoutedEventArgs e)
        {
            OpenStressTestDialog();
        }

        private void MenuToolsExportCsv_Click(object sender, RoutedEventArgs e)
        {
            ExportRingBufferCsv();
        }

        private void MenuToolsRecordCsv_Click(object sender, RoutedEventArgs e)
        {
            ToggleLiveCsvLogging();
        }

        private void MenuToolsHealthCheck_Click(object sender, RoutedEventArgs e)
        {
            ShowHealthCheckDialog();
        }

        private void MenuToolsSessionReport_Click(object sender, RoutedEventArgs e)
        {
            ShowSessionReportDialog();
        }

        private void MenuToolsHistory_Click(object sender, RoutedEventArgs e)
        {
            ShowHistoryDialog();
        }

        private void MenuToolsStartupManager_Click(object sender, RoutedEventArgs e)
        {
            ShowStartupManagerDialog();
        }

        private void MenuToolsCopySnapshot_Click(object sender, RoutedEventArgs e)
        {
            CopyDashboardSnapshot();
        }

        private void CopyDashboardSnapshot()
        {
            var s = SettingsService.Instance.Current;
            bool isFahrenheit = s.TemperatureUnit == "Fahrenheit";
            string tempUnit = isFahrenheit ? "°F" : "°C";
            string text = FormatDashboardSnapshot(
                HardwareMonitorService.Instance.CurrentSnapshot,
                PowerPlanService.Instance.ActiveProfile,
                isFahrenheit,
                tempUnit,
                s.ShowDiskTemp,
                s.ExcludedDrives);

            try
            {
                Clipboard.SetText(text);
                ShowCopyFeedbackMessage(LocalizationService.Get("Main_ToolsCopiedSnapshot"));
            }
            catch
            {
                ShowCopyFeedbackMessage(LocalizationService.Get("System_CopyFailed"));
            }
        }

        private void ShowCopyFeedbackMessage(string message)
        {
            if (TxtActivePowerProfile == null)
            {
                return;
            }

            _copyFeedbackTimer?.Stop();
            _isCopyFeedbackActive = true;
            TxtActivePowerProfile.Text = message;

            if (_copyFeedbackTimer == null)
            {
                _copyFeedbackTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(1600)
                };
                _copyFeedbackTimer.Tick += (_, _) =>
                {
                    _copyFeedbackTimer?.Stop();
                    _isCopyFeedbackActive = false;
                    if (!_isClosing)
                    {
                        UpdateActiveProfileLabel();
                        if (PowerPlanService.Instance.ActiveProfile == null && TxtActivePowerProfile != null)
                        {
                            TxtActivePowerProfile.Text = "";
                        }
                    }
                };
            }

            _copyFeedbackTimer.Start();
        }

        internal static string FormatDashboardSnapshot(
            HardwareSnapshot? snapshot,
            PowerProfileDefinition? activeProfile,
            bool isFahrenheit,
            string tempUnit,
            bool showDiskTemp = true,
            IReadOnlyCollection<string>? excludedDrives = null)
        {
            string FormatTempValue(double celsius)
            {
                if (!double.IsFinite(celsius))
                {
                    return "--";
                }

                double converted = isFahrenheit ? (celsius * 9.0 / 5.0) + 32.0 : celsius;
                return $"{Math.Round(converted).ToString("0", CultureInfo.InvariantCulture)}{tempUnit}";
            }

            var sb = new System.Text.StringBuilder();
            bool isCooling = activeProfile?.IsCooling == true;
            string modeState = LocalizationService.Get(isCooling ? "Common_On" : "Common_Off");
            string planSuffix = activeProfile != null
                ? $" ({LocalizationService.GetProfileName(activeProfile)})"
                : "";
            sb.AppendLine($"{LocalizationService.Get("Main_CoolingMode")}: {modeState}{planSuffix}");

            string cpuLabel = LocalizationService.Get("Common_Cpu");
            if (snapshot == null)
            {
                sb.AppendLine($"{cpuLabel}: --");
                sb.AppendLine($"{LocalizationService.Get("Main_LabelRam")}: --");
                return sb.ToString().TrimEnd();
            }

            string cpuName = string.IsNullOrWhiteSpace(snapshot.CpuName)
                ? LocalizationService.Get("Common_NotReported")
                : snapshot.CpuName.Trim();
            var cpuParts = new List<string>(4) { FormatTempValue(snapshot.CpuTemp) };
            if (double.IsFinite(snapshot.CpuGhz) && snapshot.CpuGhz > 0)
            {
                string clockText = FormatCpuClockReadout(
                    snapshot.CpuGhz,
                    snapshot.CpuBaseGhz,
                    snapshot.CpuMaxGhz,
                    showBaseSpeed: true);
                cpuParts.Add($"{clockText} {LocalizationService.Get("Main_LabelGhz")}");
            }
            if (double.IsFinite(snapshot.CpuLoad))
            {
                cpuParts.Add($"{Math.Round(snapshot.CpuLoad).ToString("0", CultureInfo.InvariantCulture)}%");
            }
            if (snapshot.CpuPackageWatts.HasValue)
            {
                cpuParts.Add(FormatPackagePower(snapshot.CpuPackageWatts));
            }
            sb.AppendLine($"{cpuLabel}: {cpuName} — {string.Join(" | ", cpuParts)}");

            bool hasGpu = !string.IsNullOrWhiteSpace(snapshot.GpuName) ||
                double.IsFinite(snapshot.GpuTemp) ||
                double.IsFinite(snapshot.GpuLoad) ||
                snapshot.GpuPowerWatts.HasValue ||
                snapshot.Gpus.Count > 0;
            if (hasGpu)
            {
                string gpuName = string.IsNullOrWhiteSpace(snapshot.GpuName)
                    ? LocalizationService.Get("Common_NotReported")
                    : snapshot.GpuName.Trim();
                var gpuParts = new List<string>(6) { FormatTempValue(snapshot.GpuTemp) };
                if (snapshot.GpuPowerWatts.HasValue)
                {
                    gpuParts.Add(FormatPackagePower(snapshot.GpuPowerWatts));
                }
                if (double.IsFinite(snapshot.GpuLoad))
                {
                    gpuParts.Add($"{Math.Round(snapshot.GpuLoad).ToString("0", CultureInfo.InvariantCulture)}%");
                }
                string vram = FormatGpuVramUsage(snapshot);
                if (!string.Equals(vram, "--", StringComparison.Ordinal))
                {
                    gpuParts.Add($"{LocalizationService.Get("Main_GpuVramUsageLabel")} {vram}");
                }
                string clocks = FormatGpuClocks(snapshot);
                if (!string.Equals(clocks, "--", StringComparison.Ordinal))
                {
                    gpuParts.Add(clocks);
                }
                string throttle = CompactThrottleReason(snapshot.GpuThrottleReason);
                if (!string.Equals(throttle, "--", StringComparison.Ordinal))
                {
                    gpuParts.Add($"{LocalizationService.Get("Main_GpuThrottleLabel")} {throttle}");
                }
                sb.AppendLine($"{LocalizationService.Get("Main_GpuLabel")}: {gpuName} — {string.Join(" | ", gpuParts)}");
            }

            string ramLabel = LocalizationService.Get("Main_LabelRam");
            if (double.IsFinite(snapshot.RamUsedGb) &&
                double.IsFinite(snapshot.RamTotalGb) &&
                snapshot.RamTotalGb > 0)
            {
                string ramRatio = $"{snapshot.RamUsedGb.ToString("0.0", CultureInfo.InvariantCulture)} / {snapshot.RamTotalGb.ToString("0.0", CultureInfo.InvariantCulture)} {LocalizationService.Get("Main_LabelGb")}";
                string ramPct = double.IsFinite(snapshot.RamUsagePercent)
                    ? $" ({Math.Round(snapshot.RamUsagePercent).ToString("0", CultureInfo.InvariantCulture)}%)"
                    : "";
                sb.AppendLine($"{ramLabel}: {ramRatio}{ramPct}");
            }
            else
            {
                sb.AppendLine($"{ramLabel}: --");
            }

            if (showDiskTemp && snapshot.StorageDrives != null)
            {
                foreach (var drive in snapshot.StorageDrives)
                {
                    if (drive == null || HardwareMonitorService.IsDriveExcluded(drive, excludedDrives))
                    {
                        continue;
                    }

                    var driveParts = new List<string>(3) { FormatTempValue(drive.Temperature) };
                    if (drive.SmartHealthPercent.HasValue)
                    {
                        driveParts.Add($"{drive.SmartHealthPercent.Value.ToString(CultureInfo.InvariantCulture)}%");
                    }
                    if (!string.IsNullOrWhiteSpace(drive.Model))
                    {
                        driveParts.Add(drive.Model.Trim());
                    }
                    sb.AppendLine($"{FormatSsdRowLabel(drive)}: {string.Join(" | ", driveParts)}");
                }
            }

            return sb.ToString().TrimEnd();
        }

        private void MenuToolsAbout_Click(object sender, RoutedEventArgs e)
        {
            OpenSettingsDialog(true);
        }

        private void RunWithChildDialogGuard(Action action)
        {
            bool previous = _isChildDialogOpen;
            _isChildDialogOpen = true;
            try
            {
                action();
            }
            finally
            {
                UpdateChildDialogState();
                if (previous)
                {
                    _isChildDialogOpen = true;
                }
            }
        }

        private void ExportRingBufferCsv()
        {
            var samples = HardwareMonitorService.Instance.RingBuffer.GetRecentSamples(3600);
            if (samples.Count == 0)
            {
                RunWithChildDialogGuard(() => MessageBox.Show(
                    LocalizationService.Get("Main_CsvNoSamples"),
                    LocalizationService.Get("App_Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information));
                return;
            }

            RunWithChildDialogGuard(() =>
            {
                var sfd = new SaveFileDialog
                {
                    Filter = LocalizationService.Get("Common_CsvFilter"),
                    FileName = $"CryoTray_Telemetry_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
                };

                if (sfd.ShowDialog(this) == true)
                {
                    TelemetryCsvService.ExportSamples(samples, sfd.FileName);
                    MessageBox.Show(
                        LocalizationService.Format("Main_CsvExportDone", samples.Count, sfd.FileName),
                        LocalizationService.Get("App_Title"),
                        MessageBoxButton.OK,
                        MessageBoxImage.Information);
                }
            });
        }

        private void ToggleLiveCsvLogging()
        {
            if (TelemetryCsvService.Instance.IsRecording)
            {
                TelemetryCsvService.Instance.StopRecording();
                return;
            }

            RunWithChildDialogGuard(() =>
            {
                var sfd = new SaveFileDialog
                {
                    Filter = LocalizationService.Get("Common_CsvFilter"),
                    FileName = $"CryoTray_LiveLog_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
                };

                if (sfd.ShowDialog(this) == true)
                {
                    TelemetryCsvService.Instance.StartRecording(sfd.FileName);
                }
            });
        }

        private void BtnSettings_Click(object sender, RoutedEventArgs e)
        {
            ToggleSettingsDialog();
        }

        private void BtnSystemInfo_Click(object sender, RoutedEventArgs e)
        {
            ToggleSystemInfoDialog();
        }

        public void OpenStressTestDialog()
        {
            if (_stressTestWindow != null)
            {
                _stressTestWindow.Activate();
                return;
            }

            var win = new StressTestWindow { Owner = this };
            DockSideBySide(win);
            _stressTestWindow = win;
            win.Closed += (_, _) => UntrackChildWindow(win);
            UpdateChildDialogState();
            UpdateTitleIconStates();
            win.Show();
            win.Activate();
        }

        private void ToggleStressTestDialog()
        {
            if (_stressTestWindow != null)
            {
                _stressTestWindow.Close();
                return;
            }

            OpenStressTestDialog();
        }

        private void RefreshUpdateBanner()
        {
            if (UpdateBanner == null)
            {
                return;
            }

            var release = (System.Windows.Application.Current as App)?.AvailableUpdate;
            var settings = SettingsService.Instance.Current;
            _updateSnoozeTimer?.Stop();
            _updateSnoozeTimer = null;

            bool dismissed = release != null &&
                string.Equals(settings.DismissedUpdateVersion, release.Version, StringComparison.Ordinal);
            bool snoozed = release != null &&
                string.Equals(settings.UpdateSnoozedVersion, release.Version, StringComparison.Ordinal) &&
                settings.UpdateSnoozedUntilUtc.HasValue &&
                settings.UpdateSnoozedUntilUtc.Value > DateTime.UtcNow;

            if (!snoozed && release != null &&
                string.Equals(settings.UpdateSnoozedVersion, release.Version, StringComparison.Ordinal) &&
                settings.UpdateSnoozedUntilUtc.HasValue)
            {
                settings.UpdateSnoozedVersion = "";
                settings.UpdateSnoozedUntilUtc = null;
                SettingsService.Instance.Save();
            }

            if (release == null || dismissed || snoozed)
            {
                _visibleUpdate = null;
                UpdateBanner.Visibility = Visibility.Collapsed;

                if (snoozed && settings.UpdateSnoozedUntilUtc.HasValue)
                {
                    TimeSpan remaining = settings.UpdateSnoozedUntilUtc.Value - DateTime.UtcNow;
                    if (remaining > TimeSpan.Zero)
                    {
                        _updateSnoozeTimer = new DispatcherTimer { Interval = remaining };
                        _updateSnoozeTimer.Tick += UpdateSnoozeTimer_Tick;
                        _updateSnoozeTimer.Start();
                    }
                }
            }
            else
            {
                _visibleUpdate = release;
                TxtUpdateBannerVersion.Text = LocalizationService.Format("Update_BannerVersion", release.Version);
                UpdateBanner.Visibility = Visibility.Visible;
            }

            UpdateWindowHeight();
        }

        private void UpdateSnoozeTimer_Tick(object? sender, EventArgs e)
        {
            _updateSnoozeTimer?.Stop();
            _updateSnoozeTimer = null;
            RefreshUpdateBanner();
        }

        private void OnUpdateStatusChanged()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(OnUpdateStatusChanged));
                return;
            }

            RefreshUpdateBanner();
        }

        private void BtnUpdateFullNotes_Click(object sender, RoutedEventArgs e)
        {
            string url = $"https://github.com/ZerroDevs/CryoTray/releases/tag/v{UpdateService.CurrentVersion}";
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch
            {
            }
        }

        internal static string LoadCurrentVersionWhatsNewBullets(int maxItems = 3)
        {
            try
            {
                using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("CryoTray.ReleaseNotes.md");
                if (stream == null)
                {
                    return "";
                }

                using var reader = new System.IO.StreamReader(stream);
                string markdown = reader.ReadToEnd();
                bool preferArabic = LocalizationService.Instance.IsArabic;

                static List<string> ParseBullets(string md, bool arabicOnly, bool includeSubBullets, int limit)
                {
                    var list = new List<string>(limit);
                    bool inArabicSection = false;
                    bool skipSection = false;
                    foreach (string rawLine in md.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
                    {
                        if (list.Count >= limit)
                        {
                            break;
                        }

                        if (rawLine.StartsWith("## ", StringComparison.Ordinal))
                        {
                            string heading = rawLine[3..].Trim();
                            inArabicSection = heading.Equals("AR", StringComparison.OrdinalIgnoreCase) ||
                                              heading.Equals("العربية", StringComparison.OrdinalIgnoreCase);
                            skipSection =
                                heading.Contains("Verification", StringComparison.OrdinalIgnoreCase) ||
                                heading.Contains("Test", StringComparison.OrdinalIgnoreCase) ||
                                heading.Contains("Checksum", StringComparison.OrdinalIgnoreCase) ||
                                heading.Contains("Asset", StringComparison.OrdinalIgnoreCase) ||
                                heading.Contains("Download", StringComparison.OrdinalIgnoreCase) ||
                                heading.Contains("Build", StringComparison.OrdinalIgnoreCase);
                            continue;
                        }

                        if (arabicOnly && !inArabicSection)
                        {
                            continue;
                        }

                        if (!arabicOnly && (inArabicSection || skipSection))
                        {
                            continue;
                        }

                        string trimmed = rawLine.TrimStart();
                        bool isTopBullet = rawLine.StartsWith("- ", StringComparison.Ordinal);
                        bool isSubBullet = !isTopBullet && trimmed.StartsWith("- ", StringComparison.Ordinal);
                        if (!isTopBullet && !(includeSubBullets && isSubBullet))
                        {
                            continue;
                        }

                        string text = trimmed[2..].Trim();
                        if (text.StartsWith("`dotnet ", StringComparison.OrdinalIgnoreCase) ||
                            text.StartsWith("dotnet ", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (isTopBullet)
                        {
                            int boldStart = text.IndexOf("**", StringComparison.Ordinal);
                            if (boldStart == 0)
                            {
                                int boldEnd = text.IndexOf("**", 2, StringComparison.Ordinal);
                                if (boldEnd > 2)
                                {
                                    text = text[2..boldEnd].Trim();
                                }
                            }
                        }

                        text = text.Replace("**", "").Replace("`", "").TrimEnd(':').Trim();
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            list.Add($"• {text}");
                        }
                    }

                    return list;
                }

                List<string> items = preferArabic
                    ? ParseBullets(markdown, arabicOnly: true, includeSubBullets: false, maxItems)
                    : new List<string>();
                if (items.Count == 0)
                {
                    items = ParseBullets(markdown, arabicOnly: false, includeSubBullets: false, maxItems);
                }
                if (items.Count < 2)
                {
                    items = ParseBullets(markdown, arabicOnly: false, includeSubBullets: true, maxItems);
                }

                return string.Join("\n", items);
            }
            catch
            {
                return "";
            }
        }

        private void RefreshSuccessBanner()
        {
            if (UpdateSuccessBanner == null || TxtUpdateSuccess == null)
            {
                return;
            }

            if (TxtUpdateSuccess == null)
            {
                return;
            }

            var completion = (System.Windows.Application.Current as App)?.PendingUpdateSuccess;
            string currentVersion = UpdateService.CurrentVersion;
            var settings = SettingsService.Instance.Current;
            string bullets = LoadCurrentVersionWhatsNewBullets();
            if (string.IsNullOrWhiteSpace(bullets))
            {
                bullets = LocalizationService.Get("Main_WhatsNewBullets");
            }

            if (completion != null)
            {
                TxtUpdateSuccess.Text = LocalizationService.Format(
                    "Update_SuccessBanner", completion.FromVersion, completion.ToVersion);
            }
            else if (!string.Equals(settings.LastSeenWhatsNewVersion, currentVersion, StringComparison.OrdinalIgnoreCase))
            {
                string fullWhatsNew = LocalizationService.Format("Main_WhatsNewBanner", currentVersion);
                int nl = fullWhatsNew.IndexOf('\n');
                TxtUpdateSuccess.Text = nl >= 0 ? fullWhatsNew[..nl] : fullWhatsNew;
            }
            else
            {
                if (UpdateSuccessBanner.Visibility == Visibility.Visible)
                {
                    HideUpdateSuccessBanner(consume: false);
                }
                return;
            }

            if (TxtUpdateSuccessDetails != null)
            {
                TxtUpdateSuccessDetails.Text = bullets;
                TxtUpdateSuccessDetails.Visibility = string.IsNullOrWhiteSpace(bullets)
                    ? Visibility.Collapsed
                    : Visibility.Visible;
            }

            if (UpdateSuccessBanner.Visibility == Visibility.Visible)
            {
                return;
            }

            UpdateSuccessBanner.Visibility = Visibility.Visible;
            _updateSuccessTimer?.Stop();
            _updateSuccessTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(15)
            };
            _updateSuccessTimer.Tick += UpdateSuccessTimer_Tick;
            _updateSuccessTimer.Start();
            UpdateWindowHeight();
        }

        private void UpdateSuccessTimer_Tick(object? sender, EventArgs e)
        {
            HideUpdateSuccessBanner(consume: true);
        }

        private void HideUpdateSuccessBanner(bool consume)
        {
            _updateSuccessTimer?.Stop();
            _updateSuccessTimer = null;

            if (UpdateSuccessBanner.Visibility == Visibility.Visible)
            {
                UpdateSuccessBanner.Visibility = Visibility.Collapsed;
                UpdateWindowHeight();
            }

            if (consume)
            {
                string currentVersion = UpdateService.CurrentVersion;
                var settings = SettingsService.Instance.Current;
                if (!string.Equals(settings.LastSeenWhatsNewVersion, currentVersion, StringComparison.OrdinalIgnoreCase))
                {
                    settings.LastSeenWhatsNewVersion = currentVersion;
                    SettingsService.Instance.Save();
                }

                (System.Windows.Application.Current as App)?.ConsumeUpdateSuccess();
            }
        }

        private void BtnUpdateSuccessClose_Click(object sender, RoutedEventArgs e)
        {
            HideUpdateSuccessBanner(consume: true);
        }

        private void BtnUpdateBannerUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_visibleUpdate != null)
            {
                OpenSettingsDialog(true, _visibleUpdate, true);
            }
        }

        private void BtnUpdateBannerAbout_Click(object sender, RoutedEventArgs e)
        {
            if (_visibleUpdate != null)
            {
                OpenSettingsDialog(true, _visibleUpdate, false);
            }
            else
            {
                OpenSettingsDialog(true);
            }
        }

        private void BtnUpdateBannerLater_Click(object sender, RoutedEventArgs e)
        {
            if (_visibleUpdate != null)
            {
                var settings = SettingsService.Instance.Current;
                settings.UpdateSnoozedVersion = _visibleUpdate.Version;
                settings.UpdateSnoozedUntilUtc = DateTime.UtcNow.AddHours(24);
                SettingsService.Instance.Save();
            }

            RefreshUpdateBanner();
        }

        private void BtnUpdateBannerSkip_Click(object sender, RoutedEventArgs e)
        {
            if (_visibleUpdate != null)
            {
                var settings = SettingsService.Instance.Current;
                settings.DismissedUpdateVersion = _visibleUpdate.Version;
                settings.UpdateSnoozedVersion = "";
                settings.UpdateSnoozedUntilUtc = null;
                SettingsService.Instance.Save();
            }

            RefreshUpdateBanner();
        }

        public void OpenSettingsDialog()
        {
            OpenSettingsDialog(false);
        }

        public void OpenSettingsDialog(bool openAbout)
        {
            ShowSettingsWindow(openAbout, false);
        }

        public void OpenSettingsDialog(bool openAbout, ReleaseInfo? update, bool installUpdate)
        {
            ShowSettingsWindow(openAbout, false, update, installUpdate);
        }

        public void OpenAutopilotSettingsDialog()
        {
            ShowSettingsWindow(false, true);
        }

        private void ToggleSettingsDialog()
        {
            if (_settingsWindow != null)
            {
                _settingsWindow.Close();
                return;
            }

            ShowSettingsWindow(false, false);
        }

        private void ShowSettingsWindow(bool openAbout, bool openAutopilot,
            ReleaseInfo? update = null, bool installUpdate = false)
        {
            if (_settingsWindow != null)
            {
                if (openAbout) _settingsWindow.SelectAboutTab();
                if (openAutopilot) _settingsWindow.SelectAutopilotTab();
                _settingsWindow.Activate();
                if (update != null)
                {
                    if (installUpdate) _settingsWindow.BeginUpdateInstall(update);
                    else _settingsWindow.ShowAvailableUpdate(update);
                }
                return;
            }

            var win = new SettingsWindow
            {
                Owner = this,
                OpenAboutOnLoad = openAbout,
                OpenAutopilotOnLoad = openAutopilot,
                PendingUpdate = update,
                PendingUpdateInstall = installUpdate
            };
            DockSideBySide(win);
            _settingsWindow = win;
            win.Closed += (_, _) => UntrackChildWindow(win);
            UpdateChildDialogState();
            UpdateTitleIconStates();
            win.Show();
            win.Activate();
        }

        public void OpenSystemInfoDialog(string? highlightFanKey = null)
        {
            if (_systemInfoWindow != null)
            {
                _systemInfoWindow.Activate();
                if (!string.IsNullOrWhiteSpace(highlightFanKey))
                {
                    _systemInfoWindow.HighlightFan(highlightFanKey);
                }

                return;
            }

            var win = new SystemInfoWindow { Owner = this };
            DockSideBySide(win);
            _systemInfoWindow = win;
            win.Closed += (_, _) => UntrackChildWindow(win);
            UpdateChildDialogState();
            UpdateTitleIconStates();
            win.Show();
            win.Activate();
            if (!string.IsNullOrWhiteSpace(highlightFanKey))
            {
                win.HighlightFan(highlightFanKey);
            }
        }

        private void ToggleSystemInfoDialog()
        {
            if (_systemInfoWindow != null)
            {
                _systemInfoWindow.Close();
                return;
            }

            OpenSystemInfoDialog();
        }

        public void ShowHealthCheckDialog(bool postUpdate = false, bool firstRun = false)
        {
            if (_healthCheckWindow != null)
            {
                if (!_healthCheckWindow.IsVisible)
                {
                    _healthCheckWindow.Show();
                }
                _healthCheckWindow.Activate();
                return;
            }

            var win = new HealthCheckWindow(postUpdate, firstRun) { Owner = this };
            win.OpenSettingsRequested += () => OpenSettingsDialog(false);
            win.OpenSystemInformationRequested += () => OpenSystemInfoDialog();
            _healthCheckWindow = win;
            win.Closed += (_, _) => UntrackChildWindow(win);
            UpdateChildDialogState();
            win.Show();
            win.Activate();
        }

        public void ShowSessionReportDialog()
        {
            if (_sessionReportWindow != null)
            {
                if (!_sessionReportWindow.IsVisible)
                {
                    _sessionReportWindow.Show();
                }
                _sessionReportWindow.Activate();
                return;
            }

            var win = new SessionReportWindow { Owner = this };
            DockSideBySide(win);
            _sessionReportWindow = win;
            win.Closed += (_, _) => UntrackChildWindow(win);
            UpdateChildDialogState();
            win.Show();
            win.Activate();
        }

        public void ShowHistoryDialog()
        {
            if (_historyWindow != null)
            {
                if (!_historyWindow.IsVisible)
                {
                    _historyWindow.Show();
                }
                _historyWindow.Activate();
                return;
            }

            var win = new HistoryWindow { Owner = this };
            DockSideBySide(win);
            _historyWindow = win;
            win.Closed += (_, _) => UntrackChildWindow(win);
            UpdateChildDialogState();
            win.Show();
            win.Activate();
        }

        public void ShowStartupManagerDialog()
        {
            if (_startupManagerWindow != null)
            {
                if (!_startupManagerWindow.IsVisible)
                {
                    _startupManagerWindow.Show();
                }
                _startupManagerWindow.Activate();
                return;
            }

            var win = new StartupManagerWindow { Owner = this };
            DockSideBySide(win);
            _startupManagerWindow = win;
            win.Closed += (_, _) => UntrackChildWindow(win);
            UpdateChildDialogState();
            win.Show();
            win.Activate();
        }

        private void UntrackChildWindow(Window window)
        {
            if (ReferenceEquals(window, _settingsWindow)) _settingsWindow = null;
            if (ReferenceEquals(window, _systemInfoWindow)) _systemInfoWindow = null;
            if (ReferenceEquals(window, _storageCleanupWindow)) _storageCleanupWindow = null;
            if (ReferenceEquals(window, _stressTestWindow)) _stressTestWindow = null;
            if (ReferenceEquals(window, _healthCheckWindow)) _healthCheckWindow = null;
            if (ReferenceEquals(window, _sessionReportWindow)) _sessionReportWindow = null;
            if (ReferenceEquals(window, _historyWindow)) _historyWindow = null;
            if (ReferenceEquals(window, _startupManagerWindow)) _startupManagerWindow = null;

            UpdateChildDialogState();
            UpdateTitleIconStates();
            if (!_isClosing)
            {
                MemoryTrimService.Instance.ScheduleTrim();
            }
        }

        private void UpdateChildDialogState()
        {
            _isChildDialogOpen = _settingsWindow != null ||
                _systemInfoWindow != null ||
                _storageCleanupWindow != null ||
                _stressTestWindow != null ||
                _healthCheckWindow != null ||
                _sessionReportWindow != null ||
                _startupManagerWindow != null;
        }

        private void UpdateTitleIconStates()
        {
            bool settingsOpen = _settingsWindow != null;
            bool systemInfoOpen = _systemInfoWindow != null;
            bool stressTestOpen = _stressTestWindow != null;

            SetTitleIconActive(MiniModeIconPath, Shape.StrokeProperty, _isMiniMode);
            SetTitleIconActive(StressIconRing, Shape.StrokeProperty, stressTestOpen);
            SetTitleIconActive(StressIconBlades, Shape.FillProperty, stressTestOpen);
            SetTitleIconActive(StressIconHub, Shape.FillProperty, stressTestOpen);
            SetTitleIconActive(SettingsIconPath, Shape.FillProperty, settingsOpen);
            SetTitleIconActive(SystemInfoIconPath, Shape.FillProperty, systemInfoOpen);
        }

        private static void SetTitleIconActive(Shape icon, DependencyProperty property, bool active)
        {
            if (active)
            {
                icon.SetResourceReference(property, "WindowBorderBrush");
            }
            else
            {
                icon.SetResourceReference(property, "IconBrush");
            }
        }

        public void DockSideBySide(Window win)
        {
            win.WindowStartupLocation = WindowStartupLocation.Manual;

            Rect workArea = WindowPlacementHelper.GetMonitorWorkAreaDips(this);
            var anchorBounds = new Rect(Left, Top, Width, Height);
            var (targetLeft, targetTop) = WindowPlacementHelper.ComputeSideBySidePosition(
                workArea,
                anchorBounds,
                win.Width,
                win.Height,
                gap: 6);

            win.Left = targetLeft;
            win.Top = targetTop;
        }

        private void BtnOverlay_Click(object sender, RoutedEventArgs e)
        {
            if (System.Windows.Application.Current is App app)
            {
                app.ToggleOverlay();
            }
        }

        private void BtnQuickGameReady_Click(object sender, RoutedEventArgs e)
        {
            GameReadyService.Instance.Toggle();
            RefreshQuickActions();
        }

        private void BtnQuickAutoGame_Click(object sender, RoutedEventArgs e)
        {
            AutopilotService.ToggleAutoGameSuite();
            RefreshQuickActions();
        }

        private static bool IsAutoGameSuiteEnabled(AppSettings s) => s.AutoGameSuiteActive;

        private void BtnQuickKeepAwake_Click(object sender, RoutedEventArgs e)
        {
            if (KeepAwakeService.Instance.IsActive)
            {
                KeepAwakeService.Instance.Stop();
            }
            else
            {
                KeepAwakeService.Instance.StartIndefinite();
            }

            RefreshQuickActions();
        }

        private void BtnQuickOverlay_Click(object sender, RoutedEventArgs e)
        {
            if (System.Windows.Application.Current is App app)
            {
                app.ToggleOverlay();
            }

            RefreshQuickActions();
        }

        private void RefreshQuickActions()
        {
            if (BtnQuickGameReady == null ||
                BtnQuickAutoGame == null ||
                BtnQuickKeepAwake == null ||
                BtnQuickOverlay == null)
            {
                return;
            }

            BtnQuickGameReady.IsChecked = GameReadyService.Instance.IsActive;
            bool autoGameOn = IsAutoGameSuiteEnabled(SettingsService.Instance.Current);
            bool autoGameLatched = autoGameOn && AutopilotService.IsAutoGameLatched;
            BtnQuickAutoGame.IsChecked = autoGameOn;
            string baseLabel = LocalizationService.Get("Main_QuickAutoGame");
            BtnQuickAutoGame.Content = autoGameLatched ? $"● {baseLabel}" : baseLabel;
            BtnQuickAutoGame.ToolTip = autoGameLatched
                ? LocalizationService.Get("Main_QuickAutoGameActive")
                : (autoGameOn
                    ? LocalizationService.Get("Main_QuickAutoGameWaiting")
                    : LocalizationService.Get("Main_QuickAutoGameTooltip"));
            BtnQuickKeepAwake.IsChecked = KeepAwakeService.Instance.IsActive;
            BtnQuickOverlay.IsChecked =
                (System.Windows.Application.Current as App)?.IsOverlayVisibleSnapshot ?? false;
        }

        private void BtnAutopilotRestore_Click(object sender, RoutedEventArgs e)
        {
            AutopilotActionsService.Instance.RestoreNow();
            if (BtnAutopilotRestore != null)
            {
                BtnAutopilotRestore.IsEnabled = false;
            }
        }

        private void BtnAutopilot_Click(object sender, RoutedEventArgs e)
        {
            OpenAutopilotSettingsDialog();
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        public void SetExitConfirmationOpen(bool isOpen)
        {
            _isExitConfirmationOpen = isOpen;
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            ShowKeyboardFocusCues = true;
            if (e.Key == Key.C &&
                Keyboard.Modifiers == ModifierKeys.Control &&
                !IsTextInputFocused())
            {
                CopyDashboardSnapshot();
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Escape && CpuCoresPopup.IsOpen)
            {
                CpuCoresPopup.IsOpen = false;
                e.Handled = true;
            }
            if (e.Key == Key.Escape && (RamBreakdownToolTip.IsOpen || RamBreakdownPopup.IsOpen))
            {
                CloseRamBreakdownToolTip();
                e.Handled = true;
            }
        }

        private static bool IsTextInputFocused() =>
            Keyboard.FocusedElement is TextBoxBase or PasswordBox;

        private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            ShowKeyboardFocusCues = false;
            UpdateCpuTempFocusRing();
            if (_ramTooltipPinned && e.OriginalSource is DependencyObject source &&
                !IsDescendantOf(source, BtnRamBreakdown) &&
                !IsDescendantOf(source, RamBreakdownPopupHost))
            {
                CloseRamBreakdownToolTip();
            }
        }

        private static bool IsDescendantOf(DependencyObject node, DependencyObject ancestor)
        {
            DependencyObject? current = node;
            while (current != null)
            {
                if (ReferenceEquals(current, ancestor))
                {
                    return true;
                }
                current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                    ? VisualTreeHelper.GetParent(current)
                    : LogicalTreeHelper.GetParent(current);
            }
            return false;
        }

        private void BtnRamBreakdown_Click(object sender, RoutedEventArgs e)
        {
            if (RamBreakdownPopup.IsOpen || (RamBreakdownToolTip.IsOpen && _ramTooltipPinned))
            {
                CloseRamBreakdownToolTip();
                return;
            }

            CpuCoresPopup.IsOpen = false;
            RamBreakdownToolTip.IsOpen = false;
            _ramTooltipPinned = true;
            UpdateMemoryBreakdownUi(HardwareMonitorService.Instance.CurrentSnapshot);
            MoveRamContentToPopup();
            RamBreakdownPopup.IsOpen = true;
            UpdateTopRamProcessesTooltip();
        }

        private void BtnRamBreakdown_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (_ramTooltipPinned && !RamBreakdownPopup.IsOpen && !RamBreakdownPopup.IsKeyboardFocusWithin)
            {
                CloseRamBreakdownToolTip();
            }
        }

        private void MoveRamContentToPopup()
        {
            if (RamBreakdownPopupHost.Child == null && ReferenceEquals(RamBreakdownToolTip.Content, RamBreakdownContent))
            {
                RamBreakdownToolTip.Content = null;
                RamBreakdownPopupHost.Child = RamBreakdownContent;
            }
        }

        private void MoveRamContentToToolTip()
        {
            if (ReferenceEquals(RamBreakdownPopupHost.Child, RamBreakdownContent))
            {
                RamBreakdownPopupHost.Child = null;
                RamBreakdownToolTip.Content = RamBreakdownContent;
            }
        }

        private void RamBreakdownPopup_Closed(object? sender, EventArgs e)
        {
            MoveRamContentToToolTip();
            _ramTooltipPinned = false;
        }

        private void RamBreakdownToolTip_Opened(object sender, RoutedEventArgs e)
        {
            if (_ramTooltipPinned || RamBreakdownPopup.IsOpen)
            {
                RamBreakdownToolTip.IsOpen = false;
                return;
            }

            MoveRamContentToToolTip();
            UpdateMemoryBreakdownUi(HardwareMonitorService.Instance.CurrentSnapshot);
            UpdateTopRamProcessesTooltip();
        }

        private async void UpdateTopRamProcessesTooltip()
        {
            if (PnlTipTopProcesses == null || TxtTipTopProcesses == null)
            {
                return;
            }

            int gen = System.Threading.Interlocked.Increment(ref _topRamScanGeneration);
            List<KeyValuePair<string, long>> top3;
            try
            {
                top3 = await System.Threading.Tasks.Task.Run(() =>
                {
                    var pidMap = AutopilotService.EnumerateProcessesByPidToolhelp32(new Dictionary<uint, string>());
                    var totals = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in pidMap)
                    {
                        if (kv.Key <= 4)
                        {
                            continue;
                        }

                        if (!NativeProcessMemory.TryGetWorkingSetBytes(kv.Key, out long ws) || ws <= 0)
                        {
                            continue;
                        }

                        string rawName = kv.Value;
                        string name = rawName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                            ? rawName[..^4]
                            : rawName;
                        if (string.IsNullOrWhiteSpace(name))
                        {
                            continue;
                        }

                        totals[name] = totals.TryGetValue(name, out long existing) ? existing + ws : ws;
                    }

                    return totals
                        .OrderByDescending(kv => kv.Value)
                        .Take(3)
                        .ToList();
                });
            }
            catch
            {
                return;
            }

            void ApplyResult()
            {
                if (gen != _topRamScanGeneration || PnlTipTopProcesses == null || TxtTipTopProcesses == null)
                {
                    return;
                }

                if (top3.Count == 0)
                {
                    PnlTipTopProcesses.Visibility = Visibility.Collapsed;
                    return;
                }

                TxtTipTopProcesses.Text = string.Join(
                    "\n",
                    top3.Select(kv =>
                    {
                        double mb = kv.Value / (1024.0 * 1024.0);
                        string formatted = mb >= 1000.0
                            ? $"{mb / 1024.0:0.00} GB"
                            : MemoryTelemetryService.FormatBytes((ulong)kv.Value);
                        return $"{kv.Key}  —  {formatted}";
                    }));
                TxtTipTopProcesses.Visibility = _topRamProcessesExpanded ? Visibility.Visible : Visibility.Collapsed;
                if (TxtTopProcessesChevron != null)
                {
                    TxtTopProcessesChevron.Text = _topRamProcessesExpanded
                        ? "▾"
                        : (LocalizationService.Instance.IsArabic ? "◂" : "▸");
                }
                PnlTipTopProcesses.Visibility = Visibility.Visible;
            }

            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (Dispatcher.CheckAccess())
            {
                ApplyResult();
            }
            else
            {
                _ = Dispatcher.BeginInvoke(new Action(ApplyResult));
            }
        }

        private void BtnToggleTopProcesses_Click(object sender, RoutedEventArgs e)
        {
            _topRamProcessesExpanded = !_topRamProcessesExpanded;
            var settings = SettingsService.Instance.Current;
            settings.TopRamProcessesExpanded = _topRamProcessesExpanded;
            SettingsService.Instance.Save();
            if (TxtTipTopProcesses != null)
            {
                TxtTipTopProcesses.Visibility = _topRamProcessesExpanded ? Visibility.Visible : Visibility.Collapsed;
            }
            if (TxtTopProcessesChevron != null)
            {
                TxtTopProcessesChevron.Text = _topRamProcessesExpanded
                    ? "▾"
                    : (LocalizationService.Instance.IsArabic ? "◂" : "▸");
            }
        }

        private void RamBreakdownToolTip_Closed(object sender, RoutedEventArgs e)
        {
            _ramTooltipPinned = false;
        }

        private void CloseRamBreakdownToolTip()
        {
            _ramTooltipPinned = false;
            RamBreakdownPopup.IsOpen = false;
            RamBreakdownToolTip.IsOpen = false;
            MoveRamContentToToolTip();
        }

        internal void ExerciseRamTooltipLifecycleForTest()
        {
            if (RamTelemetryZone.ToolTip != null ||
                TxtRamPercent.ToolTip != null ||
                !ReferenceEquals(BtnRamBreakdown.ToolTip, RamBreakdownToolTip))
            {
                throw new InvalidOperationException("RamBreakdownToolTip must be scoped strictly to BtnRamBreakdown.");
            }

            bool IsRamPopupOpenOrPending() =>
                RamBreakdownPopup.IsOpen ||
                (!IsLoaded &&
                 ReferenceEquals(RamBreakdownPopupHost.Child, RamBreakdownContent) &&
                 Equals(RamBreakdownPopup.ReadLocalValue(System.Windows.Controls.Primitives.Popup.IsOpenProperty), true));

            var clickArgs = new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent, BtnRamBreakdown);
            BtnRamBreakdown_Click(BtnRamBreakdown, clickArgs);
            if (!IsRamPopupOpenOrPending() || !RamBreakdownToolTip.StaysOpen || !_ramTooltipPinned)
            {
                throw new InvalidOperationException($"Click-pin open state invalid on RamBreakdownPopup (popupOpen={RamBreakdownPopup.IsOpen}, tipStaysOpen={RamBreakdownToolTip.StaysOpen}, pinned={_ramTooltipPinned}, loaded={IsLoaded}).");
            }

            CloseRamBreakdownToolTip();
            if (RamBreakdownPopup.IsOpen || RamBreakdownToolTip.IsOpen || !RamBreakdownToolTip.StaysOpen || _ramTooltipPinned)
            {
                throw new InvalidOperationException("CloseRamBreakdownToolTip must leave ToolTip.StaysOpen true.");
            }

            var pcsType = typeof(FrameworkElement).Assembly.GetType("System.Windows.Controls.PopupControlService")
                ?? throw new InvalidOperationException("WPF PopupControlService type not found.");
            var pcs = pcsType.GetProperty("Current", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)
                ?.GetValue(null)
                ?? throw new InvalidOperationException("WPF PopupControlService.Current is null.");
            var findMethod = pcsType.GetMethod("FindToolTipOwner", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?? throw new InvalidOperationException("WPF PopupControlService.FindToolTipOwner not found.");
            var showMethod = pcsType.GetMethod("ShowToolTip", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?? throw new InvalidOperationException("WPF PopupControlService.ShowToolTip not found.");
            var dismissMethod = pcsType.GetMethod("DismissToolTips", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                ?? throw new InvalidOperationException("WPF PopupControlService.DismissToolTips not found.");

            var triggerType = findMethod.GetParameters()[1].ParameterType;
            object mouseTrigger = Enum.Parse(triggerType, "Mouse");
            if (findMethod.Invoke(pcs, new object[] { RamTelemetryZone, mouseTrigger }) != null ||
                findMethod.Invoke(pcs, new object[] { TxtRamPercent, mouseTrigger }) != null ||
                !ReferenceEquals(findMethod.Invoke(pcs, new object[] { BtnRamBreakdown, mouseTrigger }), BtnRamBreakdown) ||
                !ReferenceEquals(findMethod.Invoke(pcs, new object[] { TxtRamRatio, mouseTrigger }), BtnRamBreakdown))
            {
                throw new InvalidOperationException("FindToolTipOwner did not scope hover exclusively to BtnRamBreakdown.");
            }

            // Hover #1
            showMethod.Invoke(pcs, new object[] { BtnRamBreakdown, false });
            if (!RamBreakdownToolTip.IsOpen || !RamBreakdownToolTip.StaysOpen)
            {
                throw new InvalidOperationException("Hover #1 failed to open RamBreakdownToolTip.");
            }

            dismissMethod.Invoke(pcs, Array.Empty<object>());
            if (RamBreakdownToolTip.IsOpen || !RamBreakdownToolTip.StaysOpen || _ramTooltipPinned)
            {
                throw new InvalidOperationException("Hover #1 dismiss state invalid on RamBreakdownToolTip.");
            }

            // Hover #2 (regression check after closing)
            showMethod.Invoke(pcs, new object[] { BtnRamBreakdown, false });
            if (!RamBreakdownToolTip.IsOpen || !RamBreakdownToolTip.StaysOpen)
            {
                throw new InvalidOperationException("Hover #2 failed to open RamBreakdownToolTip.");
            }

            dismissMethod.Invoke(pcs, Array.Empty<object>());

            // Pinned + Hover
            BtnRamBreakdown_Click(BtnRamBreakdown, clickArgs);
            showMethod.Invoke(pcs, new object[] { BtnRamBreakdown, false });
            if (!IsRamPopupOpenOrPending() || !RamBreakdownToolTip.StaysOpen)
            {
                throw new InvalidOperationException("Pinned + Hover state invalid on RamBreakdownToolTip.");
            }

            dismissMethod.Invoke(pcs, Array.Empty<object>());
            CloseRamBreakdownToolTip();
        }

        private async void BtnOptimizeRam_Click(object sender, RoutedEventArgs e)
        {
            await MemoryOptimizerService.Instance.OptimizeAsync(MemoryOptimizationTrigger.Manual);
        }

        private void BtnMiniOptimizeRam_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (RamScopeMenu == null || BtnMiniOptimizeRam == null)
            {
                return;
            }

            RamScopeMenu.PlacementTarget = BtnMiniOptimizeRam;
            RamScopeMenu.Placement = PlacementMode.Top;
            RamScopeMenu.HorizontalOffset = 0;
            RamScopeMenu.VerticalOffset = -4;
            RamScopeMenu.IsOpen = true;
            e.Handled = true;
        }

        private void BtnOptimizeRamMenu_Click(object sender, RoutedEventArgs e)
        {
            if (RamScopeMenu == null)
            {
                return;
            }

            RamScopeMenu.PlacementTarget = BtnOptimizeRamMenu;
            RamScopeMenu.Placement = PlacementMode.Bottom;
            RamScopeMenu.HorizontalOffset = 0;
            RamScopeMenu.VerticalOffset = 4;
            RamScopeMenu.IsOpen = true;
        }

        private void RamScopeMenu_Opened(object sender, RoutedEventArgs e)
        {
            var settings = SettingsService.Instance.Current;
            RamScopeMenu.FlowDirection = FlowDirection;
            MenuRamFreeWorkingSets.IsChecked = settings.RamFreeWorkingSets;
            MenuRamClearStandby.IsChecked = settings.RamClearStandby;
            MenuRamPauseBgTrim.IsChecked = StandbyPurgeService.Instance.IsSessionTrimPaused;
        }

        internal (BitmapSource ToolsMenu, BitmapSource RamMenu) RenderWpfContextMenusForTest()
        {
            ToolsContextMenu_Opened(ToolsContextMenu, new RoutedEventArgs());
            RamScopeMenu_Opened(RamScopeMenu, new RoutedEventArgs());
            MenuRamFreeWorkingSets.IsChecked = true;
            MenuRamClearStandby.IsChecked = false;

            return (
                RenderContextMenuBitmapForTest(ToolsContextMenu),
                RenderContextMenuBitmapForTest(RamScopeMenu));
        }

        private static BitmapSource RenderContextMenuBitmapForTest(ContextMenu menu)
        {
            menu.ApplyTemplate();
            menu.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Size desired = menu.DesiredSize;
            int width = Math.Max(1, (int)Math.Ceiling(desired.Width));
            int height = Math.Max(1, (int)Math.Ceiling(desired.Height));
            menu.Arrange(new Rect(0, 0, width, height));
            menu.UpdateLayout();

            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(menu);
            rtb.Freeze();
            return rtb;
        }

        private void MenuRamStorageCleanup_Click(object sender, RoutedEventArgs e)
        {
            if (_storageCleanupWindow != null)
            {
                _storageCleanupWindow.Activate();
                return;
            }

            var window = new StorageCleanupWindow { Owner = this };
            DockSideBySide(window);
            _storageCleanupWindow = window;
            window.Closed += (_, _) => UntrackChildWindow(window);
            UpdateChildDialogState();
            window.Show();
            window.Activate();
        }

        private void MenuRamStartupManager_Click(object sender, RoutedEventArgs e)
        {
            ShowStartupManagerDialog();
        }

        private void MenuRamScope_Click(object sender, RoutedEventArgs e)
        {
            var settings = SettingsService.Instance.Current;
            settings.RamFreeWorkingSets = MenuRamFreeWorkingSets.IsChecked;
            settings.RamClearStandby = MenuRamClearStandby.IsChecked;
            SettingsService.Instance.Save();
            UpdateMemoryTooltipFooter();
        }

        private void MenuRamPauseBgTrim_Click(object sender, RoutedEventArgs e)
        {
            StandbyPurgeService.Instance.SetSessionTrimPaused(MenuRamPauseBgTrim.IsChecked);
            UpdateRamSubstatusAndTooltip(HardwareMonitorService.Instance.CurrentSnapshot.Memory);
        }

        private void OnRamOptimizingStateChanged(bool isOptimizing)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosing)
                {
                    return;
                }

                SetRamOptimizingVisualState(isOptimizing);
                UpdateMemoryTooltipFooter();
            }));
        }

        private void OnRamOptimizationCompleted(MemoryOptimizationResult result)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_isClosing)
                {
                    return;
                }

                UpdateMemoryBreakdownUi(HardwareMonitorService.Instance.CurrentSnapshot);

                if (result.Succeeded)
                {
                    FlashRamSuccessCheckmark();
                }
            }));
        }

        private void SetRamOptimizingVisualState(bool isOptimizing)
        {
            RefreshQuickActions();
            BtnOptimizeRam.IsEnabled = !isOptimizing;
            if (BtnMiniOptimizeRam != null)
            {
                BtnMiniOptimizeRam.IsEnabled = !isOptimizing;
            }
            if (isOptimizing)
            {
                RamCheckIcon.Visibility = Visibility.Collapsed;
                RamCleanIcon.Visibility = Visibility.Visible;
                var pulse = new DoubleAnimation(1.0, 0.35, TimeSpan.FromMilliseconds(350))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever
                };
                OptGlyphHost.BeginAnimation(OpacityProperty, pulse);
            }
            else
            {
                OptGlyphHost.BeginAnimation(OpacityProperty, null);
                OptGlyphHost.Opacity = 1.0;
            }
        }

        private void FlashRamSuccessCheckmark()
        {
            _ramFeedbackTimer?.Stop();
            RamCleanIcon.Visibility = Visibility.Collapsed;
            RamCheckIcon.Visibility = Visibility.Visible;

            _ramFeedbackTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(1500)
            };
            _ramFeedbackTimer.Tick += (_, _) =>
            {
                _ramFeedbackTimer?.Stop();
                if (!_isClosing)
                {
                    RamCheckIcon.Visibility = Visibility.Collapsed;
                    RamCleanIcon.Visibility = Visibility.Visible;
                }
            };
            _ramFeedbackTimer.Start();
        }

        private void UpdateMemoryBreakdownUi(HardwareSnapshot snapshot)
        {
            MemoryBreakdown? mem = snapshot.Memory;
            if (mem == null && MemoryTelemetryService.TryReadBreakdown(out var live))
            {
                mem = live;
            }

            if (mem == null || mem.TotalUsableBytes == 0)
            {
                RamBarInUseCol.Width = new GridLength(0, GridUnitType.Star);
                RamBarStandbyCol.Width = new GridLength(0, GridUnitType.Star);
                RamBarFreeCol.Width = new GridLength(1, GridUnitType.Star);

                TxtTipInstalled.Text = LocalizationService.Format("Ram_InstalledFormat", "--");
                TxtTipInUse.Text = "--";
                TxtTipAvailable.Text = "--";
                TxtTipFree.Text = "--";
                TxtTipStandby.Text = "--";
                TxtTipModified.Text = "--";
                TxtTipCached.Text = "--";
                TxtTipReserved.Text = "--";
                if (TxtTipCommitted != null) TxtTipCommitted.Text = "--";
                TipBarInUseCol.Width = new GridLength(0, GridUnitType.Star);
                TipBarModifiedCol.Width = new GridLength(0, GridUnitType.Star);
                TipBarStandbyCol.Width = new GridLength(0, GridUnitType.Star);
                TipBarFreeCol.Width = new GridLength(1, GridUnitType.Star);
                UpdateMemoryTooltipFooter();
                UpdateRamSubstatusAndTooltip(null);
                return;
            }

            double totalUsable = mem.TotalUsableBytes;
            double rowInUseRatio = mem.InUseBytes / totalUsable;
            double rowStandbyRatio = mem.HasPageListBreakdown
                ? Math.Min(mem.StandbyBytes / totalUsable, Math.Max(0.0, 1.0 - rowInUseRatio))
                : 0.0;
            double rowFreeRatio = Math.Max(0.0, 1.0 - rowInUseRatio - rowStandbyRatio);

            RamBarInUseCol.Width = new GridLength(rowInUseRatio, GridUnitType.Star);
            RamBarStandbyCol.Width = new GridLength(rowStandbyRatio, GridUnitType.Star);
            RamBarFreeCol.Width = new GridLength(rowFreeRatio, GridUnitType.Star);
            if (MiniRamBarInUseCol != null)
            {
                MiniRamBarInUseCol.Width = new GridLength(rowInUseRatio, GridUnitType.Star);
                MiniRamBarStandbyCol.Width = new GridLength(rowStandbyRatio, GridUnitType.Star);
                MiniRamBarFreeCol.Width = new GridLength(rowFreeRatio, GridUnitType.Star);
            }

            ulong barModified = mem.HasPageListBreakdown ? mem.ModifiedBytes : 0UL;
            ulong barStandby = mem.HasPageListBreakdown ? mem.StandbyBytes : 0UL;
            ulong barFree = mem.HasPageListBreakdown ? mem.FreeBytes : mem.AvailableBytes;
            double barDenom = Math.Max(1.0, (double)mem.InUseBytes + barModified + barStandby + barFree);

            TipBarInUseCol.Width = new GridLength(mem.InUseBytes / barDenom, GridUnitType.Star);
            TipBarModifiedCol.Width = new GridLength(barModified / barDenom, GridUnitType.Star);
            TipBarStandbyCol.Width = new GridLength(barStandby / barDenom, GridUnitType.Star);
            TipBarFreeCol.Width = new GridLength(barFree / barDenom, GridUnitType.Star);

            UpdateRamSubstatusAndTooltip(mem);
            TxtTipInstalled.Text = LocalizationService.Format(
                "Ram_InstalledFormat",
                MemoryTelemetryService.FormatBytes(mem.InstalledBytes));

            int inUsePct = (int)Math.Round(mem.InUsePercent);
            int availPct = Math.Max(0, 100 - inUsePct);

            TxtTipInUse.Text = $"{MemoryTelemetryService.FormatBytes(mem.InUseBytes)} ({inUsePct}%)";
            TxtTipAvailable.Text = $"{MemoryTelemetryService.FormatBytes(mem.AvailableBytes)} ({availPct}%)";
            TxtTipFree.Text = mem.HasPageListBreakdown ? MemoryTelemetryService.FormatBytes(mem.FreeBytes) : "--";
            TxtTipStandby.Text = mem.HasPageListBreakdown ? MemoryTelemetryService.FormatBytes(mem.StandbyBytes) : "--";
            TxtTipModified.Text = mem.HasPageListBreakdown ? MemoryTelemetryService.FormatBytes(mem.ModifiedBytes) : "--";
            TxtTipCached.Text = mem.HasPageListBreakdown ? MemoryTelemetryService.FormatBytes(mem.CachedBytes) : "--";
            TxtTipReserved.Text = MemoryTelemetryService.FormatBytes(mem.HardwareReservedBytes);
            if (TxtTipCommitted != null)
            {
                if (mem.CommitLimitBytes > 0)
                {
                    string pf = mem.PagefileUsedBytes > 0
                        ? $" (PF {MemoryTelemetryService.FormatBytes(mem.PagefileUsedBytes)})"
                        : "";
                    TxtTipCommitted.Text = $"{MemoryTelemetryService.FormatBytes(mem.CommittedBytes)} / {MemoryTelemetryService.FormatBytes(mem.CommitLimitBytes)}{pf}";
                    TxtTipCommitted.Foreground = mem.IsMemoryThrashing
                        ? ThemeService.GetBrush("WarningTextBrush")
                        : ThemeService.GetBrush("TextSecondaryBrush");
                    if (DotTipCommitted != null)
                    {
                        DotTipCommitted.Fill = mem.IsMemoryThrashing
                            ? ThemeService.GetBrush("WarningTextBrush")
                            : new SolidColorBrush(Color.FromRgb(0x90, 0xA4, 0xAE));
                    }
                    TxtTipCommitted.ToolTip = mem.IsMemoryThrashing
                        ? LocalizationService.Get("Ram_PressureWarning")
                        : null;
                }
                else
                {
                    TxtTipCommitted.Text = "--";
                    TxtTipCommitted.ToolTip = null;
                }
            }

            UpdateMemoryTooltipFooter();
        }

        private void UpdateMemoryTooltipFooter()
        {
            if (TxtTipFooter == null)
            {
                return;
            }

            TxtTipFooter.Inlines.Clear();
            var optimizer = MemoryOptimizerService.Instance;

            if (optimizer.IsOptimizing)
            {
                TxtTipFooter.Inlines.Add(new System.Windows.Documents.Run(
                    LocalizationService.Get("Ram_FooterOptimizing"))
                {
                    Foreground = RamAccentBrush,
                    FontWeight = FontWeights.SemiBold
                });
                return;
            }

            if (optimizer.LastResult is { RequiresElevation: true })
            {
                TxtTipFooter.Inlines.Add(new System.Windows.Documents.Run(
                    LocalizationService.Get("Ram_FooterAdminRequired"))
                {
                    Foreground = RamWarnBrush
                });
                return;
            }

            var settings = SettingsService.Instance.Current;
            if ((!settings.RamFreeWorkingSets && !settings.RamClearStandby) ||
                optimizer.LastResult is { NoScopeSelected: true })
            {
                TxtTipFooter.Inlines.Add(new System.Windows.Documents.Run(
                    LocalizationService.Get("Ram_FooterNoScope"))
                {
                    Foreground = RamWarnBrush
                });
                return;
            }

            if (optimizer.LastSuccessfulResult is { } lastOk)
            {
                string prefix = LocalizationService.Get("Ram_LastFreedPrefix").TrimEnd();
                string atTime = LocalizationService.Format(
                    "Ram_LastFreedAt",
                    lastOk.TimestampLocal.ToString("hh:mm tt", CultureInfo.CurrentCulture)).TrimStart();

                TxtTipFooter.Inlines.Add(new System.Windows.Documents.Run($"{prefix} ")
                {
                    Foreground = RamFooterTextBrush
                });
                TxtTipFooter.Inlines.Add(new System.Windows.Documents.Run(
                    MemoryTelemetryService.FormatBytes(lastOk.FreedBytes))
                {
                    Foreground = RamAccentBrush,
                    FontWeight = FontWeights.SemiBold
                });
                TxtTipFooter.Inlines.Add(new System.Windows.Documents.Run($" {atTime}")
                {
                    Foreground = RamFooterTextBrush
                });
                return;
            }

            TxtTipFooter.Inlines.Add(new System.Windows.Documents.Run(
                LocalizationService.Get("Ram_FooterHint"))
            {
                Foreground = RamFooterMutedBrush
            });
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2 && e.GetPosition(this).Y <= 44)
            {
                e.Handled = true;
                SetCompactDockMode(!_isMiniMode);
                return;
            }

            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void BtnInstallPawnIo_Click(object sender, RoutedEventArgs e)
        {
            HardwareMonitorService.InstallOrOpenPawnIo();
        }

        private void CpuTempHoverZone_MouseEnter(object sender, MouseEventArgs e)
        {
            UpdateCpuCoreItems(HardwareMonitorService.Instance.CurrentSnapshot);
            CpuCoresPopup.IsOpen = true;
        }

        private void CpuTempHoverZone_MouseLeave(object sender, MouseEventArgs e)
        {
            CpuCoresPopup.IsOpen = false;
        }

        private void BtnCpuTempCores_Click(object sender, RoutedEventArgs e)
        {
            if (CpuCoresPopup.IsOpen)
            {
                CpuCoresPopup.IsOpen = false;
                return;
            }

            UpdateCpuCoreItems(HardwareMonitorService.Instance.CurrentSnapshot);
            CpuCoresPopup.IsOpen = true;
        }

        private void BtnCpuTempCores_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            UpdateCpuTempFocusRing();
            if (!ShowKeyboardFocusCues)
            {
                return;
            }

            UpdateCpuCoreItems(HardwareMonitorService.Instance.CurrentSnapshot);
            CpuCoresPopup.IsOpen = true;
        }

        private void BtnCpuTempCores_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            UpdateCpuTempFocusRing();
            CpuCoresPopup.IsOpen = false;
        }

        /// <summary>
        /// The ring marks keyboard focus only. A mouse click also focuses the button, but the
        /// white outline there reads as a stray border, so cues stay keyboard-only.
        /// </summary>
        private void UpdateCpuTempFocusRing()
        {
            if (BtnCpuTempCores.Template?.FindName("TempFocusBorder", BtnCpuTempCores) is not Border ring)
            {
                return;
            }

            if (ShowKeyboardFocusCues && BtnCpuTempCores.IsKeyboardFocused)
            {
                ring.BorderThickness = new Thickness(2);
                ring.SetResourceReference(Border.BorderBrushProperty, "TextPrimaryBrush");
            }
            else
            {
                ring.BorderThickness = new Thickness(0);
                ring.ClearValue(Border.BorderBrushProperty);
            }
        }

        private void UpdateCpuCoreItems(HardwareSnapshot snapshot)
        {
            TxtCpuPackagePowerPopup.Text = FormatPackagePower(snapshot.CpuPackageWatts);

            var cores = snapshot.CpuCoresTelemetry;
            if (cores.Count == 0)
            {
                CoreItems.Clear();
                TxtCpuCoresUnavailable.Visibility = Visibility.Visible;
                PositionCorePopup();
                return;
            }

            TxtCpuCoresUnavailable.Visibility = Visibility.Collapsed;

            var s = SettingsService.Instance.Current;
            bool isFahrenheit = s.TemperatureUnit == "Fahrenheit";
            string unit = isFahrenheit ? "°F" : "°C";

            CoreColumns = cores.Count <= 16 ? 4 : 6;

            CoreItems.Clear();
            foreach (var core in cores)
            {
                int displayTemp = isFahrenheit
                    ? (int)Math.Round((core.DisplayTemp * 9 / 5.0) + 32)
                    : core.DisplayTemp;

                CoreItems.Add(new CoreReadout
                {
                    Text = $"{core.Name} {displayTemp}{unit}",
                    IsHottest = core.IsHottest
                });
            }

            PositionCorePopup();
        }

        private static string FormatPackagePower(int? watts)
        {
            string value = watts.HasValue
                ? watts.Value.ToString(CultureInfo.InvariantCulture)
                : "--";
            return LocalizationService.Format("Main_PackagePower", value);
        }

        internal static string CompactGpuName(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName))
            {
                return "";
            }

            string trimmed = fullName.Trim();
            string[] prefixes =
            {
                "NVIDIA ",
                "AMD ",
                "Intel(R) ",
                "Intel ",
                "Qualcomm(R) ",
                "Qualcomm "
            };

            foreach (string prefix in prefixes)
            {
                if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return trimmed[prefix.Length..].Trim();
                }
            }

            return trimmed;
        }

        private void UpdateRamSubstatusAndTooltip(MemoryBreakdown? mem)
        {
            var bgStatus = StandbyPurgeService.Instance.GetBackgroundTrimStatus();
            string stateWord = bgStatus.Paused
                ? LocalizationService.Get("Common_Paused")
                : LocalizationService.Get(bgStatus.Enabled ? "Common_On" : "Common_Off");

            if (TxtRamStandbySub != null)
            {
                if (mem != null && mem.HasPageListBreakdown)
                {
                    TxtRamStandbySub.Text = LocalizationService.Format(
                        "Main_RamStandbyBgTrim",
                        MemoryTelemetryService.FormatBytes(mem.StandbyBytes),
                        stateWord);
                }
                else
                {
                    TxtRamStandbySub.Text = LocalizationService.Format("Main_RamBgTrimState", stateWord);
                }
                TxtRamStandbySub.Visibility = Visibility.Visible;
                var purgeSvc = StandbyPurgeService.Instance;
                double freeMb = mem != null ? mem.FreeBytes / (1024.0 * 1024.0) : 0;
                bool highVram = StandbyPurgeService.IsHighVramPressure(
                    HardwareMonitorService.Instance.CurrentSnapshot.GpuVramUsedMb,
                    HardwareMonitorService.Instance.CurrentSnapshot.GpuVramTotalMb);
                string tierText = mem != null
                    ? StandbyPurgeService.ClassifyPressureTier(freeMb, highVram).ToString()
                    : "—";
                long totalOps = purgeSvc.TotalBgTrimCount + purgeSvc.TotalAutoPurgeCount;
                ulong totalFreed = purgeSvc.TotalBgTrimFreedBytes + purgeSvc.TotalAutoPurgeFreedBytes;
                TxtRamStandbySub.ToolTip = LocalizationService.Format(
                    "Main_RamBgTrimTooltip",
                    tierText,
                    MemoryTelemetryService.FormatBytes(bgStatus.LastFreedBytes),
                    MemoryTelemetryService.FormatBytes(totalFreed),
                    totalOps);
            }

            if (BtnOptimizeRam != null)
            {
                string baseTip = LocalizationService.Get("Ram_OptimizeButtonTooltip");
                var purgeStatus = StandbyPurgeService.Instance.GetStatus();
                ulong lastFreed = bgStatus.LastAttemptUtc.HasValue && bgStatus.LastTrimmedCount > 0
                    ? bgStatus.LastFreedBytes
                    : (purgeStatus.LastAttemptUtc.HasValue && purgeStatus.LastSucceeded ? purgeStatus.LastFreedBytes : 0);

                string tipText = lastFreed > 0
                    ? $"{baseTip}\n{LocalizationService.Format("Main_RamAutoFreedTooltip", MemoryTelemetryService.FormatBytes(lastFreed))}"
                    : baseTip;
                BtnOptimizeRam.ToolTip = tipText;
                if (BtnMiniOptimizeRam != null)
                {
                    BtnMiniOptimizeRam.ToolTip = tipText;
                }
            }
        }

        private void ApplyTelemetryVisibility(AppSettings settings)
        {
            if (TxtMiniCoolingState != null)
            {
                bool isCooling = PowerPlanService.Instance.IsCoolingModeActive;
                TxtMiniCoolingState.Text = LocalizationService.Get(
                    isCooling ? "Main_MiniCoolingOn" : "Main_MiniCoolingOff");
            }

            if (TxtGpuDetailsChevron != null)
            {
                TxtGpuDetailsChevron.Text = settings.ShowGpuDetails ? "▴" : "▾";
            }

            if (_isMiniMode)
            {
                if (MiniDockBar != null)
                {
                    MiniDockBar.Visibility = Visibility.Visible;
                }
                HeroCardBorder.Visibility = Visibility.Collapsed;
                HeroRowDefinition.Height = new GridLength(0);
                CpuLargeChartContainer.Visibility = Visibility.Collapsed;
                CoolingModeRow.Visibility = Visibility.Collapsed;
                CoolingRowDefinition.Height = new GridLength(0);
                QuickActionsRow.Visibility = Visibility.Collapsed;
                TelemetryRowsPanel.Visibility = Visibility.Collapsed;
                return;
            }

            if (MiniDockBar != null)
            {
                MiniDockBar.Visibility = Visibility.Collapsed;
            }
            TelemetryRowsPanel.Visibility = Visibility.Visible;

            HeroCardBorder.Visibility = settings.ShowHeroCard
                ? Visibility.Visible
                : Visibility.Collapsed;
            HeroRowDefinition.Height = new GridLength(settings.ShowHeroCard ? 124 : 0);
            CoolingModeRow.Visibility = settings.ShowCoolingModeRow
                ? Visibility.Visible
                : Visibility.Collapsed;
            CoolingRowDefinition.Height = new GridLength(settings.ShowCoolingModeRow ? 64 : 0);
            bool hasAnyQuickAction = settings.ShowQuickGameReady || settings.ShowQuickAutoBoost || settings.ShowQuickKeepAwake || settings.ShowOverlayRow;
            QuickActionsRow.Visibility = (settings.ShowQuickActionsRow && hasAnyQuickAction)
                ? Visibility.Visible
                : Visibility.Collapsed;

            CpuLargeChartContainer.Visibility = settings.ShowCpuGraph && !settings.CpuGraphSmall
                ? Visibility.Visible
                : Visibility.Collapsed;
            CpuSmallChartRow.Visibility = settings.ShowCpuGraph && settings.CpuGraphSmall
                ? Visibility.Visible
                : Visibility.Collapsed;
            CpuSmallChartSeparator.Visibility = CpuSmallChartRow.Visibility;

            CpuSpeedRow.Visibility = settings.ShowCpuClock
                ? Visibility.Visible
                : Visibility.Collapsed;
            CpuSpeedSeparator.Visibility = CpuSpeedRow.Visibility;
            SsdRowsContainer.Visibility = settings.ShowDiskTemp
                ? Visibility.Visible
                : Visibility.Collapsed;
            SsdSeparator.Visibility = SsdRowsContainer.Visibility;
            GpuRow.Visibility = settings.ShowGpuRow
                ? Visibility.Visible
                : Visibility.Collapsed;

            TxtCpuPackageWatts.Visibility = settings.ShowCpuPower
                ? Visibility.Visible
                : Visibility.Collapsed;
            TxtCpuLoad.Visibility = settings.ShowCpuLoad
                ? Visibility.Visible
                : Visibility.Collapsed;
            CpuPackagePowerFooter.Visibility = settings.ShowCpuPower
                ? Visibility.Visible
                : Visibility.Collapsed;
            TxtGpuTemp.Visibility = settings.ShowGpuTemp
                ? Visibility.Visible
                : Visibility.Collapsed;
            TxtGpuPower.Visibility = settings.ShowGpuPower
                ? Visibility.Visible
                : Visibility.Collapsed;
            TxtGpuLoad.Visibility = settings.ShowGpuLoad
                ? Visibility.Visible
                : Visibility.Collapsed;
            TxtGpuName.Visibility = settings.ShowGpuName &&
                !string.IsNullOrWhiteSpace(TxtGpuName.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
            GpuHotspotGroup.Visibility = settings.ShowGpuHotspot
                ? Visibility.Visible
                : Visibility.Collapsed;
            GpuVramGroup.Visibility = settings.ShowGpuVram
                ? Visibility.Visible
                : Visibility.Collapsed;
            GpuFanGroup.Visibility = settings.ShowGpuFan
                ? Visibility.Visible
                : Visibility.Collapsed;
            GpuHealthRow.Visibility = settings.ShowGpuRow &&
                (settings.ShowGpuHotspot || settings.ShowGpuVram || settings.ShowGpuFan)
                ? Visibility.Visible
                : Visibility.Collapsed;
            GpuDetailsRow.Visibility = settings.ShowGpuRow && settings.ShowGpuDetails
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void CpuCoresPopup_Opened(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(PositionCorePopup));
        }

        private void PositionCorePopup()
        {
            if (!CpuCoresPopup.IsOpen)
            {
                return;
            }

            if (CpuCoresPopup.Child is not FrameworkElement popupRoot)
            {
                return;
            }

            popupRoot.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double popupWidth = popupRoot.DesiredSize.Width;
            double popupHeight = popupRoot.DesiredSize.Height;
            if (popupWidth <= 0 || popupHeight <= 0)
            {
                return;
            }

            double desiredOffsetX = BtnCpuTempCores.ActualWidth - popupWidth;

            if (TryGetMonitorWorkArea(out Rect workArea))
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                Point targetScreen = BtnCpuTempCores.PointToScreen(new Point(0, 0));
                double targetLeft = targetScreen.X / dpi.DpiScaleX;
                double targetTop = targetScreen.Y / dpi.DpiScaleY;

                double popupLeft = targetLeft + desiredOffsetX;
                double minLeft = workArea.Left + 4;
                double maxLeft = Math.Max(minLeft, workArea.Right - popupWidth - 4);
                popupLeft = Math.Clamp(popupLeft, minLeft, maxLeft);

                // The bubble sits above the digits. When the dashboard is docked at the top of the
                // screen there is no room for it, so shift it down just enough to stay on screen.
                double popupTop = targetTop - popupHeight - 6;
                double minTop = workArea.Top + 4;
                double maxTop = Math.Max(minTop, workArea.Bottom - popupHeight - 4);
                popupTop = Math.Clamp(popupTop, minTop, maxTop);

                ApplyCorePopupAt(popupLeft, popupTop);
                return;
            }

            double fallbackTop = BtnCpuTempCores.PointToScreen(new Point(0, 0)).Y -
                popupHeight - 6;
            ApplyCorePopupAt(
                BtnCpuTempCores.PointToScreen(new Point(0, 0)).X + desiredOffsetX,
                Math.Max(0, fallbackTop));
        }

        /// <summary>Absolute placement in screen pixels, so the bubble never flips or clips.</summary>
        private void ApplyCorePopupAt(double left, double top)
        {
            CpuCoresPopup.Placement = PlacementMode.Absolute;
            CpuCoresPopup.HorizontalOffset = left;
            CpuCoresPopup.VerticalOffset = top;
            // The bubble sits above the digits, so the tail points down at them.
            CpuCoresCaretUp.Visibility = Visibility.Collapsed;
            CpuCoresCaretDown.Visibility = Visibility.Visible;
        }

        private bool TryGetMonitorWorkArea(out Rect workArea)
        {
            workArea = Rect.Empty;

            try
            {
                IntPtr handle = new WindowInteropHelper(this).Handle;
                if (handle == IntPtr.Zero)
                {
                    return false;
                }

                workArea = WindowPlacementHelper.GetMonitorWorkAreaDips(this);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void OnLanguageChanged()
        {
            LocalizationService.Instance.ApplyWindow(this);
            _ssdRowSignature = null;
            _lastActiveUtilitySignature = "";
            ApplySettings();
            if (PowerProfileMenu?.IsOpen == true)
            {
                BuildPowerProfileMenu();
            }
            UpdateTheme(PowerPlanService.Instance.ActiveProfile, false);
            UpdateTelemetryUI(HardwareMonitorService.Instance.CurrentSnapshot);
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _ssdRowSignature = null;
                UpdateTheme(PowerPlanService.Instance.ActiveProfile, false);
                UpdateTitleIconStates();
                UpdateTelemetryUI(HardwareMonitorService.Instance.CurrentSnapshot);
            }));
        }

        private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}
