using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using CryoTray.Models;

namespace CryoTray.Services
{
    public sealed record StandbyPurgeStatus(
        bool Enabled,
        DateTime? LastAttemptUtc,
        ulong LastFreedBytes,
        bool LastSucceeded,
        int LastNtStatus);

    public sealed record BackgroundTrimStatus(
        bool Enabled,
        bool AutopilotActive,
        string ActiveGameProcess,
        DateTime? LastAttemptUtc,
        int LastTrimmedCount,
        ulong LastFreedBytes);

    /// <summary>
    /// Opt-in standby-list-only cleanup and background-app working-set trim during active games.
    /// Active games, Game Mode / Autopilot apps, and critical OS/audio/display processes are never trimmed.
    /// </summary>
    public sealed class StandbyPurgeService : IDisposable
    {
        private static readonly TimeSpan EvaluationInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan IdleEvaluationInterval = TimeSpan.FromSeconds(30);
        private readonly Dictionary<uint, string> _pidNameCache = new();
        private const long MinBackgroundTrimWorkingSetBytes = 50L * 1024L * 1024L;

        private static readonly HashSet<string> ProtectedSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "System",
            "Idle",
            "Registry",
            "Memory Compression",
            "smss",
            "csrss",
            "wininit",
            "services",
            "lsass",
            "lsaiso",
            "svchost",
            "dwm",
            "audiodg",
            "explorer",
            "CryoTray",
            "fontdrvhost",
            "winlogon",
            "conhost",
            "SearchHost",
            "ShellExperienceHost",
            "StartMenuExperienceHost",
            "ApplicationFrameHost",
            "nvcontainer",
            "NVDisplay.Container",
            "NVIDIA Overlay",
            "RTSS",
            "RTSSHooksLoader64"
        };

        private static StandbyPurgeService? _instance;
        public static StandbyPurgeService Instance => _instance ??= new StandbyPurgeService();

        private readonly object _statusSync = new();
        private Timer? _timer;
        private int _evaluating;
        private bool _started;
        private bool _disposed;
        private DateTime? _lastAttemptUtc;
        private ulong _lastFreedBytes;
        private bool _lastSucceeded;
        private int _lastNtStatus;
        private DateTime? _lastBgTrimUtc;
        private int _lastBgTrimCount;
        private ulong _lastBgTrimFreedBytes;

        public event Action? StatusChanged;

        internal bool IsTimerRunningForTest => _timer != null;

        private StandbyPurgeService()
        {
        }

        public StandbyPurgeStatus GetStatus()
        {
            lock (_statusSync)
            {
                return new StandbyPurgeStatus(
                    SettingsService.Instance.Current.AutoStandbyPurgeEnabled,
                    _lastAttemptUtc,
                    _lastFreedBytes,
                    _lastSucceeded,
                    _lastNtStatus);
            }
        }

        public BackgroundTrimStatus GetBackgroundTrimStatus()
        {
            var ap = AutopilotService.Instance.CurrentState;
            lock (_statusSync)
            {
                return new BackgroundTrimStatus(
                    SettingsService.Instance.Current.AutoBackgroundTrimDuringGamesEnabled,
                    ap.IsActive,
                    ap.ProcessName,
                    _lastBgTrimUtc,
                    _lastBgTrimCount,
                    _lastBgTrimFreedBytes);
            }
        }

        public void Start()
        {
            if (_disposed || _started)
            {
                return;
            }

            _started = true;
            SettingsService.Instance.SettingsChanged += OnSettingsChanged;
            AutopilotService.Instance.StateChanged += OnAutopilotStateChanged;
            SyncTimerWithSettings();
        }

