using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using CryoTray.Models;
using CryoTray.Services;

namespace CryoTray.Views
{
    public partial class OverlayWindow : Window
    {
        private int _appliedOpacityPercent = -1;
        private bool _isClosing;
        private IDisposable? _telemetryLease;
        private readonly List<double> _cpuHist = new();
        private readonly List<double> _ramHist = new();
        private readonly List<double> _gpuHist = new();
        private double _peakCpu;
        private double _peakRam;
        private double _peakGpu;
        private const int HistMax = 24;

        // Live NET/SSD background sampler (never blocks UI thread)
        private long _lastNetRx;
        private long _lastNetTx;
        private DateTime _lastNetTime = DateTime.MinValue;
        private PerformanceCounter? _diskReadCounter;
        private PerformanceCounter? _diskWriteCounter;
        private bool _diskCountersInit;
        private int _ioSampleInFlight;
        private double _cachedNetRxBps;
        private double _cachedNetTxBps;
        private double _cachedDiskReadBps;
        private double _cachedDiskWriteBps;

        public OverlayWindow()
        {
            InitializeComponent();
            LocalizationService.Instance.ApplyWindow(this);
            Loaded += OverlayWindow_Loaded;
            Closing += OverlayWindow_Closing;
            Closed += OverlayWindow_Closed;
            SizeChanged += (_, _) => ApplyConfiguredPosition();
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
            ThemeService.ThemeChanged += OnThemeChanged;
        }

        private void OverlayWindow_Loaded(object sender, RoutedEventArgs e)
        {
            var s = SettingsService.Instance.Current;
            ApplyConfiguredPosition();
            ApplyClickThrough(s.OverlayClickThrough);

            _telemetryLease = TelemetryDemandTracker.Instance.Acquire(
                "overlay",
                TelemetryDemand.Overlay);
            HardwareMonitorService.Instance.TelemetryUpdated += OnTelemetryUpdated;
            SettingsService.Instance.SettingsChanged += OnSettingsChanged;
            UpdateTelemetry(HardwareMonitorService.Instance.CurrentSnapshot);
        }

        private void OverlayWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
        {
            _isClosing = true;
            SaveCustomPosition();
        }

        private void OverlayWindow_Closed(object? sender, EventArgs e)
        {
            HardwareMonitorService.Instance.TelemetryUpdated -= OnTelemetryUpdated;
            SettingsService.Instance.SettingsChanged -= OnSettingsChanged;
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            ThemeService.ThemeChanged -= OnThemeChanged;
            _telemetryLease?.Dispose();
            _telemetryLease = null;
            _diskReadCounter?.Dispose();
            _diskWriteCounter?.Dispose();
            _diskReadCounter = null;
            _diskWriteCounter = null;
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            if (SettingsService.Instance.Current.OverlayClickThrough) return;
            try
            {
                DragMove();
                var s = SettingsService.Instance.Current;
                s.OverlayPosition = "Custom";
                s.OverlayLeft = Left;
                s.OverlayTop = Top;
                SettingsService.Instance.Save();
            }
            catch { }
        }

        private void SaveCustomPosition()
        {
            var s = SettingsService.Instance.Current;
            if (string.Equals(s.OverlayPosition, "Custom", StringComparison.OrdinalIgnoreCase))
            {
                s.OverlayLeft = Left;
                s.OverlayTop = Top;
            }
        }

