using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using CryoTray.Models;

namespace CryoTray.Services
{
    /// <summary>
    /// Opt-in idle power saver (off by default). Uses Win32 GetLastInputInfo with zero hooks
    /// and zero active timers when disabled. Temporarily switches to Eco after configured idle
    /// minutes (never during a game) and restores the previous profile on any mouse/keyboard input.
    /// </summary>
    public sealed class AutoEcoIdleService : IDisposable
    {
        private static readonly TimeSpan IdlePollInterval = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan ActiveRestorePollInterval = TimeSpan.FromSeconds(5);
        private const uint ResumeInputThresholdMs = 5000;

        [StructLayout(LayoutKind.Sequential)]
        private struct LASTINPUTINFO
        {
            public uint cbSize;
            public uint dwTime;
        }

        [DllImport("user32.dll")]
        private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

        private static AutoEcoIdleService? _instance;
        public static AutoEcoIdleService Instance => _instance ??= new AutoEcoIdleService();

        private readonly object _sync = new();
        private Timer? _timer;
        private bool _started;
        private bool _disposed;
        private int _evaluating;
        private bool _isAutoEcoActive;
        private string? _previousProfileKey;

        public bool IsAutoEcoActive
        {
            get { lock (_sync) { return _isAutoEcoActive; } }
        }

        public event Action? StateChanged;

        private AutoEcoIdleService()
        {
        }

        public static uint GetIdleMilliseconds()
        {
            var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
            if (!GetLastInputInfo(ref info))
            {
                return 0;
            }

            return unchecked((uint)Environment.TickCount - info.dwTime);
        }

        public static int ClampMinutes(int minutes) => Math.Clamp(minutes, 1, 480);

        public static bool ShouldEnterEco(
            bool enabled,
            bool alreadyActive,
            bool gameActive,
            double idleMinutes,
            int thresholdMinutes,
            string? activeProfileKey)
        {
            if (!enabled || alreadyActive || gameActive)
            {
                return false;
            }

            if (string.Equals(activeProfileKey, PowerProfiles.EcoProfile.Key, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return idleMinutes >= ClampMinutes(thresholdMinutes);
        }

        public void Start()
        {
            if (_disposed || _started)
            {
                return;
            }

            _started = true;
            SettingsService.Instance.SettingsChanged += OnSettingsChanged;
            SyncTimer();
        }

        private void OnSettingsChanged()
        {
            SyncTimer();
        }

        private void SyncTimer()
        {
            bool enabled = SettingsService.Instance.Current.AutoEcoOnIdleEnabled;
            if (_disposed || !_started || !enabled)
            {
                Timer? old = Interlocked.Exchange(ref _timer, null);
                old?.Dispose();
                if (!enabled && IsAutoEcoActive)
                {
                    RestorePreviousProfile();
                }

                return;
            }

            TimeSpan next = IsAutoEcoActive ? ActiveRestorePollInterval : IdlePollInterval;
            if (_timer == null)
            {
                var created = new Timer(_ => Evaluate(), null, next, Timeout.InfiniteTimeSpan);
                if (Interlocked.CompareExchange(ref _timer, created, null) != null)
                {
                    created.Dispose();
                }
            }
            else
            {
                try
                {
                    _timer.Change(next, Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private void Evaluate()
        {
            if (_disposed || !_started || Interlocked.Exchange(ref _evaluating, 1) != 0)
            {
                return;
            }

            try
            {
                var settings = SettingsService.Instance.Current;
                if (!settings.AutoEcoOnIdleEnabled)
                {
                    if (IsAutoEcoActive)
                    {
                        RestorePreviousProfile();
                    }

                    return;
                }

                uint idleMs = GetIdleMilliseconds();
                bool activeNow;
                lock (_sync) { activeNow = _isAutoEcoActive; }

                if (activeNow)
                {
                    if (idleMs < ResumeInputThresholdMs || AutopilotService.Instance.CurrentState.IsActive)
                    {
                        RestorePreviousProfile();
                    }

                    return;
                }

                double idleMinutes = idleMs / 60000.0;
                var currentProfile = PowerPlanService.Instance.ActiveProfile;
                if (!ShouldEnterEco(
                        enabled: true,
                        alreadyActive: false,
                        gameActive: AutopilotService.Instance.CurrentState.IsActive,
                        idleMinutes: idleMinutes,
                        thresholdMinutes: settings.AutoEcoOnIdleMinutes,
                        activeProfileKey: currentProfile?.Key))
                {
                    return;
                }

                string? previousKey = currentProfile?.Key;
                if (PowerPlanService.Instance.SwitchToProfile(PowerProfiles.EcoProfile))
                {
                    lock (_sync)
                    {
                        _previousProfileKey = previousKey;
                        _isAutoEcoActive = true;
                    }

                    ActivityLogService.Instance.Record(
                        ActivitySeverity.Info,
                        "power",
                        "Activity_AutoEcoOn",
                        ClampMinutes(settings.AutoEcoOnIdleMinutes));
                    RaiseStateChanged();
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Auto-Eco on Idle error: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _evaluating, 0);
                SyncTimer();
            }
        }

        private void RestorePreviousProfile()
        {
            string? key;
            lock (_sync)
            {
                if (!_isAutoEcoActive)
                {
                    return;
                }

                key = _previousProfileKey;
                _previousProfileKey = null;
                _isAutoEcoActive = false;
            }

            if (!string.IsNullOrWhiteSpace(key))
            {
                var target = PowerProfiles.Resolve(key, SettingsService.Instance.Current);
                if (target != null)
                {
                    PowerPlanService.Instance.SwitchToProfile(target);
                }
            }

            ActivityLogService.Instance.Record(
                ActivitySeverity.Info,
                "power",
                "Activity_AutoEcoOff");
            RaiseStateChanged();
        }

        private void RaiseStateChanged()
        {
            try { StateChanged?.Invoke(); } catch { }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _started = false;
            SettingsService.Instance.SettingsChanged -= OnSettingsChanged;
            Timer? old = Interlocked.Exchange(ref _timer, null);
            old?.Dispose();
            if (IsAutoEcoActive)
            {
                RestorePreviousProfile();
            }
        }
    }
}