        internal void SyncTimerWithSettings()
        {
            var s = SettingsService.Instance.Current;
            bool needBgTrimTimer = s.AutoBackgroundTrimDuringGamesEnabled && AutopilotService.Instance.CurrentState.IsActive;
            bool enabled = s.AutoStandbyPurgeEnabled || needBgTrimTimer;
            if (_disposed || !_started || !enabled)
            {
                Timer? existing = Interlocked.Exchange(ref _timer, null);
                existing?.Dispose();
                return;
            }

            if (_timer == null)
            {
                var created = new Timer(_ => Evaluate(), null, EvaluationInterval, Timeout.InfiniteTimeSpan);
                if (Interlocked.CompareExchange(ref _timer, created, null) != null)
                {
                    created.Dispose();
                }
            }
            else
            {
                try
                {
                    _timer.Change(EvaluationInterval, Timeout.InfiniteTimeSpan);
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        private void OnSettingsChanged()
        {
            SyncTimerWithSettings();
        }

        private void OnAutopilotStateChanged(AutopilotState _)
        {
            SyncTimerWithSettings();
        }

        public static bool ShouldPurge(
            bool enabled,
            bool autopilotActive,
            bool allowDuringGames,
            double freeRamMb,
            double standbyMb,
            double freeRamThresholdMb,
            double standbyThresholdMb,
            DateTime nowUtc,
            DateTime? lastAttemptUtc,
            int cooldownMinutes)
        {
            if (!enabled || (autopilotActive && !allowDuringGames))
            {
                return false;
            }

            if (freeRamMb >= freeRamThresholdMb || standbyMb <= standbyThresholdMb)
            {
                return false;
            }

            int cooldown = Math.Clamp(cooldownMinutes, 1, 60);
            return !lastAttemptUtc.HasValue ||
                nowUtc - lastAttemptUtc.Value >= TimeSpan.FromMinutes(cooldown);
        }

        public static bool ShouldTrimBackgroundApps(
            bool enabled,
            bool autopilotActive,
            DateTime nowUtc,
            DateTime? lastAttemptUtc,
            int cooldownMinutes)
        {
            if (!enabled || !autopilotActive)
            {
                return false;
            }

            int cooldown = Math.Clamp(cooldownMinutes, 1, 60);
            return !lastAttemptUtc.HasValue ||
                nowUtc - lastAttemptUtc.Value >= TimeSpan.FromMinutes(cooldown);
        }

        private readonly HashSet<string> _protectedSetCache = new(StringComparer.OrdinalIgnoreCase);

        internal static HashSet<string> BuildProtectedProcessSet(AppSettings settings, AutopilotState apState)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            PopulateProtectedProcessSet(set, settings, apState);
            return set;
        }

        private static void PopulateProtectedProcessSet(HashSet<string> set, AppSettings settings, AutopilotState apState)
        {
            set.Clear();
            foreach (string sys in ProtectedSystemProcesses)
            {
                set.Add(sys);
            }

            static void AddName(HashSet<string> target, string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw))
                {
                    return;
                }

                string clean = raw.Trim();
                if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    clean = clean[..^4];
                }

                if (!string.IsNullOrWhiteSpace(clean))
                {
                    target.Add(clean);
                }
            }

            AddName(set, apState.ProcessName);
            foreach (string name in settings.AutopilotWhitelist)
            {
                AddName(set, name);
            }

            foreach (string name in settings.AutopilotAppProfiles.Keys)
            {
                AddName(set, name);
            }

            foreach (string name in settings.AutopilotAppActions.Keys)
            {
                AddName(set, name);
            }

