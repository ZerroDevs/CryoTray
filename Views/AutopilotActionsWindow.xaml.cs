using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CryoTray.Models;
using CryoTray.Services;

namespace CryoTray.Views
{
    public partial class AutopilotActionsWindow : Window
    {
        public AutopilotAppActionSetting Result { get; private set; } = new();

        public AutopilotActionsWindow(string processName, AutopilotAppActionSetting? current)
        {
            InitializeComponent();
            LocalizationService.Instance.ApplyWindow(this);
            TxtTitle.Text = LocalizationService.Format("AutoActions_TitleForApp", processName);
            TxtSubtitle.Text = LocalizationService.Get("AutoActions_Desc");
            SelectTag(CmbGpuPreset, current?.GpuPowerPreset ?? "");
            SelectTag(CmbOverlay, current?.OverlayMode ?? "");
            SelectTag(CmbTimer, current?.TimerResolutionMode ?? "");
            SelectTag(CmbKeepAwake, current?.KeepAwakeMode ?? "");
            ChkMuteNotifications.IsChecked = current?.MuteNotifications == true;
        }

        private static void SelectTag(ComboBox combo, string tag)
        {
            foreach (object item in combo.Items)
            {
                if (item is ComboBoxItem { Tag: string candidate } &&
                    string.Equals(candidate, tag, System.StringComparison.OrdinalIgnoreCase))
                {
                    combo.SelectedItem = item;
                    return;
                }
            }

            if (combo.Items.Count > 0)
            {
                combo.SelectedIndex = 0;
            }
        }

        private static string ReadTag(ComboBox combo) =>
            combo.SelectedItem is ComboBoxItem { Tag: string tag } ? tag : "";

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            Result = new AutopilotAppActionSetting
            {
                GpuPowerPreset = ReadTag(CmbGpuPreset),
                OverlayMode = ReadTag(CmbOverlay),
                TimerResolutionMode = ReadTag(CmbTimer),
                KeepAwakeMode = ReadTag(CmbKeepAwake),
                MuteNotifications = ChkMuteNotifications.IsChecked == true
            };
            DialogResult = true;
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