        private void ApplyConfiguredPosition()
        {
            var s = SettingsService.Instance.Current;
            string pos = string.IsNullOrWhiteSpace(s.OverlayPosition) ? "TopRight" : s.OverlayPosition;
            Rect wa = SystemParameters.WorkArea;
            double w = ActualWidth > 0 ? ActualWidth : (DesiredSize.Width > 0 ? DesiredSize.Width : 360);
            double h = ActualHeight > 0 ? ActualHeight : (DesiredSize.Height > 0 ? DesiredSize.Height : 280);
            const double margin = 14.0;

            if (string.Equals(pos, "Custom", StringComparison.OrdinalIgnoreCase) && s.OverlayLeft.HasValue && s.OverlayTop.HasValue)
            {
                double vLeft = SystemParameters.VirtualScreenLeft;
                double vTop = SystemParameters.VirtualScreenTop;
                double vRight = vLeft + SystemParameters.VirtualScreenWidth;
                double vBottom = vTop + SystemParameters.VirtualScreenHeight;
                Left = Math.Max(vLeft, Math.Min(s.OverlayLeft.Value, vRight - Math.Min(w, 80)));
                Top = Math.Max(vTop, Math.Min(s.OverlayTop.Value, vBottom - Math.Min(h, 40)));
                return;
            }

            switch (pos)
            {
                case "TopLeft":
                    Left = wa.Left + margin;
                    Top = wa.Top + margin;
                    break;
                case "TopCenter":
                    Left = wa.Left + (wa.Width - w) / 2.0;
                    Top = wa.Top + margin;
                    break;
                case "BottomLeft":
                    Left = wa.Left + margin;
                    Top = wa.Bottom - h - margin;
                    break;
                case "BottomCenter":
                    Left = wa.Left + (wa.Width - w) / 2.0;
                    Top = wa.Bottom - h - margin;
                    break;
                case "BottomRight":
                    Left = wa.Right - w - margin;
                    Top = wa.Bottom - h - margin;
                    break;
                default: // TopRight
                    Left = wa.Right - w - margin;
                    Top = wa.Top + margin;
                    break;
            }
        }

        internal void ApplyClickThrough(bool enabled)
        {
            try
            {
                var hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;
                int exStyle = NativeMethods.GetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE);
                if (enabled) exStyle |= NativeMethods.WS_EX_TRANSPARENT;
                else exStyle &= ~NativeMethods.WS_EX_TRANSPARENT;
                NativeMethods.SetWindowLong(hwnd, NativeMethods.GWL_EXSTYLE, exStyle);
            }
            catch { }
        }

