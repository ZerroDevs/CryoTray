using System;
using CryoTray.Models;

namespace CryoTray.Services
{
    /// <summary>
    /// Opt-in (disabled by default) thermal protection guard.
    /// Zero overhead when off: subscribes to HardwareMonitorService only when enabled.
    /// </summary>
    public sealed class ThermalShieldService : IDisposable
    {
        private const double HysteresisC = 6.0;
        private static readonly Lazy<ThermalShieldService> LazyInstance = new(() => new ThermalShieldService());
        public static ThermalShieldService Instance => LazyInstance.Value;

        private readonly object _sync = new();
        private bool _started;
        private bool _subscribed;
        private bool _shieldActive;
        private DateTime? _overTempSinceUtc;
        private bool _disposed;

        public bool IsShieldActive
        {
            get { lock (_sync) { return _shieldActive; } }
        }

        public event Action<bool>? StateChanged;

        private ThermalShieldService()
        {
        }

        public void Start()
        {
            lock (_sync)
            {
                if (_disposed || _started)
                {
                    return;
                }

                _started = true;
            }

            SettingsService.Instance.SettingsChanged += OnSettingsChanged;
            SyncSubscription();
        }

        internal static bool EvaluateThresholds(
            double cpuTempC,
            double gpuTempC,
            double cpuLimitC,
            double gpuLimitC,
            bool currentlyActive)
        {
            double drop = currentlyActive ? HysteresisC : 0.0;
            bool cpuHigh = double.IsFinite(cpuTempC) && cpuTempC >= (cpuLimitC - drop);
            bool gpuHigh = double.IsFinite(gpuTempC) && gpuTempC >= (gpuLimitC - drop);
            return cpuHigh || gpuHigh;
        }

        private void OnSettingsChanged()
        {
            SyncSubscription();
        }

        private void SyncSubscription()
        {
            bool enabled = SettingsService.Instance.Current.AutoThermalShieldEnabled;
            lock (_sync)
            {
                if (enabled && !_subscribed && !_disposed)
                {
                    HardwareMonitorService.Instance.TelemetryUpdated += OnTelemetryUpdated;
                    _subscribed = true;
                }
                else if (!enabled && _subscribed)
                {
                    HardwareMonitorService.Instance.TelemetryUpdated -= OnTelemetryUpdated;
                    _subscribed = false;
                    _overTempSinceUtc = null;
                    if (_shieldActive)
                    {
                        _shieldActive = false;
                        StateChanged?.Invoke(false);
                    }
                }
            }
        }

        private void OnTelemetryUpdated(HardwareSnapshot snapshot)
        {
            var s = SettingsService.Instance.Current;
            if (!s.AutoThermalShieldEnabled || snapshot == null)
            {
                return;
            }

            int sustainSec = Math.Clamp(s.AutoThermalShieldSustainSeconds, 5, 120);
            double cpuLimit = Math.Clamp(s.AutoThermalShieldCpuTempC, 70, 100);
            double gpuLimit = Math.Clamp(s.AutoThermalShieldGpuTempC, 65, 95);
            DateTime now = DateTime.UtcNow;

            bool activate = false;
            bool deactivate = false;

            lock (_sync)
            {
                bool over = EvaluateThresholds(snapshot.CpuTemp, snapshot.GpuTemp, cpuLimit, gpuLimit, _shieldActive);
                if (!_shieldActive)
                {
                    if (over)
                    {
                        _overTempSinceUtc ??= now;
                        if ((now - _overTempSinceUtc.Value).TotalSeconds >= sustainSec)
                        {
                            _shieldActive = true;
                            _overTempSinceUtc = null;
                            activate = true;
                        }
                    }
                    else
                    {
                        _overTempSinceUtc = null;
                    }
                }
                else if (!over)
                {
                    _shieldActive = false;
                    deactivate = true;
                }
            }

            if (activate)
            {
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Warning,
                    "thermal",
                    "Activity_ThermalShieldOn",
                    double.IsFinite(snapshot.CpuTemp) ? $"{snapshot.CpuTemp:0}°C" : "--",
                    double.IsFinite(snapshot.GpuTemp) ? $"{snapshot.GpuTemp:0}°C" : "--");
                StateChanged?.Invoke(true);
            }
            else if (deactivate)
            {
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Info,
                    "thermal",
                    "Activity_ThermalShieldOff");
                StateChanged?.Invoke(false);
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                if (_subscribed)
                {
                    HardwareMonitorService.Instance.TelemetryUpdated -= OnTelemetryUpdated;
                    _subscribed = false;
                }
            }

            SettingsService.Instance.SettingsChanged -= OnSettingsChanged;
        }
    }
}