            if (settings.BackgroundTrimExclusions != null)
            {
                foreach (string name in settings.BackgroundTrimExclusions)
                {
                    AddName(set, name);
                }
            }
        }

        private void EvaluateBackgroundTrim(AppSettings settings, AutopilotState apState, DateTime now)
        {
            int cooldown = Math.Clamp(settings.AutoPurgeCooldownMinutes, 1, 60);
            DateTime? lastBg;
            lock (_statusSync)
            {
                lastBg = _lastBgTrimUtc;
            }

            if (!ShouldTrimBackgroundApps(
                    settings.AutoBackgroundTrimDuringGamesEnabled,
                    apState.IsActive,
                    now,
                    lastBg,
                    cooldown))
            {
                return;
            }

            lock (_statusSync)
            {
                _lastBgTrimUtc = now;
            }

            PopulateProtectedProcessSet(_protectedSetCache, settings, apState);
            var protectedSet = _protectedSetCache;
            int selfPid = Environment.ProcessId;
            int trimmedCount = 0;
            ulong beforeAvailable = 0;
            if (MemoryTelemetryService.TryReadBreakdown(out var before))
            {
                beforeAvailable = before.AvailableBytes;
            }

            var processes = AutopilotService.EnumerateProcessesByPidToolhelp32(_pidNameCache);
            foreach (var kv in processes)
            {
                uint pid = kv.Key;
                if (pid <= 4 || pid == (uint)selfPid)
                {
                    continue;
                }

                string rawName = kv.Value;
                string procName = rawName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                    ? rawName[..^4]
                    : rawName;
                if (string.IsNullOrWhiteSpace(procName) || protectedSet.Contains(procName))
                {
                    continue;
                }

                if (NativeProcessMemory.TryTrimIfAbove(pid, MinBackgroundTrimWorkingSetBytes))
                {
                    trimmedCount++;
                }
            }

            ulong freed = 0;
            if (trimmedCount > 0 && beforeAvailable > 0 &&
                MemoryTelemetryService.TryReadBreakdown(out var after) &&
                after.AvailableBytes > beforeAvailable)
            {
                freed = after.AvailableBytes - beforeAvailable;
            }

            lock (_statusSync)
            {
                _lastBgTrimCount = trimmedCount;
                _lastBgTrimFreedBytes = freed;
            }

            if (trimmedCount > 0)
            {
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Info,
                    "memory",
                    "Activity_BackgroundTrimCompleted",
                    trimmedCount,
                    MemoryTelemetryService.FormatBytes(freed));
            }

            RaiseStatusChanged();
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
                var apState = AutopilotService.Instance.CurrentState;
                bool autopilotActive = apState.IsActive;
                DateTime now = DateTime.UtcNow;

                if (!MemoryOptimizerService.Instance.IsOptimizing)
                {
                    EvaluateBackgroundTrim(settings, apState, now);
                }

                if (!settings.AutoStandbyPurgeEnabled)
                {
                    return;
                }

                if (autopilotActive && !settings.AllowAutoPurgeDuringGames)
                {
                    return;
                }

                if (MemoryOptimizerService.Instance.IsOptimizing)
                {
                    return;
                }

                if (!MemoryTelemetryService.TryReadBreakdown(out var before) ||
                    !before.HasPageListBreakdown)
                {
                    return;
                }

                double freeMb = before.FreeBytes / (1024.0 * 1024.0);
                double standbyMb = before.StandbyBytes / (1024.0 * 1024.0);
                int cooldown = Math.Clamp(settings.AutoPurgeCooldownMinutes, 1, 60);
                DateTime? lastAttempt;
                lock (_statusSync)
                {
                    lastAttempt = _lastAttemptUtc;
                }

                if (!ShouldPurge(
                        enabled: true,
                        autopilotActive,
                        settings.AllowAutoPurgeDuringGames,
                        freeMb,
                        standbyMb,
                        Math.Clamp(settings.AutoPurgeFreeRamThresholdMb, 512, 8192),
                        Math.Clamp(settings.AutoPurgeStandbyThresholdMb, 1024, 32768),
                        now,
                        lastAttempt,
                        cooldown))
                {
                    return;
                }

                // Reserve the cooldown window before running so a slow kernel operation cannot
                // overlap with the next five-second evaluation.
                lock (_statusSync)
                {
                    _lastAttemptUtc = now;
                    _lastFreedBytes = 0;
                    _lastSucceeded = false;
                    _lastNtStatus = 0;
                }

                var result = MemoryOptimizerService.ExecuteKernelCommands(
                    freeWorkingSets: false,
                    clearStandby: true);

                ulong freed = 0;
                if (result.Succeeded)
                {
                    Thread.Sleep(50);
                    if (MemoryTelemetryService.TryReadBreakdown(out var after) &&
                        after.AvailableBytes > before.AvailableBytes)
                    {
                        freed = after.AvailableBytes - before.AvailableBytes;
                    }
                }

                lock (_statusSync)
                {
                    _lastFreedBytes = freed;
                    _lastSucceeded = result.Succeeded;
                    _lastNtStatus = result.LastNtStatus;
                }

                if (result.Succeeded)
                {
                    ActivityLogService.Instance.Record(
                        ActivitySeverity.Info,
                        "memory",
                        "Activity_AutoPurgeCompleted",
                        MemoryTelemetryService.FormatBytes(freed));
                }
                else
                {
                    Debug.WriteLine(
                        $"Automatic standby purge failed (NT status {result.LastNtStatus}, elevation: {result.RequiresElevation}).");
                }

                RaiseStatusChanged();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Automatic standby purge error: {ex.Message}");
            }
            finally
            {
                Volatile.Write(ref _evaluating, 0);
                ScheduleNextEvaluation();
            }
        }

        private void ScheduleNextEvaluation()
        {
            if (_disposed || !_started)
            {
                return;
            }

            Timer? timer = _timer;
            if (timer == null)
            {
                return;
            }

            var settings = SettingsService.Instance.Current;
            bool needFast = AutopilotService.Instance.CurrentState.IsActive;
            if (!needFast && settings.AutoStandbyPurgeEnabled &&
                MemoryTelemetryService.TryReadBreakdown(out var breakdown))
            {
                double freeMb = breakdown.FreeBytes / (1024.0 * 1024.0);
                double thresholdMb = Math.Clamp(settings.AutoPurgeFreeRamThresholdMb, 512, 8192);
                needFast = freeMb < thresholdMb + 1024.0;
            }

            TimeSpan next = needFast ? EvaluationInterval : IdleEvaluationInterval;
            try
            {
                timer.Change(next, Timeout.InfiniteTimeSpan);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        private void RaiseStatusChanged()
        {
            try
            {
                StatusChanged?.Invoke();
            }
            catch
            {
            }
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
            AutopilotService.Instance.StateChanged -= OnAutopilotStateChanged;
            Timer? existing = Interlocked.Exchange(ref _timer, null);
            existing?.Dispose();
        }
    }
}
