using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using CryoTray.Models;
using CryoTray.Services;
using Microsoft.Win32;

namespace CryoTray.Views
{
    public enum StressLoadMode
    {
        AllCores,
        HalfCores,
        SingleCore
    }

    public partial class StressTestWindow : Window
    {
        internal const double ThermalSafetyCutoffCelsius = 95.0;
        internal const double AutoCompareSwitchSeconds = 30.0;
        internal const double AutoCompareTotalSeconds = 60.0;

        private bool _isRunning;
        private bool _isClosing;

        internal bool IsTestRunning => _isRunning;
        private CancellationTokenSource? _testCts;
        private readonly DispatcherTimer _timer;
        private DispatcherTimer? _copyFeedbackTimer;
        private Stopwatch _stopwatch = new();
        private readonly List<double> _testTemps = new();
        private readonly List<bool> _testCoolingStates = new();
        private readonly List<TelemetrySample> _testChartSamples = new();
        private readonly List<TelemetrySample> _recordedSamples = new();
        private long[] _workerIterations = Array.Empty<long>();
        private long _lastIterationTotal;
        private double _lastIterationSampleSeconds;
        private double _peakCpuTempCelsius = double.NaN;
        private StressLoadMode _loadMode = StressLoadMode.AllCores;
        private bool _autoCompareActive;
        private bool _autoCompareManagedPlan;
        private bool _autoPhaseSwitchedToOn;
        private PowerProfileDefinition? _autoCompareRestoreProfile;
        private int? _lastPowerWatts;
        private Task _planSwitchChain = Task.CompletedTask;
        private int _pendingToggleSwitchCount;
        private int _pauseWorkersCount;
        private int _lastHoverDataIndex = -1;

        internal readonly record struct StressCoolingComparison(
            bool HasOffPhase,
            double OffTemp,
            double OffWatts,
            bool HasOnPhase,
            double OnTemp,
            double OnWatts,
            double DeltaTemp,
            double DeltaWatts,
            double OffIterationsPerSecond,
            double OnIterationsPerSecond,
            double PerformanceRetainedPercent,
            double OffGhz = double.NaN,
            double OnGhz = double.NaN,
            double DeltaGhz = double.NaN);

        private const int DefaultFpsReference = 100;
        internal static readonly int[] FpsPresets = { 60, 100, 120, 144, 165, 240 };
        private readonly int _fpsReference = DefaultFpsReference;

        private static Brush PhaseOffChartBrush => ThemeService.GetBrush("CoolingOffTextBrush");
        private static Brush PhaseOnChartBrush => ThemeService.GetBrush("AccentBrush");
        private static Brush DeltaGoodBrush => ThemeService.GetBrush("SuccessTextBrush");
        private static Brush DeltaWarmBrush => ThemeService.GetBrush("CoolingOffTextBrush");
        private static Brush DeltaHintBrush => ThemeService.GetBrush("TextSecondaryBrush");

        private static Brush CreateFrozenBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        public StressTestWindow()
        {
            InitializeComponent();
            LocalizationService.Instance.ApplyWindow(this);

            _timer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1)
            };
            _timer.Tick += Timer_Tick;

