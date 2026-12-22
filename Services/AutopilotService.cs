using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using CryoTray.Models;

namespace CryoTray.Services
{
    public sealed record AutopilotState(
        bool IsActive,
        string ProcessName,
        string ProfileKey,
        bool IsGameMode,
        AutopilotAppActionSetting? Actions = null);

    internal sealed record AutomationTarget(
        string ProcessName,
        string ProfileKey,
        bool IsGameMode,
        AutopilotAppActionSetting? Actions = null);

    public sealed class AutopilotService : IDisposable
    {
        private static AutopilotService? _instance;
        public static AutopilotService Instance => _instance ??= new AutopilotService();

        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(2.5);

        private static readonly HashSet<string> ShellProcessNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "explorer",
            "CryoTray",
            "SearchHost",
            "ShellExperienceHost",
            "StartMenuExperienceHost",
            "ApplicationFrameHost",
            "LockApp"
        };

        private readonly object _stateLock = new();
        private readonly Dictionary<uint, string> _reusableProcessMap = new(256);
        private Timer? _timer;
        private int _polling;
        private bool _pausedByAutopilot;
        private static bool _autoGameFullscreenLatched;
        private static int _autoBoostGpuHighTicks;
        public static bool IsAutoGameLatched => _autoGameFullscreenLatched;
        public static event Action? AutoGameSuiteChanged;