        public void UpdateTelemetry(HardwareSnapshot snapshot)
        {
            if (_isClosing || snapshot == null) return;
            var s = SettingsService.Instance.Current;
            bool isFahrenheit = s.TemperatureUnit == "Fahrenheit";
            string unit = isFahrenheit ? "°F" : "°C";

            ApplyStyleAndVisibility(s);

            double cpuLoad = double.IsFinite(snapshot.CpuLoad) ? Math.Clamp(snapshot.CpuLoad, 0, 100) : 0;
            double ramPct = double.IsFinite(snapshot.RamUsagePercent) ? Math.Clamp(snapshot.RamUsagePercent, 0, 100) : 0;
            double gpuLoad = double.IsFinite(snapshot.GpuLoad) ? Math.Clamp(snapshot.GpuLoad, 0, 100) : 0;
            double cpuTemp = double.IsFinite(snapshot.CpuTemp) && snapshot.CpuTemp > 0
                ? (isFahrenheit ? snapshot.CpuTemp * 9 / 5 + 32 : snapshot.CpuTemp) : double.NaN;
            double gpuTemp = double.IsFinite(snapshot.GpuTemp) && snapshot.GpuTemp > 0
                ? (isFahrenheit ? snapshot.GpuTemp * 9 / 5 + 32 : snapshot.GpuTemp) : double.NaN;

            if (cpuLoad > _peakCpu) _peakCpu = cpuLoad;
            if (ramPct > _peakRam) _peakRam = ramPct;
            if (gpuLoad > _peakGpu) _peakGpu = gpuLoad;

            PushHist(_cpuHist, cpuLoad);
            PushHist(_ramHist, ramPct);
            PushHist(_gpuHist, gpuLoad);

            var bn = BottleneckDetector.Classify(snapshot);
            bool warnOn = s.OverlayShowBottleneckAlert && bn.IsWarning;
            string pillText = warnOn ? LocalizationService.Get(bn.LocalizationKey) : "OK";
            Color pillCol = warnOn ? Color.FromRgb(0xF8, 0x71, 0x71) : Color.FromRgb(0x34, 0xD3, 0x99);
            var pillBrush = FrozenColorBrush(pillCol);
            var pillBg = FrozenColorBrush(Color.FromArgb(0x24, pillCol.R, pillCol.G, pillCol.B));

            // Compact Bar
            string ct = double.IsFinite(cpuTemp) ? $"{Math.Round(cpuTemp)}{unit}" : $"--{unit}";
            string gt = double.IsFinite(gpuTemp) ? $"{Math.Round(gpuTemp)}{unit}" : $"--{unit}";
            TxtCmpCpu.Text = $"{Math.Round(cpuLoad)}% {ct}";
            TxtCmpRam.Text = $"{Math.Round(ramPct)}%";
            TxtCmpGpu.Text = $"{Math.Round(gpuLoad)}% {gt}";
            if (snapshot.GpuVramSharedUsedMb.HasValue && snapshot.GpuVramSharedUsedMb.Value >= 1536.0)
            {
                double cmpShMb = snapshot.GpuVramSharedUsedMb.Value;
                TxtCmpShared.Text = $"+{cmpShMb / 1024.0:0.0}G";
                TxtCmpShared.Foreground = FrozenColorBrush(cmpShMb >= 2560.0
                    ? Color.FromRgb(0xF8, 0x71, 0x71)
                    : Color.FromRgb(0xFB, 0xBF, 0x24));
                TxtCmpShared.Visibility = Visibility.Visible;
            }
            else
            {
                TxtCmpShared.Text = "";
                TxtCmpShared.Visibility = Visibility.Collapsed;
            }
            bool trimStorm = StandbyPurgeService.Instance.IsTrimStormActive;
            double availMb = double.IsFinite(snapshot.RamTotalGb) && double.IsFinite(snapshot.RamUsedGb)
                ? Math.Max(0.0, (snapshot.RamTotalGb - snapshot.RamUsedGb) * 1024.0)
                : double.NaN;
            if (trimStorm)
            {
                TxtCmpRamAlert.Text = "TRIM!";
                TxtCmpRamAlert.Foreground = FrozenColorBrush(Color.FromRgb(0xF8, 0x71, 0x71));
                TxtCmpRamAlert.Visibility = Visibility.Visible;
            }
            else if (double.IsFinite(availMb) && availMb < 1536.0)
            {
                TxtCmpRamAlert.Text = $"AVAIL {availMb / 1024.0:0.0}G";
                TxtCmpRamAlert.Foreground = FrozenColorBrush(availMb < 1024.0
                    ? Color.FromRgb(0xF8, 0x71, 0x71)
                    : Color.FromRgb(0xFB, 0xBF, 0x24));
                TxtCmpRamAlert.Visibility = Visibility.Visible;
            }
            else
            {
                TxtCmpRamAlert.Text = "";
                TxtCmpRamAlert.Visibility = Visibility.Collapsed;
            }
            if (MemoryTelemetryService.TryReadBreakdown(out var memBd) && memBd.CommitLimitBytes > 0)
            {
                double commitPct = (memBd.CommittedBytes / (double)memBd.CommitLimitBytes) * 100.0;
                if (commitPct >= 85.0)
                {
                    TxtCmpCommit.Text = $"PF {Math.Round(commitPct)}%";
                    TxtCmpCommit.Foreground = FrozenColorBrush(commitPct >= 92.0
                        ? Color.FromRgb(0xF8, 0x71, 0x71)
                        : Color.FromRgb(0xFB, 0xBF, 0x24));
                    TxtCmpCommit.Visibility = Visibility.Visible;
                }
                else
                {
                    TxtCmpCommit.Text = "";
                    TxtCmpCommit.Visibility = Visibility.Collapsed;
                }
            }
            else
            {
                TxtCmpCommit.Text = "";
                TxtCmpCommit.Visibility = Visibility.Collapsed;
            }
            TxtCmpPill.Text = pillText;
            TxtCmpPill.Foreground = pillBrush;
            BdrCmpPill.BorderBrush = pillBrush;
            BdrCmpPill.Background = pillBg;
            BdrCmpPill.Visibility = s.OverlayShowBottleneckAlert ? Visibility.Visible : Visibility.Collapsed;

            // Detailed Pro
            var cpuCol = UsageColor(cpuLoad, Color.FromRgb(0x34, 0xD3, 0x99));
            var ramCol = UsageColor(ramPct, Color.FromRgb(0x38, 0xBD, 0xF8));
            var gpuCol = UsageColor(gpuLoad, Color.FromRgb(0xA7, 0x8B, 0xFA));

            SetGauge(ArcDetCpu, PeakDetCpu, TxtDetCpuPct, TxtDetCpuName, cpuLoad, _peakCpu, cpuCol);
            SetGauge(ArcDetRam, PeakDetRam, TxtDetRamPct, TxtDetRamName, ramPct, _peakRam, ramCol);
            SetGauge(ArcDetGpu, PeakDetGpu, TxtDetGpuPct, TxtDetGpuName, gpuLoad, _peakGpu, gpuCol);

            string cGhz = double.IsFinite(snapshot.CpuGhz) && snapshot.CpuGhz > 0 ? $"{snapshot.CpuGhz:0.00}G" : "--G";
            string cW = s.OverlayShowCpuPower && snapshot.CpuPackageWatts.HasValue ? $" · {snapshot.CpuPackageWatts.Value}W" : "";
            TxtDetCpuSub.Text = $"{cGhz} · {ct}{cW}";
            TxtDetRamSub.Text = double.IsFinite(snapshot.RamUsedGb) && double.IsFinite(snapshot.RamTotalGb)
                ? $"{snapshot.RamUsedGb:0.0}/{Math.Round(snapshot.RamTotalGb)}G" : "--G";
            TxtDetGpuSub.Text = gt;

            TxtDetSpCpu.Text = $"{Math.Round(cpuLoad)}";
            TxtDetSpRam.Text = $"{Math.Round(ramPct)}";
            TxtDetSpGpu.Text = $"{Math.Round(gpuLoad)}";

            DrawSparkline(CnvSparkCpu, _cpuHist, cpuCol);
            DrawSparkline(CnvSparkRam, _ramHist, ramCol);
            DrawSparkline(CnvSparkGpu, _gpuHist, gpuCol);

            // VRAM + Shared Spillover
            if (snapshot.GpuVramUsedMb.HasValue && snapshot.GpuVramTotalMb.HasValue && snapshot.GpuVramTotalMb.Value > 0)
            {
                double u = snapshot.GpuVramUsedMb.Value;
                double tot = snapshot.GpuVramTotalMb.Value;
                TxtDetVram.Text = $"{Math.Round(u)}/{Math.Round(tot)} ({Math.Round(u * 100.0 / tot)}%)";
            }
            else
            {
                TxtDetVram.Text = "--";
            }
            if (snapshot.GpuVramSharedUsedMb.HasValue && snapshot.GpuVramSharedUsedMb.Value >= 64)
            {
                double shMb = snapshot.GpuVramSharedUsedMb.Value;
                TxtDetShared.Text = shMb >= 1024.0
                    ? $"+{shMb / 1024.0:0.0}G"
                    : $"+{Math.Round(shMb)}M";
                Color shCol = shMb >= 2560.0
                    ? Color.FromRgb(0xF8, 0x71, 0x71)
                    : shMb >= 1536.0
                        ? Color.FromRgb(0xFB, 0xBF, 0x24)
                        : Color.FromRgb(0x94, 0xA3, 0xB8);
                TxtDetShared.Foreground = FrozenColorBrush(shCol);
            }
            else
            {
                TxtDetShared.Text = "";
            }

            string gw = snapshot.GpuPowerWatts.HasValue ? $"{snapshot.GpuPowerWatts.Value}W" : "--W";
            string gclk = snapshot.GpuCoreClockMhz.HasValue ? $"{Math.Round(snapshot.GpuCoreClockMhz.Value)}MHz" : "--MHz";
            string gfan = snapshot.GpuFanRpm.HasValue ? $" | {snapshot.GpuFanRpm.Value} RPM" : "";
            TxtDetGpuMeta.Text = $"{gw} | {gclk}{gfan}";

            if (snapshot.Memory != null)
            {
                double pgGb = snapshot.Memory.PagefileUsedBytes / (1024.0 * 1024.0 * 1024.0);
                double cp = double.IsFinite(snapshot.Memory.CommitPercent) ? snapshot.Memory.CommitPercent : 0;
                TxtDetPage.Text = $"{pgGb:0.0} GB ({Math.Round(cp)}%)";
            }
            else
            {
                TxtDetPage.Text = "--";
            }

            TxtDetGpuModel.Text = string.IsNullOrWhiteSpace(snapshot.GpuName)
                ? "GPU"
                : snapshot.GpuName.Replace("NVIDIA GeForce ", "");

            // Live NET/SSD throughput (cached — sampled off UI thread so opening never freezes)
            if (s.OverlayShowNet || s.OverlayShowSsd)
            {
                ScheduleIoSample(s.OverlayShowNet, s.OverlayShowSsd);
            }
            if (s.OverlayShowNet)
            {
                TxtDetNetDn.Text = $"DN {FormatRate(System.Threading.Volatile.Read(ref _cachedNetRxBps))}";
                TxtDetNetUp.Text = $"UP {FormatRate(System.Threading.Volatile.Read(ref _cachedNetTxBps))}";
            }

            // Live SSD throughput + free space
            if (s.OverlayShowSsd)
            {
                TxtDetSsdIo.Text = $"R {FormatRate(System.Threading.Volatile.Read(ref _cachedDiskReadBps))} | W {FormatRate(System.Threading.Volatile.Read(ref _cachedDiskWriteBps))}";
                var sb = new StringBuilder();
                foreach (var d in snapshot.StorageDrives)
                {
                    if (double.IsFinite(d.FreeSpaceGb) && !string.IsNullOrWhiteSpace(d.DriveLetters))
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append($"{d.DriveLetters.Trim()}:{Math.Round(d.FreeSpaceGb)}G");
                    }
                    if (sb.Length > 18) break;
                }
                TxtDetDisks.Text = sb.ToString();
            }

