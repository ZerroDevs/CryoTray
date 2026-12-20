using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using CryoTray.Models;

namespace CryoTray.Services
{
    /// <summary>
    /// Applies optional per-app Autopilot actions and restores the previous runtime state when
    /// the app closes, another app becomes active, or CryoTray exits.
    /// </summary>
    public sealed class AutopilotActionsService : IDisposable
    {
        private static AutopilotActionsService? _instance;
        public static AutopilotActionsService Instance => _instance ??= new AutopilotActionsService();

        private readonly SemaphoreSlim _gate = new(1, 1);
        private readonly object _queueSync = new();
        private Task _queue = Task.CompletedTask;
        private bool _started;
        private bool _disposed;
        private volatile bool _muteNotificationsActive;
        private string _appliedProcess = "";
        private string _appliedSignature = "";
        private AutopilotAppActionSetting? _appliedActions;

        private bool _gpuTouched;
        private bool _savedGpuEnabled;
        private double _savedGpuPercent = double.NaN;
        private bool _overlayTouched;
        private bool _savedOverlayVisible;
        private bool _timerTouched;
        private bool _keepAwakeTouched;
        private KeepAwakeStatus? _savedKeepAwake;

        public event Action? StateChanged;

        public bool IsNotificationMuteActive => _muteNotificationsActive;
        public bool HasAppliedActions => _appliedProcess.Length > 0 && _appliedActions != null;
        public string AppliedProcess => _appliedProcess;
        public AutopilotAppActionSetting? AppliedActions => _appliedActions;

        private AutopilotActionsService()
        {
        }

        public void Start()
        {
            if (_disposed || _started)
            {
                return;
            }

            _started = true;
            AutopilotService.Instance.StateChanged += OnStateChanged;
            AutopilotState state = AutopilotService.Instance.CurrentState;
            if (state.IsActive)
            {
                OnStateChanged(state);
            }
        }

        public void Stop()
        {
            if (!_started)
            {
                return;
            }

            _started = false;
            AutopilotService.Instance.StateChanged -= OnStateChanged;
        }

        public void ReleaseForExit()
        {
            try
            {
                Task.Run(RestoreAsync).Wait(TimeSpan.FromSeconds(3));
            }
            catch
            {
            }
        }

