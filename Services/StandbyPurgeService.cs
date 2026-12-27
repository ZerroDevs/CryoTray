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
        ulong LastFreedBytes,
        bool Paused = false);

    /// <summary>
    /// Opt-in standby-list-only cleanup and background-app working-set trim during active games.
    /// Active games, Game Mode / Autopilot apps, and critical OS/audio/display processes are never trimmed.
    /// </summary>
    public sealed class StandbyPurgeService : IDisposable
    {
        private static readonly TimeSpan EvaluationInterval = TimeSpan.FromSeconds(5);
        private static readonly TimeSpan WarmTrimDelay = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan IdleEvaluationInterval = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan EmergencyCooldown = TimeSpan.FromSeconds(180);
        private static readonly TimeSpan PostTrimPurgeGap = TimeSpan.FromSeconds(30);
        private readonly Dictionary<uint, string> _pidNameCache = new();
        private readonly Dictionary<uint, (long CreationUtc, long CpuTicks)> _prevProcCpu = new();
        private readonly List<uint> _staleCpuPids = new();
        private const long MinBackgroundTrimWorkingSetBytes = 50L * 1024L * 1024L;
        private const long MinElevatedTrimWorkingSetBytes = 100L * 1024L * 1024L;
        private const double NormalFreeRamFloorMb = 3072.0;
        private const double CriticalFreeRamCeilingMb = 1536.0;
        private const double InGameAutoPurgeFreeCeilingMb = 768.0;
        private const double InGameAutoPurgeMinStandbyMb = 2048.0;
        private const int InGameMinCooldownMinutes = 5;
        private const int InGameEmergencyMinCooldownSeconds = 90;
        private const int InGameEmergencyMaxCooldownSeconds = 300;
        private const double InGameCriticalBypassFreeMb = 1280.0;
        private const ulong InGameLowYieldThresholdBytes = 150UL * 1024UL * 1024UL;
        private const double InGameSkipMinStandbyMb = 300.0;
        private const long InGameSkipMinCandidateWsBytes = 100L * 1024L * 1024L;
        private static readonly TimeSpan TrimStormWindow = TimeSpan.FromMinutes(5);
        private const int TrimStormCountThreshold = 4;
        private const double HighVramBufferMb = 512.0;
        private const double HighVramRatioThreshold = 0.90;
        private const ulong EmergencyDropBytes = 500UL * 1024UL * 1024UL;
        private const long ActiveCpuTickThreshold = 1_000_000L; // 100 ms of CPU time since last check

        internal enum TrimPressureTier
        {
            Normal,
            Elevated,
            Critical
        }

        internal static bool IsHighVramPressure(double? usedMb, double? totalMb)
        {
            return usedMb.HasValue && totalMb.HasValue && totalMb.Value > 0 &&
                   (usedMb.Value / totalMb.Value) >= HighVramRatioThreshold;
        }

        internal static TrimPressureTier ClassifyPressureTier(double freeMb, bool highVramPressure = false)
        {
            double buffer = highVramPressure ? HighVramBufferMb : 0.0;
            if (freeMb < CriticalFreeRamCeilingMb + buffer)
            {
                return TrimPressureTier.Critical;
            }

            if (freeMb < NormalFreeRamFloorMb + buffer)
            {
                return TrimPressureTier.Elevated;
            }

            return TrimPressureTier.Normal;
        }

        internal static bool ShouldTriggerEmergencyTrim(
            double freeMb,
            ulong previousFreeBytes,
            ulong currentFreeBytes,
            DateTime nowUtc,
            DateTime? lastEmergencyUtc,
            bool highVramPressure = false)
        {
            double criticalCeiling = CriticalFreeRamCeilingMb + (highVramPressure ? HighVramBufferMb : 0.0);
            if (freeMb >= criticalCeiling || previousFreeBytes == 0 || previousFreeBytes <= currentFreeBytes)
            {
                return false;
            }

            if (previousFreeBytes - currentFreeBytes < EmergencyDropBytes)
            {
                return false;
            }

            return !lastEmergencyUtc.HasValue || nowUtc - lastEmergencyUtc.Value >= EmergencyCooldown;
        }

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
        private const long SlowPurgeThresholdMs = 1500;
        private DateTime? _lastAttemptUtc;
        private int _slowPurgeExtraCooldownMinutes;
        private ulong _lastFreedBytes;
        private bool _lastSucceeded;
        private int _lastNtStatus;
        private DateTime? _lastBgTrimUtc;
        private int _lastBgTrimCount;
        private ulong _lastBgTrimFreedBytes;
        private int _consecutiveLowBgTrims;
        private int _inGameBackoffSeconds = InGameEmergencyMinCooldownSeconds;
        private long _sessionSkippedLowYieldTrims;
        private readonly Queue<DateTime> _recentTrimTimestamps = new();
        private bool _wasAutopilotActive;
        private bool _sessionTrimPaused;
        private int _warmTrimPending;
        private ulong _lastSampleFreeBytes;
        private DateTime? _lastEmergencyTrimUtc;
        private DateTime? _sessionStartUtc;
        private string _sessionGameName = "";
        private ulong _sessionMinFreeBytes;
        private long _totalBgTrimCount;
        private ulong _totalBgTrimFreedBytes;
        private ulong _totalBgTrimTrimmedWsBytes;
        private long _totalAutoPurgeCount;
        private ulong _totalAutoPurgeFreedBytes;
        private const ulong LowTrimYieldBytes = 15UL * 1024UL * 1024UL;

        public long TotalBgTrimCount => Interlocked.Read(ref _totalBgTrimCount);
        public ulong TotalBgTrimFreedBytes { get { lock (_statusSync) { return _totalBgTrimFreedBytes; } } }
        public ulong TotalBgTrimTrimmedWsBytes { get { lock (_statusSync) { return _totalBgTrimTrimmedWsBytes; } } }
        public long TotalAutoPurgeCount => Interlocked.Read(ref _totalAutoPurgeCount);
        public ulong TotalAutoPurgeFreedBytes { get { lock (_statusSync) { return _totalAutoPurgeFreedBytes; } } }
        public bool IsSessionTrimPaused { get { lock (_statusSync) { return _sessionTrimPaused; } } }
        public long SessionSkippedLowYieldTrims => Interlocked.Read(ref _sessionSkippedLowYieldTrims);
        public int CurrentInGameBackoffSeconds { get { lock (_statusSync) { return _inGameBackoffSeconds; } } }

        public bool IsTrimStormActive
        {
            get
            {
                DateTime cutoff = DateTime.UtcNow - TrimStormWindow;
                lock (_statusSync)
                {
                    while (_recentTrimTimestamps.Count > 0 && _recentTrimTimestamps.Peek() < cutoff)
                    {
                        _recentTrimTimestamps.Dequeue();
                    }

                    return _recentTrimTimestamps.Count >= TrimStormCountThreshold;
                }
            }
        }

        internal static int ComputeNextInGameCooldownSeconds(int currentSeconds, ulong reclaimedBytes)
        {
            if (reclaimedBytes < InGameLowYieldThresholdBytes)
            {
                int baseSec = Math.Max(currentSeconds, InGameEmergencyMinCooldownSeconds);
                return Math.Min(InGameEmergencyMaxCooldownSeconds, baseSec * 2);
            }

            return InGameEmergencyMinCooldownSeconds;
        }

        internal static bool IsInGameHardFloorMet(DateTime nowUtc, DateTime? lastTrimUtc, int floorSeconds)
        {
            if (!lastTrimUtc.HasValue)
            {
                return true;
            }

            int clamped = Math.Clamp(floorSeconds, InGameEmergencyMinCooldownSeconds, InGameEmergencyMaxCooldownSeconds);
            return nowUtc - lastTrimUtc.Value >= TimeSpan.FromSeconds(clamped);
        }

        public event Action? StatusChanged;
        public event Action<bool>? SessionTrimPausedChanged;

        public void SetSessionTrimPaused(bool paused)
        {
            bool changed;
            lock (_statusSync)
            {
                changed = _sessionTrimPaused != paused;
                _sessionTrimPaused = paused;
            }

            if (changed)
            {
                SessionTrimPausedChanged?.Invoke(paused);
                RaiseStatusChanged();
            }
        }

        public void ToggleSessionTrimPaused() => SetSessionTrimPaused(!IsSessionTrimPaused);

        internal static uint GetForegroundProcessId()
        {
            try
            {
                IntPtr hwnd = NativeMethods.GetForegroundWindow();
                if (hwnd == IntPtr.Zero)
                {
                    return 0;
                }

                NativeMethods.GetWindowThreadProcessId(hwnd, out uint pid);
                return pid;
            }
            catch
            {
                return 0;
            }
        }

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
                    ap.IsActive || GameReadyService.Instance.IsActive,
                    ap.ProcessName,
                    _lastBgTrimUtc,
                    _lastBgTrimCount,
                    _lastBgTrimFreedBytes,
                    _sessionTrimPaused);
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
            SyncTimerWithSettings(EvaluationInterval);
        }

        private void SyncTimerWithSettings(TimeSpan initialDelay)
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
                var created = new Timer(_ => Evaluate(), null, initialDelay, Timeout.InfiniteTimeSpan);
                if (Interlocked.CompareExchange(ref _timer, created, null) != null)
                {
                    created.Dispose();
                }
            }
            else
            {
                try
                {
                    _timer.Change(initialDelay, Timeout.InfiniteTimeSpan);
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

        private void OnAutopilotStateChanged(AutopilotState state)
        {
            if (state.IsActive && !_wasAutopilotActive)
            {
                _wasAutopilotActive = true;
                lock (_statusSync)
                {
                    _lastBgTrimUtc = null;
                    _consecutiveLowBgTrims = 0;
                    _inGameBackoffSeconds = InGameEmergencyMinCooldownSeconds;
                    _sessionSkippedLowYieldTrims = 0;
                    _recentTrimTimestamps.Clear();
                    _lastEmergencyTrimUtc = null;
                    _lastSampleFreeBytes = 0;
                    _sessionStartUtc = DateTime.UtcNow;
                    _sessionGameName = string.IsNullOrWhiteSpace(state.ProcessName) ? "Game" : state.ProcessName;
                    _sessionMinFreeBytes = 0;
                    _totalBgTrimCount = 0;
                    _totalBgTrimFreedBytes = 0;
                    _totalBgTrimTrimmedWsBytes = 0;
                    _totalAutoPurgeCount = 0;
                    _totalAutoPurgeFreedBytes = 0;
                }

                // Queue one immediate warm cleanup pass when a game starts.
                GameSessionHistoryService.Instance.BeginSession(state.ProcessName ?? "Game");
                Volatile.Write(ref _warmTrimPending, 1);
                SyncTimerWithSettings(WarmTrimDelay);
                return;
            }

            if (!state.IsActive && _wasAutopilotActive)
            {
                _wasAutopilotActive = false;
                Volatile.Write(ref _warmTrimPending, 0);

                DateTime? startUtc;
                string gameName;
                ulong minFree;
                long totalOps;
                long skippedTrims;
                ulong totalFreed;
                lock (_statusSync)
                {
                    startUtc = _sessionStartUtc;
                    gameName = string.IsNullOrWhiteSpace(_sessionGameName) ? "Game" : _sessionGameName;
                    minFree = _sessionMinFreeBytes;
                    totalOps = _totalBgTrimCount + _totalAutoPurgeCount;
                    skippedTrims = _sessionSkippedLowYieldTrims;
                    totalFreed = _totalBgTrimFreedBytes + _totalAutoPurgeFreedBytes;
                    _lastSampleFreeBytes = 0;
                    _sessionStartUtc = null;
                    _sessionGameName = "";
                    _sessionMinFreeBytes = 0;
                    _totalBgTrimCount = 0;
                    _totalBgTrimFreedBytes = 0;
                    _totalBgTrimTrimmedWsBytes = 0;
                    _totalAutoPurgeCount = 0;
                    _totalAutoPurgeFreedBytes = 0;
                    _sessionSkippedLowYieldTrims = 0;
                    _inGameBackoffSeconds = InGameEmergencyMinCooldownSeconds;
                    _recentTrimTimestamps.Clear();
                }

                double peakSharedMb = GameSessionHistoryService.Instance.CurrentPeakSharedVramMb;
                double minutes = startUtc.HasValue
                    ? Math.Max(0.0, (DateTime.UtcNow - startUtc.Value).TotalMinutes)
                    : 0.0;
                GameSessionHistoryService.Instance.EndSession(minutes, minFree, totalFreed, totalOps, skippedTrims);
                if (totalOps > 0 || skippedTrims > 0 || minutes >= 0.5)
                {
                    string minFreeText = minFree > 0
                        ? MemoryTelemetryService.FormatBytes(minFree)
                        : "--";
                    string peakSharedText = peakSharedMb >= 10.0
                        ? $"{peakSharedMb / 1024.0:0.0} GB"
                        : "--";
                    ActivityLogService.Instance.Record(
                        ActivitySeverity.Info,
                        "memory",
                        "Activity_RamSessionSummary",
                        gameName,
                        totalOps,
                        MemoryTelemetryService.FormatBytes(totalFreed),
                        minutes.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture),
                        minFreeText,
                        skippedTrims,
                        peakSharedText);
                }

                RaiseStatusChanged();
            }

            SyncTimerWithSettings();
        }

        private void RecordSessionMinFree(ulong freeBytes)
        {
            if (freeBytes == 0)
            {
                return;
            }

            lock (_statusSync)
            {
                if (_sessionMinFreeBytes == 0 || freeBytes < _sessionMinFreeBytes)
                {
                    _sessionMinFreeBytes = freeBytes;
                }
            }
        }

        private static bool GetCurrentHighVramPressure()
        {
            var snap = HardwareMonitorService.Instance.CurrentSnapshot;
            return IsHighVramPressure(snap.GpuVramUsedMb, snap.GpuVramTotalMb);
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
            if (settings.AutoProtectGameLauncherAndVoice && !string.IsNullOrWhiteSpace(apState.ProcessName))
            {
                string? parentName = AutopilotService.TryGetParentProcessName(apState.ProcessName);
                AddName(set, parentName);
            }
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

            if (settings.GameMemoryProfiles != null &&
                !string.IsNullOrWhiteSpace(apState.ProcessName) &&
                TryGetGameMemoryProfile(settings, apState.ProcessName, out var gameProfile) &&
                gameProfile.ExtraExclusions != null)
            {
                foreach (string name in gameProfile.ExtraExclusions)
                {
                    AddName(set, name);
                }
            }
        }

        internal static bool TryGetGameMemoryProfile(AppSettings settings, string? processName, out GameMemoryProfile profile)
        {
            profile = null!;
            if (settings.GameMemoryProfiles == null || settings.GameMemoryProfiles.Count == 0 || string.IsNullOrWhiteSpace(processName))
            {
                return false;
            }

            string clean = processName.Trim();
            if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                clean = clean[..^4].Trim();
            }

            return settings.GameMemoryProfiles.TryGetValue(clean, out profile!) && profile != null;
        }

        private bool EvaluateBackgroundTrim(AppSettings settings, AutopilotState apState, DateTime now)
        {
            bool isGaming = apState.IsActive || GameReadyService.Instance.IsActive;
            if (!isGaming || IsSessionTrimPaused)
            {
                Volatile.Write(ref _warmTrimPending, 0);
                return false;
            }

            bool bgTrimAllowed = settings.AutoBackgroundTrimDuringGamesEnabled;
            if (TryGetGameMemoryProfile(settings, apState.ProcessName, out var gameBgProfile) &&
                gameBgProfile.BgTrimEnabled.HasValue)
            {
                bgTrimAllowed = gameBgProfile.BgTrimEnabled.Value;
            }

            if (!bgTrimAllowed)
            {
                Volatile.Write(ref _warmTrimPending, 0);
                return false;
            }

            bool isWarmTrim = Interlocked.Exchange(ref _warmTrimPending, 0) == 1;
            int baseCooldown = Math.Clamp(settings.AutoPurgeCooldownMinutes, 1, 60);
            int lowYieldStreak;
            int inGameFloorSeconds;
            DateTime? lastBg;
            ulong prevSampleFreeBytes;
            DateTime? lastEmergency;
            lock (_statusSync)
            {
                lastBg = _lastBgTrimUtc;
                lowYieldStreak = _consecutiveLowBgTrims;
                inGameFloorSeconds = _inGameBackoffSeconds;
                prevSampleFreeBytes = _lastSampleFreeBytes;
                lastEmergency = _lastEmergencyTrimUtc;
            }

            ulong beforeAvailBytes = 0;
            double availMb = 0;
            double standbyMb = 0;
            bool hasStandbyInfo = false;
            bool highVramPressure = GetCurrentHighVramPressure();
            bool hasBefore = MemoryTelemetryService.TryReadBreakdown(out var before);
            bool emergencyDue = false;
            if (hasBefore)
            {
                // Use AvailableBytes (Free + reclaimable Standby) instead of raw FreeBytes,
                // because Windows keeps raw FreeBytes near 0 MB while caching file data.
                beforeAvailBytes = before.AvailableBytes > 0 ? before.AvailableBytes : before.FreeBytes;
                hasStandbyInfo = before.HasPageListBreakdown;
                standbyMb = hasStandbyInfo ? before.StandbyBytes / (1024.0 * 1024.0) : 0.0;
                RecordSessionMinFree(beforeAvailBytes);
                availMb = beforeAvailBytes / (1024.0 * 1024.0);
                double freeThresholdMb = Math.Clamp(settings.AutoPurgeFreeRamThresholdMb, 512, 8192) +
                                         (highVramPressure ? HighVramBufferMb : 0.0);
                if (availMb < freeThresholdMb && lowYieldStreak > 0)
                {
                    lowYieldStreak = 0;
                    lock (_statusSync)
                    {
                        _consecutiveLowBgTrims = 0;
                    }
                }

                emergencyDue = ShouldTriggerEmergencyTrim(
                    availMb,
                    prevSampleFreeBytes,
                    beforeAvailBytes,
                    now,
                    lastEmergency,
                    highVramPressure);

                lock (_statusSync)
                {
                    _lastSampleFreeBytes = beforeAvailBytes;
                }
            }

            TrimPressureTier tier = hasBefore ? ClassifyPressureTier(availMb, highVramPressure) : TrimPressureTier.Elevated;

            // Normal tier (>= 3 GB available): skip periodic background trimming to avoid unnecessary churn.
            if (!isWarmTrim && !emergencyDue && tier == TrimPressureTier.Normal)
            {
                return false;
            }

            // Hard minimum cooldown floor during active games (90s -> 180s -> 300s backoff on low yield).
            // Prevents trim storms even when Available RAM stays below the critical bypass threshold.
            if (isGaming && !isWarmTrim && !IsInGameHardFloorMet(now, lastBg, inGameFloorSeconds))
            {
                return false;
            }

            int effectiveCooldown = lowYieldStreak >= 2
                ? Math.Clamp(baseCooldown * 2, 1, 60)
                : baseCooldown;
            if (isGaming)
            {
                int inGameFloor = lowYieldStreak >= 2
                    ? InGameMinCooldownMinutes * 2
                    : InGameMinCooldownMinutes;
                effectiveCooldown = Math.Max(effectiveCooldown, inGameFloor);
            }

            bool criticalBypass = hasBefore && availMb < InGameCriticalBypassFreeMb;
            if (!isWarmTrim && !emergencyDue && !criticalBypass &&
                !ShouldTrimBackgroundApps(
                    settings.AutoBackgroundTrimDuringGamesEnabled,
                    isGaming,
                    now,
                    lastBg,
                    effectiveCooldown))
            {
                return false;
            }

            PopulateProtectedProcessSet(_protectedSetCache, settings, apState);
            var protectedSet = _protectedSetCache;
            int selfPid = Environment.ProcessId;
            uint foregroundPid = isGaming ? GetForegroundProcessId() : 0;
            var processes = AutopilotService.EnumerateProcessesByPidToolhelp32(_pidNameCache);

            // Empty-Trim Skip: if gaming and Standby is small (< 300 MB), check whether any eligible
            // background process has a meaningful Working Set (>= 100 MB) before touching memory.
            if (isGaming && !isWarmTrim && hasStandbyInfo && standbyMb < InGameSkipMinStandbyMb)
            {
                bool hasMeaningfulCandidate = false;
                foreach (var kv in processes)
                {
                    uint pid = kv.Key;
                    if (pid <= 4 || pid == (uint)selfPid || (foregroundPid > 0 && pid == foregroundPid))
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

                    if (NativeProcessMemory.TryGetWorkingSetAndTimes(pid, out long wsBytes, out _, out _) &&
                        wsBytes >= InGameSkipMinCandidateWsBytes)
                    {
                        hasMeaningfulCandidate = true;
                        break;
                    }
                }

                if (!hasMeaningfulCandidate)
                {
                    lock (_statusSync)
                    {
                        _lastBgTrimUtc = now;
                        _sessionSkippedLowYieldTrims++;
                        _inGameBackoffSeconds = ComputeNextInGameCooldownSeconds(_inGameBackoffSeconds, 0);
                    }
                    RaiseStatusChanged();
                    return false;
                }
            }

            lock (_statusSync)
            {
                _lastBgTrimUtc = now;
                if (emergencyDue || isWarmTrim)
                {
                    _lastEmergencyTrimUtc = now;
                    _consecutiveLowBgTrims = 0;
                }
            }

            bool idleOnly = !isWarmTrim && !emergencyDue && tier == TrimPressureTier.Elevated;
            long minWorkingSetBytes = idleOnly ? MinElevatedTrimWorkingSetBytes : MinBackgroundTrimWorkingSetBytes;

            var sw = Stopwatch.StartNew();
            int trimmedCount = 0;
            ulong totalReclaimedWsBytes = 0;
            foreach (var kv in processes)
            {
                uint pid = kv.Key;
                if (pid <= 4 || pid == (uint)selfPid || (foregroundPid > 0 && pid == foregroundPid))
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

                if (idleOnly &&
                    NativeProcessMemory.TryGetWorkingSetAndTimes(pid, out long wsBytes, out long creationUtc, out long totalCpuTicks))
                {
                    bool isActive = _prevProcCpu.TryGetValue(pid, out var prev) &&
                                    prev.CreationUtc == creationUtc &&
                                    totalCpuTicks - prev.CpuTicks >= ActiveCpuTickThreshold;
                    _prevProcCpu[pid] = (creationUtc, totalCpuTicks);

                    if (wsBytes < minWorkingSetBytes || isActive)
                    {
                        continue;
                    }
                }

                if (NativeProcessMemory.TryTrimIfAbove(pid, minWorkingSetBytes, out ulong reclaimed))
                {
                    trimmedCount++;
                    totalReclaimedWsBytes += reclaimed;
                }
            }

            // Prune exited PIDs from the CPU delta cache so it stays bounded.
            if (_prevProcCpu.Count > processes.Count + 16)
            {
                _staleCpuPids.Clear();
                foreach (uint pid in _prevProcCpu.Keys)
                {
                    if (!processes.ContainsKey(pid))
                    {
                        _staleCpuPids.Add(pid);
                    }
                }

                foreach (uint pid in _staleCpuPids)
                {
                    _prevProcCpu.Remove(pid);
                }
            }

            sw.Stop();
            long execMs = sw.ElapsedMilliseconds;

            ulong freeDelta = 0;
            ulong afterAvailBytes = 0;
            if (trimmedCount > 0)
            {
                // Give Windows a short window to finish moving trimmed pages into Standby/Free.
                Thread.Sleep(150);
                if (MemoryTelemetryService.TryReadBreakdown(out var after))
                {
                    afterAvailBytes = after.AvailableBytes > 0 ? after.AvailableBytes : after.FreeBytes;
                    if (beforeAvailBytes > 0 && afterAvailBytes > beforeAvailBytes)
                    {
                        freeDelta = afterAvailBytes - beforeAvailBytes;
                    }
                }
            }

            // Track real net AvailableBytes gained separately from raw Working Set trimmed bytes.
            ulong netFreeGained = freeDelta;

            lock (_statusSync)
            {
                _lastBgTrimCount = trimmedCount;
                _lastBgTrimFreedBytes = netFreeGained;
                if (Math.Max(totalReclaimedWsBytes, netFreeGained) < LowTrimYieldBytes)
                {
                    _consecutiveLowBgTrims++;
                }
                else
                {
                    _consecutiveLowBgTrims = 0;
                }

                if (isGaming && !isWarmTrim)
                {
                    ulong yieldBytes = Math.Max(netFreeGained, totalReclaimedWsBytes);
                    _inGameBackoffSeconds = ComputeNextInGameCooldownSeconds(_inGameBackoffSeconds, yieldBytes);
                }

                if (trimmedCount > 0 && (netFreeGained > 0 || totalReclaimedWsBytes > 0))
                {
                    _totalBgTrimCount++;
                    _totalBgTrimFreedBytes += netFreeGained;
                    _totalBgTrimTrimmedWsBytes += totalReclaimedWsBytes;
                    _recentTrimTimestamps.Enqueue(now);
                    DateTime stormCutoff = now - TrimStormWindow;
                    while (_recentTrimTimestamps.Count > 0 && _recentTrimTimestamps.Peek() < stormCutoff)
                    {
                        _recentTrimTimestamps.Dequeue();
                    }
                }
            }

            if (trimmedCount > 0 && (netFreeGained > 0 || totalReclaimedWsBytes > 0))
            {
                string tag = isWarmTrim ? "Warm" : (emergencyDue ? "Emergency" : tier.ToString());
                string wsText = MemoryTelemetryService.FormatBytes(totalReclaimedWsBytes);
                string netText = MemoryTelemetryService.FormatBytes(netFreeGained);
                string detail = beforeAvailBytes > 0 && afterAvailBytes > 0
                    ? $"[{tag}] Trimmed {wsText} · Net +{netText} (Avail {MemoryTelemetryService.FormatBytes(beforeAvailBytes)} -> {MemoryTelemetryService.FormatBytes(afterAvailBytes)}) · {execMs} ms"
                    : $"[{tag}] Trimmed {wsText} · Net +{netText} · {execMs} ms";
                ActivityLogService.Instance.RecordDetail(
                    ActivitySeverity.Info,
                    "memory",
                    "Activity_BackgroundTrimCompleted",
                    detail,
                    trimmedCount,
                    netText);
            }

            RaiseStatusChanged();
            // Do not force AutoStandbyPurge in the same tick right after BackgroundTrim.
            return false;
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

                if (!settings.AutoStandbyPurgeEnabled || IsSessionTrimPaused)
                {
                    return;
                }

                if (autopilotActive)
                {
                    bool purgeInGameAllowed = settings.AllowAutoPurgeDuringGames;
                    if (TryGetGameMemoryProfile(settings, apState.ProcessName, out var gamePurgeProfile) &&
                        gamePurgeProfile.AutoPurgeEnabled.HasValue)
                    {
                        purgeInGameAllowed = gamePurgeProfile.AutoPurgeEnabled.Value;
                    }

                    if (!purgeInGameAllowed)
                    {
                        return;
                    }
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

                ulong beforeAvailPurge = before.AvailableBytes > 0 ? before.AvailableBytes : before.FreeBytes;
                double freeMb = beforeAvailPurge / (1024.0 * 1024.0);
                double standbyMb = before.StandbyBytes / (1024.0 * 1024.0);
                double standbyThresholdMb = Math.Clamp(settings.AutoPurgeStandbyThresholdMb, 1024, 32768);
                double freeThresholdMb = Math.Clamp(settings.AutoPurgeFreeRamThresholdMb, 512, 8192);
                if (autopilotActive)
                {
                    RecordSessionMinFree(beforeAvailPurge);
                    // Low-stutter gaming guard: avoid clearing active file-cache Standby during games
                    // unless free RAM is genuinely low (< 768 MB) and Standby is large (>= 2 GB).
                    freeThresholdMb = Math.Min(freeThresholdMb, InGameAutoPurgeFreeCeilingMb);
                    standbyThresholdMb = Math.Max(standbyThresholdMb, InGameAutoPurgeMinStandbyMb);
                }

                int cooldown = Math.Clamp(settings.AutoPurgeCooldownMinutes, 1, 60);
                DateTime? lastAttempt;
                DateTime? lastBgTrim;
                int extraCooldown;
                lock (_statusSync)
                {
                    lastAttempt = _lastAttemptUtc;
                    lastBgTrim = _lastBgTrimUtc;
                    extraCooldown = _slowPurgeExtraCooldownMinutes;
                }

                int effectiveCooldown = Math.Clamp(cooldown + extraCooldown, 1, 60);

                if (lastBgTrim.HasValue && now - lastBgTrim.Value < PostTrimPurgeGap)
                {
                    return;
                }

                bool shouldRunPurge = ShouldPurge(
                    enabled: true,
                    autopilotActive,
                    settings.AllowAutoPurgeDuringGames,
                    freeMb,
                    standbyMb,
                    freeThresholdMb,
                    standbyThresholdMb,
                    now,
                    lastAttempt,
                    effectiveCooldown);

                if (!shouldRunPurge)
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

                var purgeSw = Stopwatch.StartNew();
                var result = MemoryOptimizerService.ExecuteKernelCommands(
                    freeWorkingSets: false,
                    clearStandby: true);
                purgeSw.Stop();
                long purgeExecMs = purgeSw.ElapsedMilliseconds;
                int appliedBackoffMin = purgeExecMs >= SlowPurgeThresholdMs
                    ? Math.Min(cooldown, 10)
                    : 0;
                lock (_statusSync)
                {
                    // Slow-Purge Backoff: if a purge took >= 1.5s, double the next cooldown (up to +10m)
                    // to avoid repeated mid-game stalls.
                    _slowPurgeExtraCooldownMinutes = appliedBackoffMin;
                }

                ulong netFreeGained = 0;
                ulong standbyDelta = 0;
                ulong afterFreeBytes = 0;
                if (result.Succeeded)
                {
                    // Standby purge moves pages from Standby -> Free (both count inside AvailableBytes).
                    // Measure FreeBytes/StandbyBytes delta after a brief settle delay for accurate reporting.
                    Thread.Sleep(150);
                    if (MemoryTelemetryService.TryReadBreakdown(out var after))
                    {
                        afterFreeBytes = after.FreeBytes;
                        if (afterFreeBytes > before.FreeBytes)
                        {
                            netFreeGained = afterFreeBytes - before.FreeBytes;
                        }
                        if (before.HasPageListBreakdown &&
                            after.HasPageListBreakdown &&
                            before.StandbyBytes > after.StandbyBytes)
                        {
                            standbyDelta = before.StandbyBytes - after.StandbyBytes;
                        }
                    }
                }

                lock (_statusSync)
                {
                    _lastFreedBytes = netFreeGained;
                    _lastSucceeded = result.Succeeded;
                    _lastNtStatus = result.LastNtStatus;
                    if (result.Succeeded && netFreeGained > 0)
                    {
                        _totalAutoPurgeCount++;
                        _totalAutoPurgeFreedBytes += netFreeGained;
                    }
                }

                if (result.Succeeded && (netFreeGained > 0 || standbyDelta > 0))
                {
                    string netText = MemoryTelemetryService.FormatBytes(netFreeGained);
                    string standbyText = MemoryTelemetryService.FormatBytes(standbyDelta);
                    string backoffTag = appliedBackoffMin > 0 ? $" · Backoff +{appliedBackoffMin}m" : "";
                    string detail = before.FreeBytes > 0 && afterFreeBytes > 0
                        ? $"Net +{netText} (Free {MemoryTelemetryService.FormatBytes(before.FreeBytes)} -> {MemoryTelemetryService.FormatBytes(afterFreeBytes)}, Standby -{standbyText}) · {purgeExecMs} ms{backoffTag}"
                        : $"Net +{netText} (Standby -{standbyText}) · {purgeExecMs} ms{backoffTag}";
                    ActivityLogService.Instance.RecordDetail(
                        ActivitySeverity.Info,
                        "memory",
                        "Activity_AutoPurgeCompleted",
                        detail,
                        netText);
                }
                else if (!result.Succeeded)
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
                ulong availBytes = breakdown.AvailableBytes > 0 ? breakdown.AvailableBytes : breakdown.FreeBytes;
                double freeMb = availBytes / (1024.0 * 1024.0);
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