            // Live CryoTray freed RAM + Trim Guard status
            if (s.OverlayShowFreed)
            {
                var purgeSvc = StandbyPurgeService.Instance;
                var trimStatus = purgeSvc.GetBackgroundTrimStatus();
                if (trimStatus.Paused)
                {
                    TxtDetFreed.Text = "Trim: Paused";
                }
                else if (trimStatus.AutopilotActive)
                {
                    int backoff = purgeSvc.CurrentInGameBackoffSeconds;
                    long skipped = purgeSvc.SessionSkippedLowYieldTrims;
                    if (backoff > 90 || skipped > 0)
                    {
                        TxtDetFreed.Text = $"Trim: Backoff {backoff}s · {skipped} skip";
                    }
                    else
                    {
                        TxtDetFreed.Text = $"Trim: Active · {backoff}s";
                    }
                }
                else
                {
                    ulong freed = purgeSvc.TotalAutoPurgeFreedBytes;
                    TxtDetFreed.Text = freed > 0
                        ? $"CryoTray: +{FormatBytes(freed)} freed"
                        : "CryoTray: monitoring";
                }
            }

            TxtDetPill.Text = pillText;
            TxtDetPill.Foreground = pillBrush;
            BdrDetPill.BorderBrush = pillBrush;
            BdrDetPill.Background = pillBg;
            BdrDetPill.Visibility = s.OverlayShowBottleneckAlert ? Visibility.Visible : Visibility.Collapsed;

