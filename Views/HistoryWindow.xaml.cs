using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using CryoTray.Models;
using CryoTray.Services;
using Microsoft.Win32;

namespace CryoTray.Views
{
    public partial class HistoryWindow : Window
    {
        private HistoryReport? _report;
        private bool _isLoading;
        private bool _isClosed;

        public HistoryWindow()
        {
            InitializeComponent();
            TextScaleService.Attach(this);
            LocalizationService.Instance.ApplyWindow(this);
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
            ThemeService.ThemeChanged += OnThemeChanged;
            Loaded += HistoryWindow_Loaded;
            Closed += HistoryWindow_Closed;
        }

        private int SelectedDays =>
            CmbRange.SelectedItem is ComboBoxItem { Tag: string tag } &&
            int.TryParse(tag, out int days)
                ? days
                : 1;

        private async void HistoryWindow_Loaded(object sender, RoutedEventArgs e)
        {
            await LoadReportAsync();
        }

        private void HistoryWindow_Closed(object? sender, EventArgs e)
        {
            _isClosed = true;
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            ThemeService.ThemeChanged -= OnThemeChanged;
            Loaded -= HistoryWindow_Loaded;
            Closed -= HistoryWindow_Closed;
            SummaryPanel.Children.Clear();
            DailyPanel.Children.Clear();
            CoolingImpactCanvas.Children.Clear();
            _report = null;
            Content = null;
            DataContext = null;
            MemoryTrimService.Instance.ScheduleTrim();
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }
        }

        private void OnLanguageChanged()
        {
            LocalizationService.Instance.ApplyWindow(this);
            RenderReport();
        }

        private void OnThemeChanged(object? sender, EventArgs e)
        {
            if (!_isClosed)
            {
                RenderReport();
            }
        }