            Loaded += StressTestWindow_Loaded;
            Closing += StressTestWindow_Closing;
            Closed += StressTestWindow_Closed;
            PreviewKeyDown += StressTestWindow_PreviewKeyDown;
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
            ThemeService.ThemeChanged += OnThemeChanged;
        }

        private void StressTestWindow_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.C &&
                Keyboard.Modifiers == ModifierKeys.Control &&
                _recordedSamples.Count > 0)
            {
                CopyStressSummary();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape && !_isRunning)
            {
                e.Handled = true;
                Close();
            }
        }

        private IDisposable? _telemetryLease;

        private void StressTestWindow_Loaded(object sender, RoutedEventArgs e)
        {
            _telemetryLease = TelemetryDemandTracker.Instance.Acquire(
                "StressTestWindow", TelemetryDemand.StressTest);
            HardwareMonitorService.Instance.TelemetryUpdated += OnTelemetry;
            PowerPlanService.Instance.CoolingModeChanged += OnCoolingChanged;
            UpdateCoolingDisplay(PowerPlanService.Instance.IsCoolingModeActive);
            UpdateStartStopButtonStyle();
            ApplyTelemetrySnapshot(HardwareMonitorService.Instance.CurrentSnapshot);
            DrawChart();
        }

        private void StressTestWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            _isClosing = true;
            StopTest(restoreAutoComparePlan: true);
        }

        private void StressTestWindow_Closed(object? sender, EventArgs e)
        {
            _isClosing = true;
            StopTest(restoreAutoComparePlan: true);
            Loaded -= StressTestWindow_Loaded;
            Closing -= StressTestWindow_Closing;
            Closed -= StressTestWindow_Closed;
            PreviewKeyDown -= StressTestWindow_PreviewKeyDown;
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            ThemeService.ThemeChanged -= OnThemeChanged;
            HardwareMonitorService.Instance.TelemetryUpdated -= OnTelemetry;
            PowerPlanService.Instance.CoolingModeChanged -= OnCoolingChanged;
            _telemetryLease?.Dispose();
            _telemetryLease = null;
            _timer.Stop();
            _copyFeedbackTimer?.Stop();
            _copyFeedbackTimer = null;
            _testCts?.Dispose();
            _testCts = null;
            DataContext = null;
            Content = null;
        }

        private void OnCoolingChanged(bool active)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosing)
                {
                    UpdateCoolingDisplay(active);
                }
            }));
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosing)
                {
                    UpdateCoolingDisplay(PowerPlanService.Instance.IsCoolingModeActive);
                    UpdateStartStopButtonStyle();
                    DrawChart();
                }
            }));
        }

        private void UpdateCoolingDisplay(bool active)
        {
            string stateLabel = LocalizationService.Get(active ? "Common_On" : "Common_Off");
            var profile = PowerPlanService.Instance.ActiveProfile;
            string? profileName = profile != null ? LocalizationService.GetProfileName(profile) : null;
            string fullText = string.IsNullOrWhiteSpace(profileName)
                ? stateLabel
                : $"{stateLabel} · {profileName}";

            TxtCoolingStatus.Text = fullText;
            TxtCoolingStatus.ToolTip = fullText;
            TxtCoolingStatus.Foreground = active
                ? ThemeService.GetBrush("CoolingOnTextBrush")
                : ThemeService.GetBrush("CoolingOffTextBrush");
        }

        private void OnTelemetry(HardwareSnapshot snapshot)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
                return;
            }

            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_isClosing)
                {
                    ApplyTelemetrySnapshot(snapshot);
                }
            }));
        }

        private void ApplyTelemetrySnapshot(HardwareSnapshot snapshot)
        {
            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            string unit = isFahrenheit ? "°F" : "°C";
            bool hasTemp = double.IsFinite(snapshot.CpuTemp) && snapshot.CpuTemp > 0;
            if (hasTemp)
            {
                double displayTemperature = isFahrenheit
                    ? (snapshot.CpuTemp * 9 / 5) + 32
                    : snapshot.CpuTemp;
                TxtTestTemp.Text = $"{Math.Round(displayTemperature)} {unit}";
            }
            else
            {
                TxtTestTemp.Text = $"-- {unit}";
            }

            TxtTestSpeed.Text = double.IsFinite(snapshot.CpuGhz) && snapshot.CpuGhz > 0
                ? $"{snapshot.CpuGhz:0.00} GHz"
                : "-- GHz";

            _lastPowerWatts = snapshot.CpuPackageWatts;
            TxtTestWatts.Text = snapshot.CpuPackageWatts.HasValue && snapshot.CpuPackageWatts.Value > 0
                ? LocalizationService.Format("Stress_PowerLabel", snapshot.CpuPackageWatts.Value)
                : LocalizationService.Get("Stress_PowerNone");

            if (_isRunning)
            {
                if (hasTemp && (!double.IsFinite(_peakCpuTempCelsius) || snapshot.CpuTemp > _peakCpuTempCelsius))
                {
                    _peakCpuTempCelsius = snapshot.CpuTemp;
                }
                UpdatePeakTempDisplay(isFahrenheit, unit);

                var sample = TelemetrySample.FromSnapshot(snapshot);
                sample.StressIterationsPerSecond = TakeIterationRate(sample.CoolingModeActive);
                _recordedSamples.Add(sample);
                BtnExportCsv.IsEnabled = _recordedSamples.Count > 0;
                BtnCopySummary.IsEnabled = _recordedSamples.Count > 0;
                if (hasTemp)
                {
                    _testTemps.Add(snapshot.CpuTemp);
                    _testCoolingStates.Add(snapshot.CoolingModeActive);
                    _testChartSamples.Add(sample);
                    DrawChart();
                }
                UpdateComparisonDisplay();

                if (ShouldTriggerThermalCutoff(_isRunning, snapshot.CpuTemp))
                {
                    StopTest(restoreAutoComparePlan: true);
                    double cutoffDisplay = isFahrenheit
                        ? (ThermalSafetyCutoffCelsius * 9.0 / 5.0) + 32.0
                        : ThermalSafetyCutoffCelsius;
                    ShowNotice(
                        LocalizationService.Format("Stress_ThermalCutoff", $"{Math.Round(cutoffDisplay)} {unit}"),
                        isDanger: true);
                }
            }
        }

        private void UpdatePeakTempDisplay(bool isFahrenheit, string unit)
        {
            if (TxtTestPeakTemp == null)
            {
                return;
            }

            if (double.IsFinite(_peakCpuTempCelsius) && _peakCpuTempCelsius > 0)
            {
                double peakDisplay = isFahrenheit
                    ? (_peakCpuTempCelsius * 9.0 / 5.0) + 32.0
                    : _peakCpuTempCelsius;
                TxtTestPeakTemp.Text = LocalizationService.Format(
                    "Stress_PeakTemp",
                    $"{Math.Round(peakDisplay)} {unit}");
            }
            else
            {
                TxtTestPeakTemp.Text = LocalizationService.Get("Stress_PeakNone");
            }
        }

        internal static StressCoolingComparison ComputeCoolingComparison(
            IReadOnlyList<TelemetrySample> samples,
            bool isFahrenheit)
        {
            const int trailingWindow = 5;

            var offSamples = new List<TelemetrySample>();
            var onSamples = new List<TelemetrySample>();
            for (int i = 0; i < samples.Count; i++)
            {
                var sample = samples[i];
                if (!double.IsFinite(sample.CpuTemp) || sample.CpuTemp <= 0)
                {
                    continue;
                }

                if (sample.CoolingModeActive)
                {
                    onSamples.Add(sample);
                }
                else
                {
                    offSamples.Add(sample);
                }
            }

            (bool hasOff, double offTemp, double offWatts, double offIterations, double offGhz) =
                SummarizePhase(offSamples, trailingWindow, isFahrenheit);
            (bool hasOn, double onTemp, double onWatts, double onIterations, double onGhz) =
                SummarizePhase(onSamples, trailingWindow, isFahrenheit);

            double deltaTemp = hasOff && hasOn ? onTemp - offTemp : double.NaN;
            double deltaWatts = hasOff && hasOn && double.IsFinite(offWatts) && double.IsFinite(onWatts)
                ? onWatts - offWatts
                : double.NaN;
            double deltaGhz = hasOff && hasOn && double.IsFinite(offGhz) && double.IsFinite(onGhz)
                ? onGhz - offGhz
                : double.NaN;
            double performanceRetained = hasOff && hasOn &&
                                         double.IsFinite(offIterations) && offIterations > 0 &&
                                         double.IsFinite(onIterations) && onIterations > 0
                ? onIterations / offIterations * 100.0
                : double.NaN;

            return new StressCoolingComparison(
                hasOff, offTemp, offWatts,
                hasOn, onTemp, onWatts,
                deltaTemp, deltaWatts,
                offIterations, onIterations, performanceRetained,
                offGhz, onGhz, deltaGhz);
        }

        private static (bool HasSamples, double AvgTemp, double AvgWatts, double AvgIterations, double AvgGhz) SummarizePhase(
            List<TelemetrySample> samples,
            int trailingWindow,
            bool isFahrenheit)
        {
            if (samples.Count == 0)
            {
                return (false, double.NaN, double.NaN, double.NaN, double.NaN);
            }

            int start = Math.Max(0, samples.Count - trailingWindow);
            int count = samples.Count - start;
            double tempSum = 0;
            double wattsSum = 0;
            int wattsCount = 0;
            double iterationsSum = 0;
            int iterationsCount = 0;
            double ghzSum = 0;
            int ghzCount = 0;

            for (int i = start; i < samples.Count; i++)
            {
                double temp = isFahrenheit ? (samples[i].CpuTemp * 9 / 5) + 32 : samples[i].CpuTemp;
                tempSum += temp;

                int? cpuPower = samples[i].CpuPowerWatts;
                if (cpuPower.HasValue && cpuPower.Value > 0)
                {
                    wattsSum += cpuPower.Value;
                    wattsCount++;
                }

                double iterations = samples[i].StressIterationsPerSecond;
                if (double.IsFinite(iterations) && iterations > 0)
                {
                    iterationsSum += iterations;
                    iterationsCount++;
                }

                double ghz = samples[i].CpuGhz;
                if (double.IsFinite(ghz) && ghz > 0)
                {
                    ghzSum += ghz;
                    ghzCount++;
                }
            }

            double avgTemp = tempSum / count;
            double avgWatts = wattsCount > 0 ? wattsSum / wattsCount : double.NaN;
            double avgIterations = iterationsCount > 0 ? iterationsSum / iterationsCount : double.NaN;
            double avgGhz = ghzCount > 0 ? ghzSum / ghzCount : double.NaN;
            return (true, avgTemp, avgWatts, avgIterations, avgGhz);
        }

        private double TakeIterationRate(bool coolingModeActive)
        {
            double nowSeconds = _stopwatch.Elapsed.TotalSeconds;
            long totalIterations = 0;
            var counts = _workerIterations;
            for (int i = 0; i < counts.Length; i++)
            {
                totalIterations += Volatile.Read(ref counts[i]);
            }

            double elapsedSeconds = nowSeconds - _lastIterationSampleSeconds;
            long deltaIterations = totalIterations - _lastIterationTotal;
            bool phaseChanged = _recordedSamples.Count > 0 &&
                                _recordedSamples[_recordedSamples.Count - 1].CoolingModeActive != coolingModeActive;

            _lastIterationSampleSeconds = nowSeconds;
            _lastIterationTotal = totalIterations;

            if (elapsedSeconds < 0.5 || deltaIterations < 0 || phaseChanged)
            {
                return double.NaN;
            }

            return deltaIterations / elapsedSeconds;
        }

        private void UpdateComparisonDisplay()
        {
            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            string unit = isFahrenheit ? "°F" : "°C";
            var cmp = ComputeCoolingComparison(_recordedSamples, isFahrenheit);

            TxtPhaseOff.Text = cmp.HasOffPhase
                ? FormatPhaseText(cmp.OffTemp, cmp.OffWatts, unit)
                : "--";
            TxtPhaseOn.Text = cmp.HasOnPhase
                ? FormatPhaseText(cmp.OnTemp, cmp.OnWatts, unit)
                : "--";

            if (cmp.HasOffPhase && double.IsFinite(cmp.OffGhz) && cmp.OffGhz > 0)
            {
                TxtPhaseOffGhz.Text = $"{cmp.OffGhz:0.00} GHz";
                TxtPhaseOffGhz.Visibility = Visibility.Visible;
            }
            else
            {
                TxtPhaseOffGhz.Text = string.Empty;
                TxtPhaseOffGhz.Visibility = Visibility.Collapsed;
            }

            if (cmp.HasOnPhase && double.IsFinite(cmp.OnGhz) && cmp.OnGhz > 0)
            {
                TxtPhaseOnGhz.Text = $"{cmp.OnGhz:0.00} GHz";
                TxtPhaseOnGhz.Visibility = Visibility.Visible;
            }
            else
            {
                TxtPhaseOnGhz.Text = string.Empty;
                TxtPhaseOnGhz.Visibility = Visibility.Collapsed;
            }

            if (cmp.HasOffPhase && cmp.HasOnPhase)
            {
                long deltaTempRounded = (long)Math.Round(cmp.DeltaTemp);
                string tempSign = deltaTempRounded > 0 ? "+" : "";
                string deltaText = $"{tempSign}{deltaTempRounded} {unit}";
                if (double.IsFinite(cmp.DeltaWatts))
                {
                    long deltaWattsRounded = (long)Math.Round(cmp.DeltaWatts);
                    string wattSign = deltaWattsRounded > 0 ? "+" : "";
                    deltaText += $" · {wattSign}{deltaWattsRounded} W";
                }

                TxtPhaseDelta.Text = deltaText;
                TxtPhaseDelta.Foreground = cmp.DeltaTemp <= 0 ? DeltaGoodBrush : DeltaWarmBrush;

                if (double.IsFinite(cmp.DeltaGhz))
                {
                    string ghzSign = cmp.DeltaGhz > 0.005 ? "+" : "";
                    TxtPhaseDeltaGhz.Text = $"Δ {ghzSign}{cmp.DeltaGhz:0.00} GHz";
                    TxtPhaseDeltaGhz.Visibility = Visibility.Visible;
                }
                else
                {
                    TxtPhaseDeltaGhz.Text = string.Empty;
                    TxtPhaseDeltaGhz.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                TxtPhaseDelta.Text = LocalizationService.Get("Stress_DeltaHint");
                TxtPhaseDelta.Foreground = DeltaHintBrush;
                TxtPhaseDeltaGhz.Text = string.Empty;
                TxtPhaseDeltaGhz.Visibility = Visibility.Collapsed;
            }

            if (double.IsFinite(cmp.PerformanceRetainedPercent))
            {
                long retainedPercent = (long)Math.Round(cmp.PerformanceRetainedPercent);
                TxtPerformanceRetained.Text = LocalizationService.Format(
                    "Stress_PerformanceRetained",
                    retainedPercent);
                TxtPerformanceRetained.Visibility = Visibility.Visible;
            }
            else
            {
                TxtPerformanceRetained.Text = string.Empty;
                TxtPerformanceRetained.Visibility = Visibility.Collapsed;
            }
        }

        internal static (long ProjectedFps, long LostFps) ComputeFpsImpact(
            double retainedPercent,
            int referenceFps = DefaultFpsReference)
        {
            if (!double.IsFinite(retainedPercent) || referenceFps <= 0)
            {
                return (0, 0);
            }

            double clampedPercent = Math.Clamp(retainedPercent, 0.0, 100.0);
            long projected = (long)Math.Round(referenceFps * clampedPercent / 100.0);
            return (projected, referenceFps - projected);
        }

        internal static int NormalizeFpsReference(int fps)
        {
            return Array.IndexOf(FpsPresets, fps) >= 0 ? fps : DefaultFpsReference;
        }

        private static string FormatPhaseText(double temp, double watts, string unit)
        {
            string tempPart = $"{Math.Round(temp)} {unit}";
            return double.IsFinite(watts) && watts > 0
                ? $"{tempPart} · {Math.Round(watts)} W"
                : tempPart;
        }

        private void ChartCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            DrawChart();
        }

        private void CmbStressLoadMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbStressLoadMode == null)
            {
                return;
            }

            _loadMode = CmbStressLoadMode.SelectedIndex switch
            {
                1 => StressLoadMode.HalfCores,
                2 => StressLoadMode.SingleCore,
                _ => StressLoadMode.AllCores
            };
        }

        internal static int ResolveWorkerThreadCount(int processorCount, StressLoadMode mode)
        {
            int safeCores = Math.Max(1, processorCount);
            return mode switch
            {
                StressLoadMode.SingleCore => 1,
                StressLoadMode.HalfCores => Math.Max(1, safeCores / 2),
                _ => safeCores
            };
        }

        internal static bool ShouldTriggerThermalCutoff(
            bool isRunning,
            double cpuTempCelsius,
            double cutoffCelsius = ThermalSafetyCutoffCelsius)
        {
            return isRunning &&
                double.IsFinite(cpuTempCelsius) &&
                cpuTempCelsius >= cutoffCelsius;
        }

        internal static (bool ShouldSwitchToCoolingOn, bool ShouldComplete) EvaluateAutoCompareStep(
            bool autoCompareActive,
            double elapsedSeconds,
            bool phaseSwitchedToOn)
        {
            if (!autoCompareActive || !double.IsFinite(elapsedSeconds) || elapsedSeconds < 0)
            {
                return (false, false);
            }

            bool switchToOn = !phaseSwitchedToOn && elapsedSeconds >= AutoCompareSwitchSeconds;
            bool complete = elapsedSeconds >= AutoCompareTotalSeconds;
            return (switchToOn, complete);
        }

        internal static string FormatStressSummary(
            StressCoolingComparison cmp,
            int elapsedSeconds,
            double peakTempCelsius,
            StressLoadMode loadMode,
            int fpsReference,
            bool isFahrenheit,
            string unit)
        {
            var sb = new StringBuilder();
            string loadKey = loadMode switch
            {
                StressLoadMode.HalfCores => "Stress_LoadHalfCores",
                StressLoadMode.SingleCore => "Stress_LoadSingleCore",
                _ => "Stress_LoadAllCores"
            };
            TimeSpan elapsed = TimeSpan.FromSeconds(Math.Max(0, elapsedSeconds));
            sb.AppendLine($"{LocalizationService.Get("Stress_Header")} ({LocalizationService.Get(loadKey)} · {elapsed:mm\\:ss})");

            if (double.IsFinite(peakTempCelsius) && peakTempCelsius > 0)
            {
                double peakDisplay = isFahrenheit ? (peakTempCelsius * 9.0 / 5.0) + 32.0 : peakTempCelsius;
                sb.AppendLine(LocalizationService.Format("Stress_PeakTemp", $"{Math.Round(peakDisplay)} {unit}"));
            }

            sb.AppendLine($"{LocalizationService.Get("Stress_PhaseOff")}: {(cmp.HasOffPhase ? FormatPhaseText(cmp.OffTemp, cmp.OffWatts, unit) : "--")}");
            sb.AppendLine($"{LocalizationService.Get("Stress_PhaseOn")}: {(cmp.HasOnPhase ? FormatPhaseText(cmp.OnTemp, cmp.OnWatts, unit) : "--")}");

            if (cmp.HasOffPhase && cmp.HasOnPhase)
            {
                long deltaT = (long)Math.Round(cmp.DeltaTemp);
                string deltaText = $"{(deltaT > 0 ? "+" : "")}{deltaT} {unit}";
                if (double.IsFinite(cmp.DeltaWatts))
                {
                    long deltaW = (long)Math.Round(cmp.DeltaWatts);
                    deltaText += $" · {(deltaW > 0 ? "+" : "")}{deltaW} W";
                }
                if (double.IsFinite(cmp.DeltaGhz))
                {
                    string ghzSign = cmp.DeltaGhz > 0.005 ? "+" : "";
                    deltaText += $" · {ghzSign}{cmp.DeltaGhz:0.00} GHz";
                }
                sb.AppendLine($"{LocalizationService.Get("Stress_PhaseDelta")}: {deltaText}");
            }

            if (double.IsFinite(cmp.PerformanceRetainedPercent))
            {
                long retained = (long)Math.Round(cmp.PerformanceRetainedPercent);
                sb.AppendLine(LocalizationService.Format("Stress_PerformanceRetained", retained));
            }

            return sb.ToString().TrimEnd();
        }

        private void DrawChart()
        {
            ChartCanvas.Children.Clear();
            TxtChartEmptyHint.Visibility = (_isRunning || _testTemps.Count >= 2)
                ? Visibility.Collapsed
                : Visibility.Visible;

            double w = ChartCanvas.ActualWidth;
            double h = ChartCanvas.ActualHeight;
            if (w <= 0 || h <= 0) return;

            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            double minT = 30;
            double maxT = 100;
            double labelMax = isFahrenheit ? (maxT * 9.0 / 5.0) + 32.0 : maxT;
            double labelMin = isFahrenheit ? (minT * 9.0 / 5.0) + 32.0 : minT;

            // Draw horizontal reference grid
            for (int i = 1; i <= 3; i++)
            {
                double y = (h / 4.0) * i;
                var line = new Line
                {
                    X1 = 0,
                    X2 = w,
                    Y1 = y,
                    Y2 = y,
                    Stroke = ThemeService.GetBrush("ChartGridBrush"),
                    StrokeThickness = 1
                };
                ChartCanvas.Children.Add(line);
            }

            // Draw dashed 95°C safety cutoff line
            double cutoffNorm = Math.Clamp((ThermalSafetyCutoffCelsius - minT) / (maxT - minT), 0, 1);
            double cutoffY = h - (cutoffNorm * (h - 10) + 5);
            double cutoffDisplay = isFahrenheit
                ? (ThermalSafetyCutoffCelsius * 9.0 / 5.0) + 32.0
                : ThermalSafetyCutoffCelsius;
            var cutoffLine = new Line
            {
                X1 = 0,
                X2 = w,
                Y1 = cutoffY,
                Y2 = cutoffY,
                Stroke = ThemeService.GetBrush("DangerTextBrush"),
                StrokeThickness = 1,
                StrokeDashArray = new DoubleCollection { 4, 3 },
                Opacity = 0.65,
                IsHitTestVisible = false
            };
            ChartCanvas.Children.Add(cutoffLine);

            var cutoffLabel = new TextBlock
            {
                Text = LocalizationService.Format("Stress_CutoffLabel", Math.Round(cutoffDisplay)),
                Foreground = ThemeService.GetBrush("DangerTextBrush"),
                FontSize = 8.5,
                FontWeight = FontWeights.SemiBold,
                Opacity = 0.8,
                IsHitTestVisible = false
            };
            Canvas.SetLeft(cutoffLabel, 42);
            Canvas.SetTop(cutoffLabel, Math.Max(1, cutoffY + 2));
            ChartCanvas.Children.Add(cutoffLabel);

            void AddScaleLabel(double deg, double top)
            {
                var lbl = new TextBlock
                {
                    Text = $"{Math.Round(deg)}°",
                    Foreground = ThemeService.GetBrush("TextTertiaryBrush"),
                    FontSize = 9.5,
                    IsHitTestVisible = false
                };
                Canvas.SetLeft(lbl, 6);
                Canvas.SetTop(lbl, top);
                ChartCanvas.Children.Add(lbl);
            }

            AddScaleLabel(labelMax, 3);
            AddScaleLabel(labelMin, Math.Max(14, h - 16));

            if (_testTemps.Count < 2) return;

            int maxCount = 60;
            int startIdx = Math.Max(0, _testTemps.Count - maxCount);
            int count = _testTemps.Count - startIdx;
            double stepX = w / Math.Max(1, count - 1);

            double prevX = 0;
            double prevY = 0;
            for (int i = 0; i < count; i++)
            {
                double t = _testTemps[startIdx + i];
                double norm = (t - minT) / (maxT - minT);
                norm = Math.Clamp(norm, 0, 1);
                double y = h - (norm * (h - 10) + 5);
                double x = i * stepX;

                if (i > 0)
                {
                    bool segmentCoolingOn = startIdx + i < _testCoolingStates.Count && _testCoolingStates[startIdx + i];
                    ChartCanvas.Children.Add(new Line
                    {
                        X1 = prevX,
                        Y1 = prevY,
                        X2 = x,
                        Y2 = y,
                        Stroke = segmentCoolingOn ? PhaseOnChartBrush : PhaseOffChartBrush,
                        StrokeThickness = 2,
                        StrokeStartLineCap = PenLineCap.Round,
                        StrokeEndLineCap = PenLineCap.Round
                    });
                }

                prevX = x;
                prevY = y;
            }
        }

        private void ChartCanvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (_testTemps.Count < 2 || ChartCanvas.ActualWidth <= 0 || ChartCanvas.ActualHeight <= 0)
            {
                HideChartHover();
                return;
            }

            double w = ChartCanvas.ActualWidth;
            double h = ChartCanvas.ActualHeight;
            int maxCount = 60;
            int startIdx = Math.Max(0, _testTemps.Count - maxCount);
            int count = _testTemps.Count - startIdx;
            double stepX = w / Math.Max(1, count - 1);

            Point pos = e.GetPosition(ChartCanvas);
            int relIdx = Math.Clamp((int)Math.Round(pos.X / stepX), 0, count - 1);
            int dataIdx = startIdx + relIdx;

            if (dataIdx == _lastHoverDataIndex && ChartHoverTooltip.Visibility == Visibility.Visible)
            {
                return;
            }
            _lastHoverDataIndex = dataIdx;

            const double minT = 30;
            const double maxT = 100;
            double tempC = _testTemps[dataIdx];
            double norm = Math.Clamp((tempC - minT) / (maxT - minT), 0, 1);
            double px = relIdx * stepX;
            double py = h - (norm * (h - 10) + 5);
            bool coolingOn = dataIdx < _testCoolingStates.Count && _testCoolingStates[dataIdx];

            HoverCrosshairLine.X1 = px;
            HoverCrosshairLine.X2 = px;
            HoverCrosshairLine.Y1 = 0;
            HoverCrosshairLine.Y2 = h;
            HoverCrosshairLine.Visibility = Visibility.Visible;

            HoverPointDot.Fill = coolingOn ? PhaseOnChartBrush : PhaseOffChartBrush;
            Canvas.SetLeft(HoverPointDot, px - 3.5);
            Canvas.SetTop(HoverPointDot, py - 3.5);
            HoverPointDot.Visibility = Visibility.Visible;

            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            string unit = isFahrenheit ? "°F" : "°C";
            double displayTemp = isFahrenheit ? (tempC * 9.0 / 5.0) + 32.0 : tempC;
            var parts = new List<string>();

            if (dataIdx < _testChartSamples.Count)
            {
                var sample = _testChartSamples[dataIdx];
                if (_testChartSamples.Count > 0)
                {
                    TimeSpan dt = sample.Timestamp - _testChartSamples[0].Timestamp;
                    if (dt < TimeSpan.Zero) dt = TimeSpan.Zero;
                    parts.Add($"{dt:mm\\:ss}");
                }
                parts.Add($"{Math.Round(displayTemp)} {unit}");
                if (sample.CpuPowerWatts.HasValue && sample.CpuPowerWatts.Value > 0)
                {
                    parts.Add($"{sample.CpuPowerWatts.Value} W");
                }
                if (double.IsFinite(sample.CpuGhz) && sample.CpuGhz > 0)
                {
                    parts.Add($"{sample.CpuGhz:0.00} GHz");
                }
            }
            else
            {
                parts.Add($"{Math.Round(displayTemp)} {unit}");
            }

            parts.Add(LocalizationService.Get(coolingOn ? "Common_On" : "Common_Off"));
            TxtChartHoverTooltip.Text = string.Join(" · ", parts);
            ChartHoverTooltip.Visibility = Visibility.Visible;
            ChartHoverTooltip.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

            double tipW = ChartHoverTooltip.DesiredSize.Width;
            double tipH = ChartHoverTooltip.DesiredSize.Height;
            double tipLeft = px + 10;
            if (tipLeft + tipW > w - 4)
            {
                tipLeft = px - tipW - 10;
            }
            tipLeft = Math.Clamp(tipLeft, 4, Math.Max(4, w - tipW - 4));
            double tipTop = py >= tipH + 26 ? py - tipH - 8 : py + 10;
            tipTop = Math.Clamp(tipTop, 22, Math.Max(22, h - tipH - 4));
            ChartHoverTooltipTransform.X = tipLeft;
            ChartHoverTooltipTransform.Y = tipTop;
        }

        private void ChartCanvas_MouseLeave(object sender, MouseEventArgs e)
        {
            HideChartHover();
        }

        private void HideChartHover()
        {
            _lastHoverDataIndex = -1;
            if (HoverCrosshairLine != null) HoverCrosshairLine.Visibility = Visibility.Collapsed;
            if (HoverPointDot != null) HoverPointDot.Visibility = Visibility.Collapsed;
            if (ChartHoverTooltip != null) ChartHoverTooltip.Visibility = Visibility.Collapsed;
        }

        private void BtnStartStop_Click(object sender, RoutedEventArgs e)
        {
            if (!_isRunning)
            {
                StartTest();
            }
            else
            {
                StopTest(restoreAutoComparePlan: true);
            }
        }

        private void StartTest()
        {
            _isRunning = true;
            _testTemps.Clear();
            _testCoolingStates.Clear();
            _testChartSamples.Clear();
            _recordedSamples.Clear();
            HideChartHover();
            _peakCpuTempCelsius = double.NaN;
            _lastIterationTotal = 0;
            _lastIterationSampleSeconds = 0;
            HideNotice();

            var snapshot = HardwareMonitorService.Instance.CurrentSnapshot;
            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            string unit = isFahrenheit ? "°F" : "°C";
            if (double.IsFinite(snapshot.CpuTemp) && snapshot.CpuTemp > 0)
            {
                _peakCpuTempCelsius = snapshot.CpuTemp;
            }
            UpdatePeakTempDisplay(isFahrenheit, unit);

            _autoCompareActive = ChkAutoCompare?.IsChecked == true;
            _autoPhaseSwitchedToOn = false;
            _autoCompareManagedPlan = false;
            _autoCompareRestoreProfile = null;
            if (_autoCompareActive)
            {
                _autoCompareRestoreProfile = PowerPlanService.Instance.ActiveProfile;
                _autoCompareManagedPlan = true;
                if (PowerPlanService.Instance.IsCoolingModeActive)
                {
                    QueuePlanSwitch(() => PowerPlanService.Instance.SetCoolingMode(false), lockToggleButton: false);
                }
            }
            UpdateAutoPhaseDisplay(0);

            if (CmbStressLoadMode != null) CmbStressLoadMode.IsEnabled = false;
            if (ChkAutoCompare != null) ChkAutoCompare.IsEnabled = false;

            _recordedSamples.Add(TelemetrySample.FromSnapshot(HardwareMonitorService.Instance.CurrentSnapshot));
            BtnExportCsv.IsEnabled = _recordedSamples.Count > 0;
            BtnCopySummary.IsEnabled = _recordedSamples.Count > 0;
            UpdateComparisonDisplay();
            DrawChart();
            _stopwatch.Restart();
            _timer.Start();

            UpdateStartStopButtonStyle();

            _testCts?.Cancel();
            _testCts?.Dispose();
            _testCts = new CancellationTokenSource();
            var token = _testCts.Token;

            // Use dedicated BelowNormal OS threads so full CPU load never starves ThreadPool polling.
            int cores = ResolveWorkerThreadCount(Environment.ProcessorCount, _loadMode);
            var iterationCounts = new long[cores];
            _workerIterations = iterationCounts;
            for (int c = 0; c < cores; c++)
            {
                int workerIndex = c;
                var worker = new Thread(() =>
                {
                    double value = 1.0 + workerIndex;
                    long iterations = 0;
                    while (!token.IsCancellationRequested)
                    {
                        value = Math.Sqrt(value + 1.0) + Math.Sin(value) * 1e-9;
                        iterations++;
                        if ((iterations & 0x3FF) == 0)
                        {
                            Volatile.Write(ref iterationCounts[workerIndex], iterations);
                            while (ShouldPauseWorker(Volatile.Read(ref _pauseWorkersCount), token.IsCancellationRequested))
                            {
                                Thread.Sleep(10);
                            }
                        }
                    }

                    Volatile.Write(ref iterationCounts[workerIndex], iterations);
                })
                {
                    IsBackground = true,
                    Priority = ThreadPriority.BelowNormal,
                    Name = $"CryoTray-Stress-{c}"
                };
                worker.Start();
            }
        }

        private void StopTest(bool restoreAutoComparePlan = false)
        {
            if (!_isRunning) return;

            _isRunning = false;
            var cts = _testCts;
            _testCts = null;
            try
            {
                cts?.Cancel();
            }
            finally
            {
                cts?.Dispose();
            }
            _stopwatch.Stop();
            _timer.Stop();

            bool shouldRestore = restoreAutoComparePlan && _autoCompareManagedPlan;
            var restoreProfile = _autoCompareRestoreProfile;
            _autoCompareActive = false;
            _autoCompareManagedPlan = false;
            _autoPhaseSwitchedToOn = false;
            _autoCompareRestoreProfile = null;
            UpdateAutoPhaseDisplay(0);

            if (shouldRestore)
            {
                if (restoreProfile != null)
                {
                    QueuePlanSwitch(() => PowerPlanService.Instance.SwitchToProfile(restoreProfile), lockToggleButton: false);
                }
                else if (PowerPlanService.Instance.IsCoolingModeActive)
                {
                    QueuePlanSwitch(() => PowerPlanService.Instance.SetCoolingMode(false), lockToggleButton: false);
                }
            }

            if (CmbStressLoadMode != null) CmbStressLoadMode.IsEnabled = true;
            if (ChkAutoCompare != null) ChkAutoCompare.IsEnabled = true;

            UpdateStartStopButtonStyle();
            DrawChart();
        }

        private void UpdateStartStopButtonStyle()
        {
            if (BtnStartStop == null)
            {
                return;
            }

            BtnStartStop.Content = LocalizationService.Get(_isRunning ? "Stress_Stop" : "Stress_Start");
            if (_isRunning && !ThemeService.IsHighContrast)
            {
                BtnStartStop.Background = CreateFrozenBrush("#C62828");
                BtnStartStop.Foreground = Brushes.White;
            }
            else
            {
                BtnStartStop.Background = ThemeService.GetBrush("AccentButtonBrush");
                BtnStartStop.Foreground = ThemeService.GetBrush("AccentButtonTextBrush");
            }
        }

        private void UpdateAutoPhaseDisplay(double elapsedSeconds)
        {
            if (TxtAutoPhaseStatus == null)
            {
                return;
            }

            if (!_isRunning || !_autoCompareActive)
            {
                TxtAutoPhaseStatus.Text = "";
                TxtAutoPhaseStatus.Visibility = Visibility.Collapsed;
                if (AutoCompareProgressGrid != null) AutoCompareProgressGrid.Visibility = Visibility.Collapsed;
                if (AutoProgressOffScale != null) AutoProgressOffScale.ScaleX = 0;
                if (AutoProgressOnScale != null) AutoProgressOnScale.ScaleX = 0;
                return;
            }

            if (AutoCompareProgressGrid != null) AutoCompareProgressGrid.Visibility = Visibility.Visible;
            double offProgress = Math.Clamp(elapsedSeconds / AutoCompareSwitchSeconds, 0.0, 1.0);
            double onSpan = Math.Max(1.0, AutoCompareTotalSeconds - AutoCompareSwitchSeconds);
            double onProgress = Math.Clamp((elapsedSeconds - AutoCompareSwitchSeconds) / onSpan, 0.0, 1.0);
            if (AutoProgressOffScale != null) AutoProgressOffScale.ScaleX = offProgress;
            if (AutoProgressOnScale != null) AutoProgressOnScale.ScaleX = onProgress;

            if (!_autoPhaseSwitchedToOn)
            {
                int remaining = Math.Max(0, (int)Math.Ceiling(AutoCompareSwitchSeconds - elapsedSeconds));
                TxtAutoPhaseStatus.Text = LocalizationService.Format("Stress_AutoPhaseOff", remaining);
            }
            else
            {
                int remaining = Math.Max(0, (int)Math.Ceiling(AutoCompareTotalSeconds - elapsedSeconds));
                TxtAutoPhaseStatus.Text = LocalizationService.Format("Stress_AutoPhaseOn", remaining);
            }
            TxtAutoPhaseStatus.Visibility = Visibility.Visible;
        }

        private void ShowNotice(string message, bool isDanger)
        {
            if (BdrStressNotice == null || TxtStressNotice == null)
            {
                return;
            }

            string brushKey = isDanger ? "DangerTextBrush" : "SuccessTextBrush";
            BdrStressNotice.BorderBrush = ThemeService.GetBrush(brushKey);
            TxtStressNotice.Foreground = ThemeService.GetBrush(brushKey);
            TxtStressNotice.Text = message;
            BdrStressNotice.Visibility = Visibility.Visible;
        }

        private void HideNotice()
        {
            if (BdrStressNotice != null)
            {
                BdrStressNotice.Visibility = Visibility.Collapsed;
            }
        }

        private void OnLanguageChanged()
        {
            LocalizationService.Instance.ApplyWindow(this);
            UpdateCoolingDisplay(PowerPlanService.Instance.IsCoolingModeActive);
            UpdateComparisonDisplay();
            UpdateStartStopButtonStyle();
            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            string unit = isFahrenheit ? "°F" : "°C";
            UpdatePeakTempDisplay(isFahrenheit, unit);
            TxtTestWatts.Text = _lastPowerWatts.HasValue && _lastPowerWatts.Value > 0
                ? LocalizationService.Format("Stress_PowerLabel", _lastPowerWatts.Value)
                : LocalizationService.Get("Stress_PowerNone");
            DrawChart();
        }

        private void Timer_Tick(object? sender, EventArgs e)
        {
            TxtElapsed.Text = _stopwatch.Elapsed.ToString(@"mm\:ss");
            if (_isRunning && _autoCompareActive)
            {
                double elapsed = _stopwatch.Elapsed.TotalSeconds;
                var (switchToOn, complete) = EvaluateAutoCompareStep(
                    _autoCompareActive,
                    elapsed,
                    _autoPhaseSwitchedToOn);
                if (complete)
                {
                    StopTest(restoreAutoComparePlan: true);
                    ShowNotice(LocalizationService.Get("Stress_AutoComplete"), isDanger: false);
                    return;
                }
                if (switchToOn)
                {
                    _autoPhaseSwitchedToOn = true;
                    QueuePlanSwitch(() => PowerPlanService.Instance.SetCoolingMode(true), lockToggleButton: false);
                }

                UpdateAutoPhaseDisplay(elapsed);
            }
        }

        internal static bool ShouldPauseWorker(int pauseWorkersCount, bool cancellationRequested)
        {
            return pauseWorkersCount > 0 && !cancellationRequested;
        }

        private void QueuePlanSwitch(Action switchAction, bool lockToggleButton)
        {
            if (lockToggleButton)
            {
                _pendingToggleSwitchCount++;
                if (BtnToggleCooling != null)
                {
                    BtnToggleCooling.IsEnabled = false;
                }
            }

            Task previousSwitch = _planSwitchChain;
            _planSwitchChain = RunPlanSwitchAsync(previousSwitch, switchAction, lockToggleButton);
        }

        private async Task RunPlanSwitchAsync(Task previousSwitch, Action switchAction, bool lockToggleButton)
        {
            try
            {
                try
                {
                    await previousSwitch.ConfigureAwait(false);
                }
                catch
                {
                    // Previous failure must not stall subsequent switches.
                }

                Interlocked.Increment(ref _pauseWorkersCount);
                try
                {
                    await Task.Run(switchAction).ConfigureAwait(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _pauseWorkersCount);
                }
            }
            catch
            {
                // Ignore transient OS plan switch errors so UI recovers cleanly.
            }
            finally
            {
                if (lockToggleButton && !Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
                {
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _pendingToggleSwitchCount = Math.Max(0, _pendingToggleSwitchCount - 1);
                        if (!_isClosing && _pendingToggleSwitchCount == 0 && BtnToggleCooling != null)
                        {
                            BtnToggleCooling.IsEnabled = true;
                        }
                    }));
                }
            }
        }

        private void BtnToggleCooling_Click(object sender, RoutedEventArgs e)
        {
            if (_pendingToggleSwitchCount > 0)
            {
                return;
            }

            if (_autoCompareActive)
            {
                _autoCompareActive = false;
                _autoCompareManagedPlan = false;
                _autoCompareRestoreProfile = null;
                UpdateAutoPhaseDisplay(0);
            }

            QueuePlanSwitch(() => PowerPlanService.Instance.ToggleCoolingMode(), lockToggleButton: true);
        }

        private void BtnCopySummary_Click(object sender, RoutedEventArgs e)
        {
            CopyStressSummary();
        }

        private void CopyStressSummary()
        {
            if (_recordedSamples.Count == 0)
            {
                return;
            }

            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            string unit = isFahrenheit ? "°F" : "°C";
            var cmp = ComputeCoolingComparison(_recordedSamples, isFahrenheit);
            string summary = FormatStressSummary(
                cmp,
                (int)_stopwatch.Elapsed.TotalSeconds,
                _peakCpuTempCelsius,
                _loadMode,
                _fpsReference,
                isFahrenheit,
                unit);

            try
            {
                Clipboard.SetText(summary);
                FlashCopyButtonLabel("System_Copied");
            }
            catch
            {
                FlashCopyButtonLabel("System_CopyFailed");
            }
        }

        private void FlashCopyButtonLabel(string resourceKey)
        {
            if (BtnCopySummary == null)
            {
                return;
            }

            _copyFeedbackTimer?.Stop();
            BtnCopySummary.Content = LocalizationService.Get(resourceKey);
            if (_copyFeedbackTimer == null)
            {
                _copyFeedbackTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(1600)
                };
                _copyFeedbackTimer.Tick += (_, _) =>
                {
                    _copyFeedbackTimer?.Stop();
                    if (!_isClosing && BtnCopySummary != null)
                    {
                        BtnCopySummary.Content = LocalizationService.Get("Stress_CopySummary");
                    }
                };
            }

            _copyFeedbackTimer.Start();
        }

        private void BtnExportCsv_Click(object sender, RoutedEventArgs e)
        {
            if (_recordedSamples.Count == 0)
            {
                MessageBox.Show(
                    LocalizationService.Get("Main_CsvNoSamples"),
                    LocalizationService.Get("Stress_Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var sfd = new SaveFileDialog
            {
                Filter = LocalizationService.Get("Common_CsvFilter"),
                FileName = $"CryoTray_StressTest_{DateTime.Now:yyyyMMdd_HHmmss}.csv"
            };

            if (sfd.ShowDialog(this) == true)
            {
                var exportCopy = new List<TelemetrySample>(_recordedSamples);
                TelemetryCsvService.ExportSamples(exportCopy, sfd.FileName);
                MessageBox.Show(
                    LocalizationService.Format("Main_CsvExportDone", exportCopy.Count, sfd.FileName),
                    LocalizationService.Get("Stress_Title"),
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