            if (s.OverlayShowCores)
            {
                DrawCoreBars(CnvDetCores, snapshot);
            }
        }

        private void ScheduleIoSample(bool wantNet, bool wantSsd)
        {
            if (_isClosing || System.Threading.Interlocked.CompareExchange(ref _ioSampleInFlight, 1, 0) != 0)
            {
                return;
            }

            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try
                {
                    if (_isClosing) return;
                    if (wantNet)
                    {
                        var (rx, tx) = ReadNetThroughput();
                        System.Threading.Volatile.Write(ref _cachedNetRxBps, rx);
                        System.Threading.Volatile.Write(ref _cachedNetTxBps, tx);
                    }
                    if (wantSsd && !_isClosing)
                    {
                        var (r, w) = ReadDiskThroughput();
                        System.Threading.Volatile.Write(ref _cachedDiskReadBps, r);
                        System.Threading.Volatile.Write(ref _cachedDiskWriteBps, w);
                    }
                }
                catch { }
                finally
                {
                    System.Threading.Volatile.Write(ref _ioSampleInFlight, 0);
                }
            });
        }

        private (double rxBps, double txBps) ReadNetThroughput()
        {
            try
            {
                long rx = 0, tx = 0;
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                        ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
                        continue;
                    var stats = ni.GetIPv4Statistics();
                    rx += stats.BytesReceived;
                    tx += stats.BytesSent;
                }
                var now = DateTime.UtcNow;
                double dt = (now - _lastNetTime).TotalSeconds;
                double rxRate = (_lastNetTime != DateTime.MinValue && dt > 0.2) ? Math.Max(0, (rx - _lastNetRx) / dt) : 0;
                double txRate = (_lastNetTime != DateTime.MinValue && dt > 0.2) ? Math.Max(0, (tx - _lastNetTx) / dt) : 0;
                _lastNetRx = rx;
                _lastNetTx = tx;
                _lastNetTime = now;
                return (rxRate, txRate);
            }
            catch
            {
                return (0, 0);
            }
        }

        private (double rBps, double wBps) ReadDiskThroughput()
        {
            try
            {
                if (!_diskCountersInit)
                {
                    _diskCountersInit = true;
                    _diskReadCounter = new PerformanceCounter("PhysicalDisk", "Disk Read Bytes/sec", "_Total");
                    _diskWriteCounter = new PerformanceCounter("PhysicalDisk", "Disk Write Bytes/sec", "_Total");
                    _ = _diskReadCounter.NextValue();
                    _ = _diskWriteCounter.NextValue();
                    return (0, 0);
                }
                double r = _diskReadCounter?.NextValue() ?? 0;
                double w = _diskWriteCounter?.NextValue() ?? 0;
                return (Math.Max(0, r), Math.Max(0, w));
            }
            catch
            {
                return (0, 0);
            }
        }

        private static string FormatRate(double bps)
        {
            if (bps >= 1024 * 1024) return $"{bps / (1024 * 1024):0.0} MB/s";
            return $"{bps / 1024.0:0} KB/s";
        }

        private static string FormatBytes(ulong bytes)
        {
            if (bytes >= 1024UL * 1024UL * 1024UL) return $"{bytes / (1024.0 * 1024.0 * 1024.0):0.00} GB";
            return $"{bytes / (1024.0 * 1024.0):0} MB";
        }

        private void ApplyStyleAndVisibility(AppSettings settings)
        {
            bool isCompact = string.Equals(settings.OverlayStyle, "Compact", StringComparison.OrdinalIgnoreCase);
            CompactOverlayView.Visibility = isCompact ? Visibility.Visible : Visibility.Collapsed;
            DetailedOverlayView.Visibility = isCompact ? Visibility.Collapsed : Visibility.Visible;

            OverlaySurface.CornerRadius = isCompact ? new CornerRadius(16) : new CornerRadius(10);
            OverlaySurface.Padding = isCompact ? new Thickness(12, 6, 12, 6) : new Thickness(10, 8, 10, 8);

            RowDetVram.Visibility = settings.OverlayShowVram ? Visibility.Visible : Visibility.Collapsed;
            RowDetPage.Visibility = settings.OverlayShowPagefile ? Visibility.Visible : Visibility.Collapsed;
            RowDetNet.Visibility = settings.OverlayShowNet ? Visibility.Visible : Visibility.Collapsed;
            RowDetSsd.Visibility = settings.OverlayShowSsd ? Visibility.Visible : Visibility.Collapsed;
            TxtDetFreed.Visibility = settings.OverlayShowFreed ? Visibility.Visible : Visibility.Collapsed;
            RowDetFooter.Visibility = (settings.OverlayShowFreed || settings.OverlayShowBottleneckAlert) ? Visibility.Visible : Visibility.Collapsed;
            BdrDetCores.Visibility = settings.OverlayShowCores ? Visibility.Visible : Visibility.Collapsed;

            ApplySurfaceOpacity(settings);
        }

        private void ApplySurfaceOpacity(AppSettings settings)
        {
            int percent = Math.Clamp(settings.OverlayOpacityPercent, 0, 100);
            _appliedOpacityPercent = percent;
            byte alpha = (byte)Math.Round(percent * 255.0 / 100.0);
            Color baseColor = ThemeService.GetColor("OverlayBackgroundBrush");
            OverlaySurface.Background = FrozenColorBrush(Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B));

            bool showBorder = settings.ShowAppBorder && settings.OverlayShowBorder && percent > 0;
            if (showBorder)
            {
                OverlaySurface.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "WindowFrameBorderBrush");
                OverlaySurface.BorderThickness = new Thickness(1);
            }
            else
            {
                OverlaySurface.BorderBrush = Brushes.Transparent;
                OverlaySurface.BorderThickness = new Thickness(0);
            }

            byte cardAlpha = (byte)Math.Round(percent * 0.88 * 2.55);
            var innerBg = percent == 0 ? Brushes.Transparent : FrozenColorBrush(Color.FromArgb(cardAlpha, 0x1A, 0x1E, 0x26));
            var innerBorder = percent == 0 ? Brushes.Transparent : FrozenColorBrush(Color.FromArgb(0x28, 0xFF, 0xFF, 0xFF));
            foreach (var c in new[] { DetCardGauges, DetSparkCpuCard, DetSparkRamCard, DetSparkGpuCard, DetCardDetails })
            {
                if (c != null)
                {
                    c.Background = innerBg;
                    c.BorderBrush = innerBorder;
                }
            }
        }

        private static void PushHist(List<double> list, double val)
        {
            list.Add(val);
            if (list.Count > HistMax) list.RemoveAt(0);
        }

        private static Color UsageColor(double pct, Color normal)
        {
            if (pct >= 85) return Color.FromRgb(0xF8, 0x71, 0x71);
            if (pct >= 60) return Color.FromRgb(0xFB, 0xBF, 0x24);
            return normal;
        }

        private static SolidColorBrush FrozenColorBrush(Color col)
        {
            var b = new SolidColorBrush(col);
            b.Freeze();
            return b;
        }

        private static void SetGauge(System.Windows.Shapes.Path arc, Line peakTick, TextBlock pctTxt, TextBlock nameTxt, double pct, double peak, Color col)
        {
            var br = FrozenColorBrush(col);
            arc.Stroke = br;
            nameTxt.Foreground = br;
            pctTxt.Text = $"{Math.Round(pct)}%";

            const double cx = 44.0, cy = 44.0, r = 34.0;
            double clamped = Math.Clamp(pct, 1.0, 100.0);
            double endAng = Math.PI + (clamped / 100.0) * Math.PI;
            arc.Data = Geometry.Parse($"M 10,44 A 34,34 0 0 1 {cx + Math.Cos(endAng) * r:0.0},{cy + Math.Sin(endAng) * r:0.0}");

            double pAng = Math.PI + (Math.Clamp(peak, 0, 100) / 100.0) * Math.PI;
            peakTick.X1 = cx + Math.Cos(pAng) * 29;
            peakTick.Y1 = cy + Math.Sin(pAng) * 29;
            peakTick.X2 = cx + Math.Cos(pAng) * 39;
            peakTick.Y2 = cy + Math.Sin(pAng) * 39;
        }

        private static void DrawSparkline(Canvas canvas, List<double> data, Color col)
        {
            canvas.Children.Clear();
            if (data.Count < 2) return;
            double w = canvas.ActualWidth > 20 ? canvas.ActualWidth : 94;
            double h = canvas.ActualHeight > 8 ? canvas.ActualHeight : 22;
            double step = w / (data.Count - 1);

            var linePts = new PointCollection(data.Count);
            var areaPts = new PointCollection(data.Count + 2) { new Point(0, h) };
            for (int i = 0; i < data.Count; i++)
            {
                var pt = new Point(i * step, h - 2 - (Math.Clamp(data[i], 0, 100) / 100.0) * (h - 4));
                linePts.Add(pt);
                areaPts.Add(pt);
            }
            areaPts.Add(new Point(w, h));

            canvas.Children.Add(new Polygon { Points = areaPts, Fill = FrozenColorBrush(Color.FromArgb(0x36, col.R, col.G, col.B)) });
            canvas.Children.Add(new Polyline { Points = linePts, Stroke = FrozenColorBrush(col), StrokeThickness = 1.6, StrokeLineJoin = PenLineJoin.Round });
        }

        private static void DrawCoreBars(Canvas canvas, HardwareSnapshot snapshot)
        {
            canvas.Children.Clear();
            int n = snapshot.CpuCoresTelemetry.Count;
            if (n == 0) return;
            int bars = Math.Min(16, n);
            double w = canvas.ActualWidth > 40 ? canvas.ActualWidth : 308;
            double h = canvas.ActualHeight > 8 ? canvas.ActualHeight : 18;
            double gap = 3.0;
            double bw = (w - gap * (bars - 1)) / bars;

            for (int i = 0; i < bars; i++)
            {
                double x = i * (bw + gap);
                double temp = snapshot.CpuCoresTelemetry[i].Temperature;
                double norm = double.IsFinite(temp) ? Math.Clamp((temp - 25.0) / 65.0, 0.12, 1.0) : 0.15;
                Color col = norm >= 0.8 ? Color.FromRgb(0xF8, 0x71, 0x71)
                    : norm >= 0.55 ? Color.FromRgb(0xFB, 0xBF, 0x24)
                    : Color.FromRgb(0x34, 0xD3, 0x99);

                var track = new Rectangle { Width = bw, Height = h, RadiusX = 2, RadiusY = 2, Fill = FrozenColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)) };
                Canvas.SetLeft(track, x);
                canvas.Children.Add(track);

                double fh = Math.Max(3, norm * h);
                var fill = new Rectangle { Width = bw, Height = fh, RadiusX = 2, RadiusY = 2, Fill = FrozenColorBrush(col) };
                Canvas.SetLeft(fill, x);
                Canvas.SetTop(fill, h - fh);
                canvas.Children.Add(fill);
            }
        }

        private void OnTelemetryUpdated(HardwareSnapshot snapshot)
        {
            if (_isClosing || Dispatcher.HasShutdownStarted) return;
            Dispatcher.BeginInvoke(new Action(() => UpdateTelemetry(snapshot)));
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsLoaded) return;
                ApplySurfaceOpacity(SettingsService.Instance.Current);
            }));
        }

        private void OnSettingsChanged()
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsLoaded) return;
                var s = SettingsService.Instance.Current;
                ApplyClickThrough(s.OverlayClickThrough);
                ApplyStyleAndVisibility(s);
                ApplyConfiguredPosition();
                UpdateTelemetry(HardwareMonitorService.Instance.CurrentSnapshot);
            }));
        }

        private void OnLanguageChanged()
        {
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!IsLoaded) return;
                LocalizationService.Instance.ApplyWindow(this);
                UpdateTelemetry(HardwareMonitorService.Instance.CurrentSnapshot);
            }));
        }
    }
}