        public void RestoreNow()
        {
            if (_disposed)
            {
                return;
            }

            lock (_queueSync)
            {
                _queue = _queue.ContinueWith(
                    _ => RestoreAndNotifyAsync(),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            ReleaseForExit();
            Stop();
            _disposed = true;
            _gate.Dispose();
        }

        private void OnStateChanged(AutopilotState state)
        {
            if (_disposed || !_started)
            {
                return;
            }

            lock (_queueSync)
            {
                _queue = _queue.ContinueWith(
                    _ => ApplyForStateAsync(state),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default);
            }
        }

        private async Task ApplyForStateAsync(AutopilotState state)
        {
            bool changed = false;
            try
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    string process = state.IsActive && !string.IsNullOrWhiteSpace(state.ProcessName)
                        ? state.ProcessName.Trim()
                        : "";
                    string signature = state.IsActive && state.Actions != null && state.Actions.HasAny
                        ? state.Actions.Signature
                        : "";

                    if (string.Equals(_appliedProcess, process, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(_appliedSignature, signature, StringComparison.Ordinal))
                    {
                        return;
                    }

                    changed = await RestoreLockedAsync().ConfigureAwait(false);
                    if (process.Length > 0 && signature.Length > 0 && state.Actions != null)
                    {
                        await ApplyLockedAsync(state.Actions).ConfigureAwait(false);
                        _appliedProcess = process;
                        _appliedSignature = signature;
                        _appliedActions = CloneActions(state.Actions);
                        changed = true;
                    }
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch
            {
            }

            if (changed)
            {
                StateChanged?.Invoke();
            }
        }

        private async Task RestoreAndNotifyAsync()
        {
            bool changed = false;
            try
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                try
                {
                    changed = await RestoreLockedAsync().ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch
            {
            }

            if (changed)
            {
                StateChanged?.Invoke();
            }
        }

        private async Task ApplyLockedAsync(AutopilotAppActionSetting actions)
        {
            string gpuPreset = (actions.GpuPowerPreset ?? "").Trim().ToLowerInvariant();
            if (gpuPreset.Length > 0)
            {
                GpuPowerControlState gpuState = GpuPowerControlService.Instance.State;
                _savedGpuEnabled = gpuState.IsEnabled;
                _savedGpuPercent = gpuState.CurrentPercent;
                _gpuTouched = true;

                if (gpuPreset == "off")
                {
                    await GpuPowerControlService.Instance.DisableAsync().ConfigureAwait(false);
                }
                else
                {
                    await EnsureGpuEnabledAsync().ConfigureAwait(false);
                    if (gpuPreset == "default")
                    {
                        await GpuPowerControlService.Instance.ResetAsync().ConfigureAwait(false);
                    }
                    else if (TryParseGpuPreset(gpuPreset, out double percent))
                    {
                        await GpuPowerControlService.Instance.ApplyPercentAsync(percent).ConfigureAwait(false);
                    }
                }
            }

            string overlayMode = (actions.OverlayMode ?? "").Trim().ToLowerInvariant();
            if (overlayMode.Length > 0 && System.Windows.Application.Current is App app)
            {
                _savedOverlayVisible = app.IsOverlayVisibleForAutomation;
                _overlayTouched = true;
                app.SetOverlayForAutomation(overlayMode == "on");
            }

            string timerMode = (actions.TimerResolutionMode ?? "").Trim().ToLowerInvariant();
            if (timerMode is "on" or "off")
            {
                _timerTouched = true;
                TimerResolutionService.Instance.SetAutopilotOverride(
                    timerMode == "on"
                        ? TimerResolutionOverride.ForceOn
                        : TimerResolutionOverride.ForceOff);
            }

            string keepAwakeMode = (actions.KeepAwakeMode ?? "").Trim().ToLowerInvariant();
            if (keepAwakeMode is "on" or "off")
            {
                _savedKeepAwake = KeepAwakeService.Instance.GetStatus();
                _keepAwakeTouched = true;
                if (keepAwakeMode == "on")
                {
                    if (!KeepAwakeService.Instance.IsActive)
                    {
                        KeepAwakeService.Instance.StartIndefinite();
                    }
                }
                else if (KeepAwakeService.Instance.IsActive)
                {
                    KeepAwakeService.Instance.Stop();
                }
            }

            if (actions.MuteNotifications)
            {
                _muteNotificationsActive = true;
            }
        }

        private async Task RestoreAsync()
        {
            try
            {
                await _gate.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                try
                {
                    await RestoreLockedAsync().ConfigureAwait(false);
                }
                finally
                {
                    _gate.Release();
                }
            }
            catch
            {
            }
        }

        private async Task<bool> RestoreLockedAsync()
        {
            bool changed =
                _gpuTouched ||
                _overlayTouched ||
                _timerTouched ||
                _keepAwakeTouched ||
                _muteNotificationsActive ||
                _appliedProcess.Length > 0 ||
                _appliedActions != null;

            if (_gpuTouched)
            {
                _gpuTouched = false;
                if (_savedGpuEnabled)
                {
                    await EnsureGpuEnabledAsync().ConfigureAwait(false);
                    if (double.IsFinite(_savedGpuPercent) && _savedGpuPercent > 0)
                    {
                        await GpuPowerControlService.Instance
                            .ApplyPercentAsync(_savedGpuPercent)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        await GpuPowerControlService.Instance.ResetAsync().ConfigureAwait(false);
                    }
                }
                else
                {
                    await GpuPowerControlService.Instance.DisableAsync().ConfigureAwait(false);
                }
            }

            if (_overlayTouched)
            {
                _overlayTouched = false;
                if (System.Windows.Application.Current is App app)
                {
                    app.SetOverlayForAutomation(_savedOverlayVisible);
                }
            }

            if (_timerTouched)
            {
                _timerTouched = false;
                TimerResolutionService.Instance.SetAutopilotOverride(TimerResolutionOverride.None);
            }

            if (_keepAwakeTouched)
            {
                _keepAwakeTouched = false;
                KeepAwakeStatus? saved = _savedKeepAwake;
                _savedKeepAwake = null;
                if (saved == null || saved.Mode == KeepAwakeMode.Off)
                {
                    KeepAwakeService.Instance.Stop();
                }
                else if (saved.Mode == KeepAwakeMode.Indefinite)
                {
                    KeepAwakeService.Instance.StartIndefinite();
                }
                else if (saved.Mode == KeepAwakeMode.Timed &&
                    saved.Remaining.HasValue &&
                    saved.Remaining.Value >= TimeSpan.FromMinutes(1))
                {
                    KeepAwakeService.Instance.StartTimed(saved.Remaining.Value);
                }
            }

            _muteNotificationsActive = false;
            _appliedProcess = "";
            _appliedSignature = "";
            _appliedActions = null;
            return changed;
        }

        private static AutopilotAppActionSetting CloneActions(AutopilotAppActionSetting actions) => new()
        {
            GpuPowerPreset = actions.GpuPowerPreset,
            OverlayMode = actions.OverlayMode,
            TimerResolutionMode = actions.TimerResolutionMode,
            KeepAwakeMode = actions.KeepAwakeMode,
            MuteNotifications = actions.MuteNotifications
        };

        private static async Task EnsureGpuEnabledAsync()
        {
            if (!GpuPowerControlService.Instance.State.IsEnabled)
            {
                await GpuPowerControlService.Instance.EnableAsync().ConfigureAwait(false);
            }
        }

        internal static bool TryParseGpuPreset(string preset, out double percent)
        {
            percent = double.NaN;
            if (preset == "cool")
            {
                percent = 70;
                return true;
            }

            if (preset == "balanced")
            {
                percent = 85;
                return true;
            }

            if (preset == "full")
            {
                percent = 100;
                return true;
            }

            return double.TryParse(
                preset,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out percent) &&
                percent >= 50 &&
                percent <= 100;
        }
    }
}