        private static readonly HashSet<string> IgnoredAutoBoostProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "chrome", "msedge", "firefox", "brave", "opera", "operagx", "vivaldi", "arc",
            "discord", "discordcanary", "discordptb", "telegram", "whatsapp", "slack", "teams",
            "vlc", "mpv", "mpc-hc", "mpc-hc64", "potplayer", "potplayermini64", "spotify",
            "obs64", "obs32", "streamlabs", "explorer", "dwm", "searchhost",
            "startmenuexperiencehost", "shellexperiencehost", "applicationframehost",
            "systemsettings", "taskmgr"
        };

        public static bool ToggleAutoGameSuite()
        {
            AppSettings s = SettingsService.Instance.Current;
            bool enable = !s.AutoGameSuiteActive;
            if (enable)
            {
                s.AutoGameSuiteBackup = new AutoGameSuiteSnapshot
                {
                    AutopilotEnabled = s.AutopilotEnabled,
                    AutopilotPauseOnFullscreen = s.AutopilotPauseOnFullscreen,
                    AutoStandbyPurgeEnabled = s.AutoStandbyPurgeEnabled,
                    AllowAutoPurgeDuringGames = s.AllowAutoPurgeDuringGames,
                    AutoBackgroundTrimDuringGamesEnabled = s.AutoBackgroundTrimDuringGamesEnabled
                };
                s.AutoGameSuiteActive = true;
                s.AutopilotEnabled = true;
                s.AutopilotPauseOnFullscreen = true;
                s.AutoStandbyPurgeEnabled = true;
                s.AllowAutoPurgeDuringGames = true;
                s.AutoBackgroundTrimDuringGamesEnabled = true;
                _autoBoostGpuHighTicks = 0;
            }
            else
            {
                s.AutoGameSuiteActive = false;
                _autoGameFullscreenLatched = false;
                _autoBoostGpuHighTicks = 0;
                if (s.AutoGameSuiteBackup is AutoGameSuiteSnapshot prev)
                {
                    s.AutopilotEnabled = prev.AutopilotEnabled;
                    s.AutopilotPauseOnFullscreen = prev.AutopilotPauseOnFullscreen;
                    s.AutoStandbyPurgeEnabled = prev.AutoStandbyPurgeEnabled;
                    s.AllowAutoPurgeDuringGames = prev.AllowAutoPurgeDuringGames;
                    s.AutoBackgroundTrimDuringGamesEnabled = prev.AutoBackgroundTrimDuringGamesEnabled;
                    s.AutoGameSuiteBackup = null;
                }
            }

            SettingsService.Instance.Save();
            AutoGameSuiteChanged?.Invoke();
            return s.AutoGameSuiteActive;
        }
        private bool _lastShouldPause;
        private bool _automationActive;
        private bool _previousWasCooling;
        private string? _previousProfileKey;
        private string? _appliedProfileKey;
        private AutomationTarget? _activeTarget;
        private AutopilotState _currentState = new(false, "", "", false);
        private bool _started;
        private bool _disposed;

        internal bool IsTimerRunningForTest
        {
            get
            {
                lock (_stateLock)
                {
                    return _timer != null;
                }
            }
        }

        public bool ShouldHoldPause
        {
            get
            {
                lock (_stateLock)
                {
                    return _pausedByAutopilot;
                }
            }
        }

        public bool IsPauseConditionActive
        {
            get
            {
                lock (_stateLock)
                {
                    return _lastShouldPause;
                }
            }
        }

        public AutopilotState CurrentState
        {
            get
            {
                lock (_stateLock)
                {
                    return _currentState;
                }
            }
        }

        public event Action<AutopilotState>? StateChanged;

        internal Func<bool>? ExternalPauseHoldCheck { get; set; }

        internal void TransferTimedPauseToAutopilot()
        {
            lock (_stateLock)
            {
                if (_lastShouldPause)
                {
                    _pausedByAutopilot = true;
                }
            }
        }

        private AutopilotService()
        {
        }

        public void Start()
        {
            bool shouldListen = false;
            lock (_stateLock)
            {
                if (_disposed || _started)
                {
                    return;
                }

                _started = true;
                shouldListen = true;
            }

            if (shouldListen)
            {
                SettingsService.Instance.SettingsChanged += OnSettingsChanged;
                SyncTimerWithSettings();
            }
        }

        public void Stop()
        {
            Timer? timer;
            lock (_stateLock)
            {
                _started = false;
                timer = _timer;
                _timer = null;
            }

            SettingsService.Instance.SettingsChanged -= OnSettingsChanged;
            timer?.Dispose();
        }

        private void OnSettingsChanged()
        {
            SyncTimerWithSettings();
        }

        internal void SyncTimerWithSettings()
        {
            bool enabled = SettingsService.Instance.Current.AutopilotEnabled;
            Timer? timerToDispose = null;
            bool needCleanupRestore = false;

            lock (_stateLock)
            {
                if (_disposed || !_started || !enabled)
                {
                    timerToDispose = _timer;
                    _timer = null;
                    if (!enabled && (_automationActive || _pausedByAutopilot || _lastShouldPause))
                    {
                        needCleanupRestore = true;
                    }
                }
                else if (_timer == null)
                {
                    _timer = new Timer(_ => Poll(), null, PollInterval, PollInterval);
                }
            }

            timerToDispose?.Dispose();
            if (needCleanupRestore)
            {
                Poll();
            }
        }

        private void Poll()
        {
            if (_disposed || Interlocked.Exchange(ref _polling, 1) != 0)
            {
                return;
            }

            try
            {
                Evaluate();
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Autopilot poll error: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _polling, 0);
            }
        }

        private void Evaluate()
        {
            var settings = SettingsService.Instance.Current;
            if (!settings.AutopilotEnabled)
            {
                if (IsAutomationActive())
                {
                    RestorePreviousProfile(settings);
                }

                lock (_stateLock)
                {
                    _pausedByAutopilot = false;
                    _lastShouldPause = false;
                }

                return;
            }

            var whitelist = settings.AutopilotWhitelist ?? new List<string>();
            bool hasWhitelist = false;
            for (int i = 0; i < whitelist.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(whitelist[i]))
                {
                    hasWhitelist = true;
                    break;
                }
            }

            // Skip full-system Toolhelp32 process enumeration when only the foreground HWND PID is needed.
            bool needFullProcessScan = hasWhitelist && !settings.AutopilotForegroundOnly;
            IReadOnlyDictionary<uint, string>? runningByPid = needFullProcessScan
                ? EnumerateProcessesByPidToolhelp32(_reusableProcessMap)
                : null;

            AutomationTarget? target = ResolveActiveTarget(
                settings, whitelist, runningByPid);

            if (target == null)
            {
                if (IsAutomationActive())
                {
                    RestorePreviousProfile(settings);
                }
                else
                {
                    lock (_stateLock)
                    {
                        _lastShouldPause = false;
                    }
                }

                return;
            }

            bool needsSwitch;
            lock (_stateLock)
            {
                needsSwitch = !_automationActive ||
                    _activeTarget == null ||
                    !TargetEquals(_activeTarget, target) ||
                    !string.Equals(_appliedProfileKey, target.ProfileKey, StringComparison.OrdinalIgnoreCase);

                if (needsSwitch && !_automationActive)
                {
                    var activeProfile = PowerPlanService.Instance.ActiveProfile;
                    _previousProfileKey = activeProfile?.Key;
                    _previousWasCooling = PowerPlanService.Instance.IsCoolingModeActive;
                    _automationActive = true;
                    _lastShouldPause = true;
                    _pausedByAutopilot = _previousWasCooling;
                }
                else if (needsSwitch)
                {
                    _lastShouldPause = true;
                }
            }

            if (!needsSwitch)
            {
                return;
            }

            if (!SwitchProfile(target.ProfileKey, settings))
            {
                return;
            }

            bool stateChanged;
            lock (_stateLock)
            {
                _activeTarget = target;
                _appliedProfileKey = target.ProfileKey;
                stateChanged = !_currentState.Equals(
                    new AutopilotState(
                        true, target.ProcessName, target.ProfileKey, target.IsGameMode, target.Actions));
                _currentState = new AutopilotState(
                    true, target.ProcessName, target.ProfileKey, target.IsGameMode, target.Actions);
            }

            if (stateChanged)
            {
                StateChanged?.Invoke(CurrentState);
            }
        }

        private bool IsAutomationActive()
        {
            lock (_stateLock)
            {
                return _automationActive;
            }
        }

        private void RestorePreviousProfile(AppSettings settings)
        {
            string? previousKey;
            bool previousCooling;
            lock (_stateLock)
            {
                previousKey = _previousProfileKey;
                previousCooling = _previousWasCooling;
                _automationActive = false;
                _activeTarget = null;
                _appliedProfileKey = null;
                _lastShouldPause = false;
                _pausedByAutopilot = false;
                _currentState = new AutopilotState(false, "", "", false);
            }

            bool externalHold = ExternalPauseHoldCheck?.Invoke() == true;
            if (previousCooling && externalHold)
            {
                SwitchProfile(settings.PreferredGamingProfile, settings);
            }
            else if (!string.IsNullOrWhiteSpace(previousKey))
            {
                SwitchProfile(previousKey, settings);
            }
            else if (previousCooling)
            {
                SetCoolingMode(true);
            }

            StateChanged?.Invoke(CurrentState);
        }

        internal static AutomationTarget? ResolveActiveTarget(
            AppSettings settings,
            IReadOnlyCollection<string> whitelist,
            IReadOnlyDictionary<uint, string>? processesByPid)
        {
            string? foreground = GetForegroundProcessName(processesByPid);
            IEnumerable<string> running = processesByPid != null
                ? processesByPid.Values
                : Array.Empty<string>();
            AutomationTarget? target = ResolveWhitelistTarget(
                settings, whitelist, foreground, running);
            if (target != null)
            {
                return target;
            }

            if (!settings.AutoGameSuiteActive)
            {
                _autoGameFullscreenLatched = false;
                _autoBoostGpuHighTicks = 0;
            }

            if (settings.AutopilotPauseOnFullscreen &&
                IsFullscreen3DOrBorderlessActive(processesByPid))
            {
                if (settings.AutoGameSuiteActive && !_autoGameFullscreenLatched)
                {
                    _autoGameFullscreenLatched = true;
                    AutoGameSuiteChanged?.Invoke();
                }

                return new AutomationTarget(
                    "", settings.PreferredGamingProfile, true);
            }

            if (settings.AutoGameSuiteActive && _autoGameFullscreenLatched)
            {
                return new AutomationTarget(
                    "", settings.PreferredGamingProfile, true);
            }

            // Detect windowed games when Auto Boost is active: GPU >= 30% for 3 consecutive ticks,
            // ignoring Windows shell, browsers, media players, and chat apps (e.g., Discord).
            if (settings.AutoGameSuiteActive && !string.IsNullOrWhiteSpace(foreground))
            {
                string fgNorm = NormalizeProcessName(foreground);
                bool ignored = ShellProcessNames.Contains(fgNorm) ||
                               IgnoredAutoBoostProcesses.Contains(fgNorm) ||
                               string.Equals(fgNorm, "cryotray", StringComparison.OrdinalIgnoreCase);
                double gpuLoad = HardwareMonitorService.Instance.CurrentSnapshot.GpuLoad;
                if (!ignored && double.IsFinite(gpuLoad) && gpuLoad >= 30.0)
                {
                    _autoBoostGpuHighTicks++;
                    if (_autoBoostGpuHighTicks >= 3)
                    {
                        _autoGameFullscreenLatched = true;
                        AutoGameSuiteChanged?.Invoke();
                        return new AutomationTarget(
                            "", settings.PreferredGamingProfile, true);
                    }
                }
                else
                {
                    _autoBoostGpuHighTicks = 0;
                }
            }

            return null;
        }

        internal static AutomationTarget? ResolveWhitelistTarget(
            AppSettings settings,
            IReadOnlyCollection<string> whitelist,
            string? foreground,
            IEnumerable<string> runningNames)
        {
            string? matchedProcess = null;
            string normalizedForeground = settings.AutopilotForegroundOnly
                ? NormalizeProcessName(foreground)
                : "";

            foreach (string entry in whitelist)
            {
                string normalized = NormalizeProcessName(entry);
                if (normalized.Length == 0)
                {
                    continue;
                }

                bool matches = false;
                if (settings.AutopilotForegroundOnly)
                {
                    matches = string.Equals(normalizedForeground, normalized, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    foreach (string candidate in runningNames)
                    {
                        if (string.Equals(candidate, normalized, StringComparison.OrdinalIgnoreCase))
                        {
                            matches = true;
                            break;
                        }
                    }
                }

                if (matches)
                {
                    matchedProcess = normalized;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(matchedProcess))
            {
                return null;
            }

            string profileKey = ResolveProfileKey(
                matchedProcess,
                settings.AutopilotAppProfiles,
                settings.PreferredGamingProfile,
                settings);
            AutopilotAppActionSetting? actions = ResolveAppActions(
                matchedProcess, settings.AutopilotAppActions);
            return new AutomationTarget(matchedProcess, profileKey, false, actions);
        }

        internal static AutopilotAppActionSetting? ResolveAppActions(
            string processName,
            IReadOnlyDictionary<string, AutopilotAppActionSetting>? actions)
        {
            if (actions == null || string.IsNullOrWhiteSpace(processName))
            {
                return null;
            }

            string normalized = NormalizeProcessName(processName);
            foreach (var pair in actions)
            {
                if (pair.Value == null || !pair.Value.HasAny)
                {
                    continue;
                }

                if (string.Equals(
                    NormalizeProcessName(pair.Key),
                    normalized,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Value;
                }
            }

            return null;
        }

        internal static string ResolveProfileKey(
            string processName,
            IReadOnlyDictionary<string, string>? profiles,
            string fallbackKey,
            AppSettings? settings = null)
        {
            string fallback = string.IsNullOrWhiteSpace(fallbackKey)
                ? PowerProfiles.BalancedKey
                : fallbackKey;

            if (profiles != null && !string.IsNullOrWhiteSpace(processName))
            {
                foreach (var pair in profiles)
                {
                    if (!string.Equals(
                        NormalizeProcessName(pair.Key),
                        NormalizeProcessName(processName),
                        StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (PowerProfiles.Resolve(pair.Value, settings) != null)
                    {
                        return pair.Value;
                    }
                }
            }

            return fallback;
        }

        private static bool TargetEquals(AutomationTarget left, AutomationTarget right)
        {
            string leftActions = left.Actions?.Signature ?? "";
            string rightActions = right.Actions?.Signature ?? "";
            return string.Equals(left.ProcessName, right.ProcessName, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(left.ProfileKey, right.ProfileKey, StringComparison.OrdinalIgnoreCase) &&
                   left.IsGameMode == right.IsGameMode &&
                   string.Equals(leftActions, rightActions, StringComparison.Ordinal);
        }

        private static string? GetForegroundProcessName(
            IReadOnlyDictionary<uint, string>? processesByPid)
        {
            IntPtr fgWindow = NativeMethods.GetForegroundWindow();
            if (fgWindow == IntPtr.Zero)
            {
                return null;
            }

            _ = NativeMethods.GetWindowThreadProcessId(fgWindow, out uint fgPid);
            if (fgPid == 0 || fgPid == (uint)Environment.ProcessId)
            {
                return null;
            }

            if (processesByPid != null)
            {
                return processesByPid.TryGetValue(fgPid, out string? processName)
                    ? processName
                    : null;
            }

            return TryGetProcessNameByPid(fgPid);
        }

        /// <summary>Resolves a process name directly from its PID without taking a full Toolhelp32 snapshot.</summary>
        internal static unsafe string? TryGetProcessNameByPid(uint pid)
        {
            if (pid == 0)
            {
                return null;
            }

            IntPtr hProcess = NativeMethods.OpenProcess(
                NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
                false,
                pid);
            if (hProcess == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                char* buffer = stackalloc char[260];
                uint size = 260;
                if (!NativeMethods.QueryFullProcessImageNameW(hProcess, 0, buffer, ref size) || size == 0)
                {
                    return null;
                }

                return NormalizeProcessName(new string(buffer, 0, (int)size));
            }
            finally
            {
                NativeMethods.CloseHandle(hProcess);
            }
        }

        private static bool SwitchProfile(string profileKey, AppSettings settings)
        {
            PowerProfileDefinition? profile = PowerProfiles.Resolve(profileKey, settings);
            if (profile == null)
            {
                profile = PowerProfiles.GetGaming(settings.PreferredGamingProfile, settings);
            }

            var application = System.Windows.Application.Current;
            if (application?.Dispatcher != null && !application.Dispatcher.CheckAccess())
            {
                application.Dispatcher.BeginInvoke(new Action(() =>
                {
                    PowerPlanService.Instance.SwitchToProfile(profile);
                }));
                return true;
            }

            return PowerPlanService.Instance.SwitchToProfile(profile);
        }

        private static void SetCoolingMode(bool enable)
        {
            var application = System.Windows.Application.Current;
            if (application?.Dispatcher != null && !application.Dispatcher.CheckAccess())
            {
                application.Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (PowerPlanService.Instance.IsCoolingModeActive != enable)
                    {
                        PowerPlanService.Instance.SetCoolingMode(enable);
                    }
                }));
                return;
            }

            if (PowerPlanService.Instance.IsCoolingModeActive != enable)
            {
                PowerPlanService.Instance.SetCoolingMode(enable);
            }
        }

        private static bool IsAnyWhitelistedProcessRunning(
            IReadOnlyCollection<string> whitelist,
            IEnumerable<string> runningNames)
        {
            var targets = whitelist
                .Select(NormalizeProcessName)
                .Where(name => name.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (targets.Count == 0)
            {
                return false;
            }

            foreach (string processName in runningNames)
            {
                if (targets.Contains(processName))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsWhitelistedProcessName(
            string? processName,
            IReadOnlyCollection<string> whitelist)
        {
            string normalized = NormalizeProcessName(processName);
            if (normalized.Length == 0)
            {
                return false;
            }

            foreach (string entry in whitelist)
            {
                if (string.Equals(
                    NormalizeProcessName(entry),
                    normalized,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool IsWhitelistedForegroundProcess(
            IReadOnlyCollection<string> whitelist,
            IReadOnlyDictionary<uint, string> processesByPid)
        {
            string? foreground = GetForegroundProcessName(processesByPid);
            return IsWhitelistedProcessName(foreground, whitelist);
        }

        /// <summary>Enumerates running process names keyed by PID with a single Toolhelp32 kernel snapshot.</summary>
        internal static Dictionary<uint, string> EnumerateProcessesByPidToolhelp32(
            Dictionary<uint, string>? reusableResult = null)
        {
            Dictionary<uint, string> result;
            if (reusableResult != null)
            {
                reusableResult.Clear();
                result = reusableResult;
            }
            else
            {
                result = new Dictionary<uint, string>();
            }
            IntPtr snapshot = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
            if (snapshot == IntPtr.Zero || snapshot == NativeMethods.INVALID_HANDLE_VALUE)
            {
                return result;
            }

            try
            {
                var entry = new NativeMethods.PROCESSENTRY32W
                {
                    dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>()
                };

                if (!NativeMethods.Process32FirstW(snapshot, ref entry))
                {
                    return result;
                }

                uint currentPid = (uint)Environment.ProcessId;
                do
                {
                    if (entry.th32ProcessID != 0 && entry.th32ProcessID != currentPid)
                    {
                        string normalized = NormalizeProcessName(entry.szExeFile);
                        if (!string.IsNullOrEmpty(normalized))
                        {
                            result[entry.th32ProcessID] = normalized;
                        }
                    }
                }
                while (NativeMethods.Process32NextW(snapshot, ref entry));
            }
            finally
            {
                NativeMethods.CloseHandle(snapshot);
            }

            return result;
        }

        /// <summary>Finds the parent process name (e.g., launcher) for the given running child process name.</summary>
        internal static string? TryGetParentProcessName(string? childProcessName)
        {
            string target = NormalizeProcessName(childProcessName);
            if (string.IsNullOrEmpty(target))
            {
                return null;
            }

            IntPtr snapshot = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
            if (snapshot == IntPtr.Zero || snapshot == NativeMethods.INVALID_HANDLE_VALUE)
            {
                return null;
            }

            try
            {
                var entry = new NativeMethods.PROCESSENTRY32W
                {
                    dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>()
                };

                if (!NativeMethods.Process32FirstW(snapshot, ref entry))
                {
                    return null;
                }

                uint parentPid = 0;
                var namesByPid = new Dictionary<uint, string>();
                do
                {
                    if (entry.th32ProcessID == 0)
                    {
                        continue;
                    }

                    string normalized = NormalizeProcessName(entry.szExeFile);
                    if (!string.IsNullOrEmpty(normalized))
                    {
                        namesByPid[entry.th32ProcessID] = normalized;
                        if (parentPid == 0 && string.Equals(normalized, target, StringComparison.OrdinalIgnoreCase))
                        {
                            parentPid = entry.th32ParentProcessID;
                        }
                    }
                }
                while (NativeMethods.Process32NextW(snapshot, ref entry));

                if (parentPid > 4 && namesByPid.TryGetValue(parentPid, out string? parentName))
                {
                    return parentName;
                }
            }
            finally
            {
                NativeMethods.CloseHandle(snapshot);
            }

            return null;
        }

        /// <summary>Detects exclusive Direct3D fullscreen or borderless fullscreen non-shell windows.</summary>
        internal static bool IsFullscreen3DOrBorderlessActive(IReadOnlyDictionary<uint, string>? processesByPid = null)
        {
            int state = 0;
            bool hasNotificationState = NativeMethods.SHQueryUserNotificationState(out state) == 0;
            if (hasNotificationState && state == NativeMethods.QUNS_RUNNING_D3D_FULL_SCREEN)
            {
                return true;
            }

            IntPtr fgWindow = NativeMethods.GetForegroundWindow();
            if (fgWindow == IntPtr.Zero)
            {
                return false;
            }

            _ = NativeMethods.GetWindowThreadProcessId(fgWindow, out uint fgPid);
            if (fgPid == 0 || fgPid == (uint)Environment.ProcessId)
            {
                return false;
            }

            string? procName = processesByPid != null
                ? (processesByPid.TryGetValue(fgPid, out string? mapped) ? mapped : null)
                : TryGetProcessNameByPid(fgPid);
            if (procName != null && ShellProcessNames.Contains(procName))
            {
                return false;
            }

            if (hasNotificationState &&
                (state == NativeMethods.QUNS_BUSY || state == NativeMethods.QUNS_PRESENTATION_MODE))
            {
                return true;
            }

            if (!NativeMethods.GetWindowRect(fgWindow, out var rect))
            {
                return false;
            }

            if (!WindowPlacementHelper.TryGetMonitorBoundsFromWindow(fgWindow, out var bounds))
            {
                return false;
            }

            return rect.Left <= bounds.Left + 2 &&
                   rect.Top <= bounds.Top + 2 &&
                   rect.Right >= bounds.Right - 2 &&
                   rect.Bottom >= bounds.Bottom - 2;
        }

        private static string NormalizeProcessName(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "";
            }

            try
            {
                return Path.GetFileNameWithoutExtension(value.Trim());
            }
            catch (ArgumentException)
            {
                return "";
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Stop();
        }
    }
}