        private async void CmbRange_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!IsLoaded || _isClosed)
            {
                return;
            }

            await LoadReportAsync();
        }

        private async Task LoadReportAsync()
        {
            if (_isLoading || _isClosed)
            {
                return;
            }

            _isLoading = true;
            BtnRefresh.IsEnabled = false;
            TxtStatus.Text = LocalizationService.Get("History_Loading");
            try
            {
                int days = SelectedDays;
                HistoryReport report = await Task.Run(() => HistoryService.Instance.BuildReport(days));
                if (_isClosed)
                {
                    return;
                }

                _report = report;
                RenderReport();
                TxtStatus.Text = "";
            }
            catch (Exception ex)
            {
                if (!_isClosed)
                {
                    TxtStatus.Text = LocalizationService.Get("History_LoadFailed");
                    TxtStatus.ToolTip = ex.Message;
                }
            }
            finally
            {
                _isLoading = false;
                if (!_isClosed)
                {
                    BtnRefresh.IsEnabled = true;
                }
            }
        }

        private void RenderReport()
        {
            if (_report == null || _isClosed)
            {
                return;
            }

            HistorySummary summary = _report.Summary;
            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            SummaryPanel.Children.Clear();
            AddRow(
                SummaryPanel,
                LocalizationService.Get("History_Cpu"),
                string.Format(
                    CultureInfo.InvariantCulture,
                    LocalizationService.Get("History_AvgPeak"),
                    FormatTemp(summary.CpuAverage, summary.CpuPeak > 0, isFahrenheit),
                    FormatTemp(summary.CpuPeak, summary.CpuPeak > 0, isFahrenheit)));
            AddRow(
                SummaryPanel,
                LocalizationService.Get("History_Gpu"),
                string.Format(
                    CultureInfo.InvariantCulture,
                    LocalizationService.Get("History_AvgPeak"),
                    FormatTemp(summary.GpuAverage, summary.GpuPeak > 0, isFahrenheit),
                    FormatTemp(summary.GpuPeak, summary.GpuPeak > 0, isFahrenheit)));
            AddRow(
                SummaryPanel,
                LocalizationService.Get("History_CoolingTime"),
                FormatDuration(summary.CoolingTime));
            AddRow(
                SummaryPanel,
                LocalizationService.Get("History_Energy"),
                FormatEnergy(summary.EnergyWh));
            AddRow(
                SummaryPanel,
                LocalizationService.Get("History_Alerts"),
                summary.AlertCount.ToString(CultureInfo.CurrentCulture));
            AddRow(
                SummaryPanel,
                LocalizationService.Get("History_Throttling"),
                LocalizationService.Format(
                    "History_ThrottlingValue",
                    FormatDuration(summary.ThrottleTime),
                    summary.ThrottlePeriods));
            TxtEmpty.Visibility = _report.Days.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            DailyPanel.Children.Clear();
            int index = 0;
            foreach (HistoryDailySummary day in _report.Days)
            {
                string date = day.DateLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                string text = LocalizationService.Format(
                    "History_DailyLine",
                    date,
                    FormatTemp(day.CpuAverage, day.CpuPeak > 0, isFahrenheit),
                    FormatTemp(day.CpuPeak, day.CpuPeak > 0, isFahrenheit),
                    FormatTemp(day.GpuAverage, day.GpuPeak > 0, isFahrenheit),
                    FormatTemp(day.GpuPeak, day.GpuPeak > 0, isFahrenheit),
                    FormatDuration(day.CoolingTime),
                    FormatEnergy(day.EnergyWh),
                    day.AlertCount,
                    FormatDuration(day.ThrottleTime));
                AddRow(DailyPanel, date, text, alternate: index % 2 == 1);
                index++;
            }

            RenderScorecard(isFahrenheit);
            RenderCoolingImpactGraph(isFahrenheit);
        }

        private void RenderScorecard(bool isFahrenheit)
        {
            var sessions = GameSessionHistoryService.Instance.GetRecentSessions();
            if (sessions.Count == 0)
            {
                ScorecardBorder.Visibility = Visibility.Collapsed;
                return;
            }

            GameSessionRecord latest = sessions[0];
            TxtScorecardTitle.Text = latest.GameName;
            TxtScorecardSub.Text = LocalizationService.Format(
                "History_ScorecardSub",
                latest.DurationMinutes.ToString("0.0", CultureInfo.InvariantCulture),
                latest.CleanupCount,
                latest.EndedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            TxtScoreRamFreed.Text = MemoryTelemetryService.FormatBytes(latest.RamFreedBytes);
            TxtScoreMinFree.Text = latest.MinFreeRamBytes > 0
                ? MemoryTelemetryService.FormatBytes(latest.MinFreeRamBytes)
                : "—";
            TxtScoreCpu.Text = latest.MaxCpuTempC > 0
                ? $"{FormatTemp(latest.AvgCpuTempC, true, isFahrenheit)} / {FormatTemp(latest.MaxCpuTempC, true, isFahrenheit)}"
                : "—";
            TxtScoreGpu.Text = latest.MaxGpuTempC > 0
                ? $"{FormatTemp(latest.AvgGpuTempC, true, isFahrenheit)} / {FormatTemp(latest.MaxGpuTempC, true, isFahrenheit)}"
                : "—";
            ScorecardBorder.Visibility = Visibility.Visible;
        }

        private void RenderCoolingImpactGraph(bool isFahrenheit)
        {
            CoolingImpactCanvas.Children.Clear();
            if (_report == null || _report.Days.Count == 0)
            {
                CoolingImpactBorder.Visibility = Visibility.Collapsed;
                return;
            }

            var days = _report.Days;
            double width = CoolingImpactCanvas.ActualWidth > 40 ? CoolingImpactCanvas.ActualWidth : 540;
            double height = CoolingImpactCanvas.Height > 0 ? CoolingImpactCanvas.Height : 96;

            double minTemp = double.MaxValue;
            double maxTemp = double.MinValue;
            double coolingSum = 0; int coolingCount = 0;
            double normalSum = 0; int normalCount = 0;

            foreach (var day in days)
            {
                if (day.CpuAverage <= 0) continue;
                minTemp = Math.Min(minTemp, day.CpuAverage);
                maxTemp = Math.Max(maxTemp, day.CpuPeak > day.CpuAverage ? day.CpuPeak : day.CpuAverage);
                if (day.CoolingTime > TimeSpan.Zero)
                {
                    coolingSum += day.CpuAverage;
                    coolingCount++;
                }
                else
                {
                    normalSum += day.CpuAverage;
                    normalCount++;
                }
            }

            if (coolingCount == 0 && normalCount == 0)
            {
                CoolingImpactBorder.Visibility = Visibility.Collapsed;
                return;
            }

            double range = Math.Max(10.0, maxTemp - minTemp + 8.0);
            double padBottom = 14.0;
            double plotH = height - padBottom - 8.0;
            double stepX = width / Math.Max(1, days.Count);
            double barW = Math.Max(10.0, Math.Min(34.0, stepX * 0.55));

            var coolBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
            var normBrush = new SolidColorBrush(Color.FromRgb(0xF5, 0x9E, 0x0B));
            coolBrush.Freeze();
            normBrush.Freeze();

            for (int i = 0; i < days.Count; i++)
            {
                var day = days[i];
                if (day.CpuAverage <= 0) continue;

                double normVal = Math.Clamp((day.CpuAverage - (minTemp - 4.0)) / range, 0.1, 1.0);
                double barH = Math.Max(6.0, normVal * plotH);
                double x = i * stepX + (stepX - barW) / 2.0;
                double y = plotH - barH + 4.0;

                var rect = new Rectangle
                {
                    Width = barW,
                    Height = barH,
                    RadiusX = 3,
                    RadiusY = 3,
                    Fill = day.CoolingTime > TimeSpan.Zero ? coolBrush : normBrush
                };
                Canvas.SetLeft(rect, x);
                Canvas.SetTop(rect, y);
                CoolingImpactCanvas.Children.Add(rect);

                var label = new TextBlock
                {
                    Text = FormatTemp(day.CpuAverage, true, isFahrenheit).Replace(" ", ""),
                    FontSize = 9,
                    Foreground = ThemeService.GetBrush("TextSecondaryBrush")
                };
                Canvas.SetLeft(label, x);
                Canvas.SetTop(label, height - 13);
                CoolingImpactCanvas.Children.Add(label);
            }

            if (coolingCount > 0 && normalCount > 0)
            {
                double delta = (coolingSum / coolingCount) - (normalSum / normalCount);
                string deltaText = delta <= 0 ? delta.ToString("0.0", CultureInfo.InvariantCulture) : $"+{delta.ToString("0.0", CultureInfo.InvariantCulture)}";
                TxtCoolingImpactBadge.Text = LocalizationService.Format("History_CoolingImpactDelta", deltaText);
            }
            else
            {
                TxtCoolingImpactBadge.Text = coolingCount > 0
                    ? LocalizationService.Format("History_CoolingImpactDays", coolingCount, days.Count)
                    : LocalizationService.Get("History_CoolingImpactNone");
            }

            CoolingImpactBorder.Visibility = Visibility.Visible;
        }

        private void BtnCopyScorecard_Click(object sender, RoutedEventArgs e)
        {
            var sessions = GameSessionHistoryService.Instance.GetRecentSessions();
            if (sessions.Count == 0)
            {
                return;
            }

            string summary = GameSessionHistoryService.Instance.FormatRecentSummary();
            try
            {
                Clipboard.SetText(summary);
                TxtStatus.Text = LocalizationService.Get("History_ScorecardCopied");
            }
            catch (Exception ex)
            {
                TxtStatus.Text = ex.Message;
            }
        }

        private void BtnExportShareCard_Click(object sender, RoutedEventArgs e)
        {
            if (ScorecardBorder.Visibility != Visibility.Visible)
            {
                return;
            }

            var dialog = new SaveFileDialog
            {
                Title = LocalizationService.Get("History_ScorecardExportTitle"),
                Filter = "PNG Image (*.png)|*.png",
                FileName = $"CryoTray-Scorecard-{DateTime.Now:yyyyMMdd-HHmm}.png",
                OverwritePrompt = true
            };

            if (dialog.ShowDialog() != true)
            {
                return;
            }

            try
            {
                ScorecardBorder.UpdateLayout();
                int width = Math.Max(1, (int)Math.Ceiling(ScorecardBorder.ActualWidth * 2));
                int height = Math.Max(1, (int)Math.Ceiling(ScorecardBorder.ActualHeight * 2));
                var rtb = new RenderTargetBitmap(width, height, 192, 192, PixelFormats.Pbgra32);
                rtb.Render(ScorecardBorder);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using (var fs = File.Create(dialog.FileName))
                {
                    encoder.Save(fs);
                }

                TxtStatus.Text = LocalizationService.Format("History_ScorecardExported", System.IO.Path.GetFileName(dialog.FileName));
            }
            catch (Exception ex)
            {
                TxtStatus.Text = LocalizationService.Format("History_ScorecardExportFailed", ex.Message);
            }
        }

        private static void AddRow(StackPanel panel, string label, string value, bool alternate = false)
        {
            var border = new Border
            {
                Background = alternate
                    ? ThemeService.GetBrush("AlternateRowBrush")
                    : Brushes.Transparent,
                BorderBrush = ThemeService.GetBrush("BorderSubtleBrush"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(10, 7, 10, 7)
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var labelBlock = new TextBlock
            {
                Text = label,
                Foreground = ThemeService.GetBrush("TextSecondaryBrush"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap
            };
            var valueBlock = new TextBlock
            {
                Text = value,
                Foreground = ThemeService.GetBrush("TextPrimaryBrush"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.Wrap,
                FlowDirection = FlowDirection.LeftToRight
            };
            Grid.SetColumn(valueBlock, 1);
            grid.Children.Add(labelBlock);
            grid.Children.Add(valueBlock);
            border.Child = grid;
            panel.Children.Add(border);
        }

        private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            await LoadReportAsync();
        }

        private void BtnExportCsv_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new SaveFileDialog
            {
                Title = LocalizationService.Get("History_ExportTitle"),
                Filter = LocalizationService.Get("Common_CsvFilter"),
                FileName = $"CryoTray-History-{DateTime.Now:yyyyMMdd-HHmm}.csv",
                OverwritePrompt = true
            };

            if (dialog.ShowDialog() != true)
            {
                return;
            }

            try
            {
                int rows = HistoryService.Instance.ExportCsv(dialog.FileName, SelectedDays);
                TxtStatus.Text = LocalizationService.Format("History_Exported", rows, dialog.FileName);
            }
            catch (Exception ex)
            {
                TxtStatus.Text = LocalizationService.Format("History_ExportFailed", ex.Message);
            }
        }

        private void CoolingImpactCanvas_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (_isClosed || _report == null || !IsLoaded)
            {
                return;
            }

            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            RenderCoolingImpactGraph(isFahrenheit);
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private static string FormatTemp(double value, bool hasValue, bool isFahrenheit)
        {
            if (!hasValue)
            {
                return "—";
            }

            return isFahrenheit
                ? $"{Math.Round((value * 9 / 5) + 32)} °F"
                : $"{Math.Round(value)} °C";
        }

        private static string FormatDuration(TimeSpan value)
        {
            if (value.TotalHours >= 1)
            {
                return $"{(int)value.TotalHours}h {value.Minutes}m";
            }

            if (value.TotalMinutes >= 1)
            {
                return $"{(int)value.TotalMinutes}m {value.Seconds}s";
            }

            return $"{Math.Max(0, (int)Math.Round(value.TotalSeconds))}s";
        }

        private static string FormatEnergy(double wh) =>
            wh >= 1000
                ? $"{wh / 1000.0:0.00} kWh"
                : $"{wh:0.0} Wh";
    }
}
