using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        private string? _lastExportedPngPath;
        private int _selectedSessionIndex;
        private bool _updatingSessionPicker;
        private bool _updatingMaxSessions;
        private bool _isLoading;
        private bool _isClosed;

        public HistoryWindow()
        {
            InitializeComponent();
            TextScaleService.Attach(this);
            LocalizationService.Instance.ApplyWindow(this);
            InitMaxSessionsSelector();
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
            ThemeService.ThemeChanged += OnThemeChanged;
            Loaded += HistoryWindow_Loaded;
            Closed += HistoryWindow_Closed;
        }

        private void InitMaxSessionsSelector()
        {
            _updatingMaxSessions = true;
            try
            {
                int current = GameSessionHistoryService.CurrentMaxSessions;
                ComboBoxItem? match = null;
                foreach (ComboBoxItem item in CmbMaxSessions.Items)
                {
                    if (item.Tag is string tag && int.TryParse(tag, out int val) && val == current)
                    {
                        match = item;
                        break;
                    }
                }
                CmbMaxSessions.SelectedItem = match ?? CmbMaxSessions.Items[1];
            }
            finally
            {
                _updatingMaxSessions = false;
            }
        }

        private void CmbMaxSessions_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingMaxSessions || !IsLoaded || _isClosed)
            {
                return;
            }

            if (CmbMaxSessions.SelectedItem is ComboBoxItem { Tag: string tag } &&
                int.TryParse(tag, out int limit))
            {
                SettingsService.Instance.Current.MaxSavedGameSessions = limit;
                SettingsService.Instance.Save();
                GameSessionHistoryService.Instance.ApplyMaxSessions(limit);
                bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
                RenderScorecard(isFahrenheit);
            }
        }

        private void CmbScorecardSession_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_updatingSessionPicker || !IsLoaded || _isClosed)
            {
                return;
            }

            _selectedSessionIndex = Math.Max(0, CmbScorecardSession.SelectedIndex);
            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            RenderScorecardDetails(isFahrenheit);
        }

        private GameSessionRecord? GetSelectedSession(IReadOnlyList<GameSessionRecord> sessions)
        {
            if (sessions.Count == 0)
            {
                return null;
            }

            int idx = Math.Clamp(_selectedSessionIndex, 0, sessions.Count - 1);
            return sessions[idx];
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

            if (_selectedSessionIndex >= sessions.Count)
            {
                _selectedSessionIndex = 0;
            }

            _updatingSessionPicker = true;
            try
            {
                CmbScorecardSession.Items.Clear();
                for (int i = 0; i < sessions.Count; i++)
                {
                    GameSessionRecord s = sessions[i];
                    string date = s.EndedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                    string dur = s.DurationMinutes.ToString("0.0", CultureInfo.InvariantCulture);
                    string label = $"{s.GameName} · {dur} min · {s.CleanupCount} cleanups · {date}";
                    CmbScorecardSession.Items.Add(new ComboBoxItem { Content = label, Tag = i });
                }
                CmbScorecardSession.SelectedIndex = _selectedSessionIndex;
                ScorecardSessionPickerRow.Visibility = sessions.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
            }
            finally
            {
                _updatingSessionPicker = false;
            }

            RenderScorecardDetails(isFahrenheit);
            ScorecardBorder.Visibility = Visibility.Visible;
            if (BtnCompareSessions != null)
            {
                BtnCompareSessions.Visibility = sessions.Count >= 2 ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        private void RenderScorecardDetails(bool isFahrenheit)
        {
            var sessions = GameSessionHistoryService.Instance.GetRecentSessions();
            GameSessionRecord? selected = GetSelectedSession(sessions);
            if (selected == null)
            {
                return;
            }

            TxtScorecardTitle.Text = selected.GameName;
            TxtScorecardSub.Text = LocalizationService.Format(
                "History_ScorecardSub",
                selected.DurationMinutes.ToString("0.0", CultureInfo.InvariantCulture),
                selected.CleanupCount,
                selected.EndedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
            TxtScoreRamFreed.Text = MemoryTelemetryService.FormatBytes(selected.RamFreedBytes);
            TxtScoreMinFree.Text = selected.MinFreeRamBytes > 0
                ? MemoryTelemetryService.FormatBytes(selected.MinFreeRamBytes)
                : "—";
            TxtScoreCpu.Text = selected.MaxCpuTempC > 0
                ? $"{FormatTemp(selected.AvgCpuTempC, true, isFahrenheit)} / {FormatTemp(selected.MaxCpuTempC, true, isFahrenheit)}"
                : "—";
            TxtScoreGpu.Text = selected.MaxGpuTempC > 0
                ? $"{FormatTemp(selected.AvgGpuTempC, true, isFahrenheit)} / {FormatTemp(selected.MaxGpuTempC, true, isFahrenheit)}"
                : "—";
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
            GameSessionRecord? selected = GetSelectedSession(sessions);
            if (selected == null)
            {
                return;
            }

            string summary = GameSessionHistoryService.FormatSessionSummary(selected);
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

        internal bool ExportLatestScorecardPng(string path)
        {
            var sessions = GameSessionHistoryService.Instance.GetRecentSessions();
            if (sessions.Count == 0 || string.IsNullOrWhiteSpace(path))
            {
                return false;
            }

            string? dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            RenderTargetBitmap rtb = RenderShareCardBitmap(sessions[0]);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(path);
            encoder.Save(fs);
            return true;
        }

        private void BtnCompareSessions_Click(object sender, RoutedEventArgs e)
        {
            var sessions = GameSessionHistoryService.Instance.GetRecentSessions();
            if (sessions.Count < 2)
            {
                return;
            }

            GameSessionRecord a = sessions[0]; // newest
            GameSessionRecord b = sessions[1]; // previous

            var win = new Window
            {
                Title = $"{a.GameName} vs {b.GameName}",
                Width = 456,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Owner = this,
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                ResizeMode = ResizeMode.NoResize,
                Background = Brushes.Transparent,
                Foreground = ThemeService.GetBrush("TextPrimaryBrush")
            };

            var shell = new Border
            {
                Background = ThemeService.GetBrush("WindowBackgroundBrush"),
                BorderBrush = ThemeService.GetBrush("WindowFrameBorderBrush"),
                BorderThickness = new Thickness(1.2),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(20, 18, 20, 16)
            };
            shell.MouseLeftButtonDown += (_, me) =>
            {
                if (me.ButtonState == System.Windows.Input.MouseButtonState.Pressed)
                {
                    try { win.DragMove(); } catch { }
                }
            };

            var stack = new StackPanel();
            stack.Children.Add(new TextBlock
            {
                Text = $"{a.GameName} vs {b.GameName}",
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                Foreground = ThemeService.GetBrush("TextPrimaryBrush")
            });
            stack.Children.Add(new TextBlock
            {
                Text = $"A: {a.GameName} ({a.DurationMinutes:0.0} min)  ·  B: {b.GameName} ({b.DurationMinutes:0.0} min)",
                FontSize = 12,
                Foreground = ThemeService.GetBrush("TextSecondaryBrush"),
                Margin = new Thickness(0, 3, 0, 14)
            });

            var tableCard = new Border
            {
                Background = ThemeService.GetBrush("PanelBackgroundBrush"),
                BorderBrush = ThemeService.GetBrush("BorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(12, 8, 12, 8)
            };
            var tableStack = new StackPanel();
            tableCard.Child = tableStack;

            var hdr = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(136) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            hdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            string[] hdrs = { "Metric", "Session A", "Session B", "Delta" };
            for (int hi = 0; hi < 4; hi++)
            {
                var hTxt = new TextBlock
                {
                    Text = hdrs[hi],
                    FontSize = 10.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = ThemeService.GetBrush("TextMutedBrush"),
                    HorizontalAlignment = hi == 3 ? HorizontalAlignment.Right : HorizontalAlignment.Left
                };
                Grid.SetColumn(hTxt, hi);
                hdr.Children.Add(hTxt);
            }
            tableStack.Children.Add(hdr);
            tableStack.Children.Add(new Border { Height = 1, Background = ThemeService.GetBrush("DividerBrush"), Margin = new Thickness(0, 0, 0, 4) });

            int cmpRowIdx = 0;
            void AddRow(string label, string aVal, string bVal, double delta, bool lowerIsBetter)
            {
                var rowBg = new Border
                {
                    Background = (cmpRowIdx++ % 2 == 1) ? ThemeService.GetBrush("AlternateRowBrush") : Brushes.Transparent,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(4, 5, 4, 5)
                };
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(132) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                row.Children.Add(new TextBlock { Text = label, Foreground = ThemeService.GetBrush("TextSecondaryBrush"), FontSize = 12 });
                var ta = new TextBlock { Text = aVal, Foreground = ThemeService.GetBrush("TextPrimaryBrush"), FontSize = 12, FontWeight = FontWeights.SemiBold };
                var tb = new TextBlock { Text = bVal, Foreground = ThemeService.GetBrush("TextTertiaryBrush"), FontSize = 12 };
                Grid.SetColumn(ta, 1);
                Grid.SetColumn(tb, 2);
                row.Children.Add(ta);
                row.Children.Add(tb);

                bool improved = lowerIsBetter ? delta < -0.05 : delta > 0.05;
                bool regressed = lowerIsBetter ? delta > 0.05 : delta < -0.05;
                string dText = Math.Abs(delta) < 0.05 ? "0" : $"{delta:+0.0;-0.0}";
                var td = new TextBlock
                {
                    Text = dText,
                    FontSize = 12,
                    FontWeight = FontWeights.Bold,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Foreground = improved
                        ? new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80))
                        : (regressed ? new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)) : ThemeService.GetBrush("TextSecondaryBrush"))
                };
                Grid.SetColumn(td, 3);
                row.Children.Add(td);
                rowBg.Child = row;
                tableStack.Children.Add(rowBg);
            }

            AddRow("Avg CPU Temp", $"{a.AvgCpuTempC:0.0}°C", $"{b.AvgCpuTempC:0.0}°C", a.AvgCpuTempC - b.AvgCpuTempC, lowerIsBetter: true);
            AddRow("Max CPU Temp", $"{a.MaxCpuTempC:0.0}°C", $"{b.MaxCpuTempC:0.0}°C", a.MaxCpuTempC - b.MaxCpuTempC, lowerIsBetter: true);
            AddRow("Avg GPU Temp", $"{a.AvgGpuTempC:0.0}°C", $"{b.AvgGpuTempC:0.0}°C", a.AvgGpuTempC - b.AvgGpuTempC, lowerIsBetter: true);
            AddRow("Max GPU Temp", $"{a.MaxGpuTempC:0.0}°C", $"{b.MaxGpuTempC:0.0}°C", a.MaxGpuTempC - b.MaxGpuTempC, lowerIsBetter: true);
            double aMinGb = a.MinFreeRamBytes / (1024.0 * 1024.0 * 1024.0);
            double bMinGb = b.MinFreeRamBytes / (1024.0 * 1024.0 * 1024.0);
            AddRow("Min Free RAM", $"{aMinGb:0.00} GB", $"{bMinGb:0.00} GB", aMinGb - bMinGb, lowerIsBetter: false);
            double aFreedGb = a.RamFreedBytes / (1024.0 * 1024.0 * 1024.0);
            double bFreedGb = b.RamFreedBytes / (1024.0 * 1024.0 * 1024.0);
            AddRow("Net Free Gained", $"{aFreedGb:0.00} GB", $"{bFreedGb:0.00} GB", aFreedGb - bFreedGb, lowerIsBetter: false);
            AddRow("Cleanups", $"{a.CleanupCount}", $"{b.CleanupCount}", a.CleanupCount - b.CleanupCount, lowerIsBetter: true);
            AddRow("Skipped (low yield)", $"{a.SkippedTrimCount}", $"{b.SkippedTrimCount}", a.SkippedTrimCount - b.SkippedTrimCount, lowerIsBetter: false);
            AddRow("Peak Shared VRAM", $"{a.MaxSharedVramMb:0} MB", $"{b.MaxSharedVramMb:0} MB", a.MaxSharedVramMb - b.MaxSharedVramMb, lowerIsBetter: true);
            stack.Children.Add(tableCard);

            var footer = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 14, 0, 0)
            };
            var closeBtn = new Button
            {
                Content = LocalizationService.Get("Common_Close"),
                Style = (Style)FindResource("HistoryButton"),
                Padding = new Thickness(14, 6, 14, 6),
                FontSize = 12,
                Margin = new Thickness(0, 0, 8, 0)
            };
            closeBtn.Click += (_, _) => win.Close();

            var exportBtn = new Button
            {
                Content = LocalizationService.Get("History_ScorecardExportPng"),
                Style = (Style)FindResource("HistoryButton"),
                Background = ThemeService.GetBrush("AccentButtonBrush"),
                BorderBrush = ThemeService.GetBrush("AccentBrush"),
                Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(14, 6, 14, 6),
                FontSize = 12
            };
            footer.Children.Add(closeBtn);
            footer.Children.Add(exportBtn);
            stack.Children.Add(footer);
            shell.Child = stack;

            exportBtn.Click += (_, _) =>
            {
                try
                {
                    var dlg = new Microsoft.Win32.SaveFileDialog
                    {
                        Title = LocalizationService.Get("History_ScorecardExportPng"),
                        Filter = "PNG Image (*.png)|*.png",
                        FileName = $"cryotray-compare-{a.GameName}-vs-{b.GameName}-{DateTime.Now:yyyyMMdd}.png"
                    };
                    if (dlg.ShowDialog(win) != true)
                    {
                        return;
                    }

                    footer.Visibility = Visibility.Collapsed;
                    shell.UpdateLayout();
                    var cardSize = new Size(Math.Max(456, shell.ActualWidth), Math.Max(260, shell.ActualHeight));
                    shell.Measure(cardSize);
                    shell.Arrange(new Rect(cardSize));
                    shell.UpdateLayout();

                    var rtb = new RenderTargetBitmap((int)Math.Ceiling(cardSize.Width * 2), (int)Math.Ceiling(cardSize.Height * 2), 192, 192, PixelFormats.Pbgra32);
                    rtb.Render(shell);
                    var encoder = new PngBitmapEncoder();
                    encoder.Frames.Add(BitmapFrame.Create(rtb));
                    using (var fs = File.Create(dlg.FileName))
                    {
                        encoder.Save(fs);
                    }
                    Clipboard.SetImage(rtb);
                    footer.Visibility = Visibility.Visible;
                }
                catch (Exception ex)
                {
                    footer.Visibility = Visibility.Visible;
                    MessageBox.Show(win, ex.Message, "CryoTray", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };

            win.Content = shell;
            win.ShowDialog();
        }

        private RenderTargetBitmap RenderShareCardBitmap(GameSessionRecord session)
        {
            bool isFahrenheit = SettingsService.Instance.Current.TemperatureUnit == "Fahrenheit";
            FrameworkElement card = BuildShareCardElement(session, isFahrenheit);
            const int width = 1200;
            const int height = 630;
            var size = new Size(width, height);
            card.Measure(size);
            card.Arrange(new Rect(size));
            card.UpdateLayout();

            var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(card);
            rtb.Freeze();
            return rtb;
        }

        private void BtnCopyShareCardPng_Click(object sender, RoutedEventArgs e)
        {
            var sessions = GameSessionHistoryService.Instance.GetRecentSessions();
            GameSessionRecord? selected = GetSelectedSession(sessions);
            if (selected == null)
            {
                return;
            }

            try
            {
                RenderTargetBitmap rtb = RenderShareCardBitmap(selected);
                Clipboard.SetImage(rtb);
                TxtStatus.Text = LocalizationService.Get("History_ScorecardPngCopied");
            }
            catch (Exception ex)
            {
                TxtStatus.Text = LocalizationService.Format("History_ScorecardExportFailed", ex.Message);
            }
        }

        private void BtnExportShareCard_Click(object sender, RoutedEventArgs e)
        {
            var sessions = GameSessionHistoryService.Instance.GetRecentSessions();
            GameSessionRecord? selected = GetSelectedSession(sessions);
            if (selected == null)
            {
                return;
            }

            var dialog = new SaveFileDialog
            {
                Title = LocalizationService.Get("History_ScorecardExportTitle"),
                Filter = "PNG Image (*.png)|*.png",
                FileName = $"CryoTray-Scorecard-{selected.EndedUtc.ToLocalTime():yyyyMMdd-HHmm}.png",
                OverwritePrompt = true
            };

            if (dialog.ShowDialog() != true)
            {
                return;
            }

            try
            {
                RenderTargetBitmap rtb = RenderShareCardBitmap(selected);
                var encoder = new PngBitmapEncoder();
                encoder.Frames.Add(BitmapFrame.Create(rtb));
                using (var fs = File.Create(dialog.FileName))
                {
                    encoder.Save(fs);
                }

                try
                {
                    Clipboard.SetImage(rtb);
                }
                catch
                {
                    // Ignore transient clipboard lock errors; the PNG file is already saved.
                }

                _lastExportedPngPath = dialog.FileName;
                if (BtnOpenExportFolder != null)
                {
                    BtnOpenExportFolder.Visibility = Visibility.Visible;
                }

                TxtStatus.Text = LocalizationService.Format("History_ScorecardExported", System.IO.Path.GetFileName(dialog.FileName));
            }
            catch (Exception ex)
            {
                TxtStatus.Text = LocalizationService.Format("History_ScorecardExportFailed", ex.Message);
            }
        }

        private void BtnOpenExportFolder_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(_lastExportedPngPath) || !File.Exists(_lastExportedPngPath))
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"/select,\"{_lastExportedPngPath}\"",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                TxtStatus.Text = ex.Message;
            }
        }

        private static FrameworkElement BuildShareCardElement(GameSessionRecord s, bool isFahrenheit)
        {
            var bgBrush = new LinearGradientBrush(
                Color.FromRgb(0x0D, 0x11, 0x17),
                Color.FromRgb(0x0F, 0x17, 0x24),
                new Point(0, 0),
                new Point(1, 1));
            var borderBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x31, 0x42));
            var cardBg = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
            var cardBorder = new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
            var accentCyan = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8));
            var accentGreen = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
            var accentPurple = new SolidColorBrush(Color.FromRgb(0xA7, 0x8B, 0xFA));
            var textPrimary = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC));
            var textSecondary = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8));
            var textMuted = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B));
            var badgeText = new SolidColorBrush(Color.FromRgb(0x09, 0x11, 0x1A));

            var root = new Border
            {
                Width = 1200,
                Height = 630,
                Background = bgBrush,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(24),
                Padding = new Thickness(60, 50, 60, 44),
                FlowDirection = FlowDirection.LeftToRight
            };

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Top bar
            var topGrid = new Grid();
            var brandRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            brandRow.Children.Add(new Border
            {
                Background = accentCyan,
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(14, 6, 14, 6),
                Child = new TextBlock { Text = "CryoTray", Foreground = badgeText, FontSize = 18, FontWeight = FontWeights.Bold }
            });
            var ver = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version;
            string versionTag = ver != null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v0.0.116";
            brandRow.Children.Add(new TextBlock
            {
                Text = $"{versionTag}  ·  Post-Game Snapshot",
                Foreground = textSecondary,
                FontSize = 18,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0)
            });
            topGrid.Children.Add(brandRow);
            topGrid.Children.Add(new TextBlock
            {
                Text = $"{s.EndedUtc.ToLocalTime():yyyy-MM-dd HH:mm}",
                Foreground = textMuted,
                FontSize = 16,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            });
            Grid.SetRow(topGrid, 0);
            grid.Children.Add(topGrid);

            // Center content
            var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            center.Children.Add(new TextBlock
            {
                Text = "GAME SESSION REPORT",
                Foreground = textMuted,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold
            });
            string displayGame = string.IsNullOrWhiteSpace(s.GameName)
                ? "Game"
                : char.ToUpper(s.GameName[0], CultureInfo.InvariantCulture) + s.GameName[1..];
            center.Children.Add(new TextBlock
            {
                Text = $"{displayGame}  ·  {s.DurationMinutes:0.0} min  ·  {s.CleanupCount} cleanups",
                Foreground = textPrimary,
                FontSize = 42,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 6, 0, 6)
            });
            var specParts = new List<string>(3);
            var snap = HardwareMonitorService.Instance.CurrentSnapshot;
            if (!string.IsNullOrWhiteSpace(snap.CpuName))
            {
                specParts.Add(snap.CpuName.Trim());
            }
            if (!string.IsNullOrWhiteSpace(snap.GpuName))
            {
                specParts.Add(snap.GpuName.Trim());
            }
            if (MemoryTelemetryService.TryReadBreakdown(out var memSpec) && memSpec.InstalledBytes > 0)
            {
                double gb = memSpec.InstalledBytes / (1024.0 * 1024.0 * 1024.0);
                specParts.Add($"{Math.Round(gb):0} GB RAM");
            }
            string specsLine = specParts.Count > 0
                ? string.Join("  ·  ", specParts)
                : "";
            if (!string.IsNullOrEmpty(specsLine))
            {
                center.Children.Add(new TextBlock
                {
                    Text = specsLine,
                    Foreground = textSecondary,
                    FontSize = 18,
                    Margin = new Thickness(0, 0, 0, 32)
                });
            }
            else
            {
                center.Margin = new Thickness(0, 0, 0, 12);
            }

            var statsGrid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4 };
            Border MakeStat(string label, string value, Brush valueBrush, Thickness margin) => new()
            {
                Background = cardBg,
                BorderBrush = cardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(24, 22, 24, 22),
                Margin = margin,
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = label, Foreground = textSecondary, FontSize = 15 },
                        new TextBlock { Text = value, Foreground = valueBrush, FontSize = 30, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 10, 0, 0) }
                    }
                }
            };

            string cpuVal = s.MaxCpuTempC > 0 ? $"{FormatTemp(s.AvgCpuTempC, true, isFahrenheit).Replace(" ", "")} / {FormatTemp(s.MaxCpuTempC, true, isFahrenheit).Replace(" ", "")}" : "—";
            string gpuVal = s.MaxGpuTempC > 0 ? $"{FormatTemp(s.AvgGpuTempC, true, isFahrenheit).Replace(" ", "")} / {FormatTemp(s.MaxGpuTempC, true, isFahrenheit).Replace(" ", "")}" : "—";
            string minFreeVal = s.MinFreeRamBytes > 0 ? MemoryTelemetryService.FormatBytes(s.MinFreeRamBytes) : "—";

            statsGrid.Children.Add(MakeStat("RAM Freed", MemoryTelemetryService.FormatBytes(s.RamFreedBytes), accentGreen, new Thickness(0, 0, 18, 0)));
            statsGrid.Children.Add(MakeStat("Min Free RAM", minFreeVal, textPrimary, new Thickness(0, 0, 18, 0)));
            statsGrid.Children.Add(MakeStat("CPU Avg / Peak", cpuVal, accentCyan, new Thickness(0, 0, 18, 0)));
            statsGrid.Children.Add(MakeStat("GPU Avg / Peak", gpuVal, accentPurple, new Thickness(0)));
            center.Children.Add(statsGrid);

            Grid.SetRow(center, 1);
            grid.Children.Add(center);

            // Footer
            var footer = new Border
            {
                BorderBrush = cardBorder,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(0, 18, 0, 0)
            };
            var footerGrid = new Grid();
            footerGrid.Children.Add(new TextBlock
            {
                Text = "github.com/ZerroDevs/CryoTray",
                Foreground = textMuted,
                FontSize = 16
            });
            footer.Child = footerGrid;
            Grid.SetRow(footer, 2);
            grid.Children.Add(footer);

            root.Child = grid;
            return root;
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
