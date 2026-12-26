using System;
using System.Threading;
using System.Threading.Tasks;
using CryoTray.Models;

namespace CryoTray.Services
{
    /// <summary>
    /// Coordinates one-click Game Ready Mode: switches to the configured Gaming power plan,
    /// performs a one-shot Standby RAM flush, and holds 0.5 ms NT timer resolution until disabled.
    /// Runtime-only state resets cleanly on exit.
    /// </summary>
    public sealed class GameReadyService
    {
        private static readonly Lazy<GameReadyService> LazyInstance = new(() => new GameReadyService());
        public static GameReadyService Instance => LazyInstance.Value;

        private readonly object _sync = new();
        private bool _isActive;
        private bool _pausedTrimByGameReady;
        private string? _previousProfileKey;

        public event Action<bool>? StateChanged;

        private GameReadyService()
        {
        }

        public bool IsActive
        {
            get
            {
                lock (_sync)
                {
                    return _isActive;
                }
            }
        }

        public string? PreviousProfileKey
        {
            get
            {
                lock (_sync)
                {
                    return _previousProfileKey;
                }
            }
        }

        public void Toggle() => SetActive(!IsActive);

        public void SetActive(bool active, bool triggerRamSweep = true)
        {
            PowerProfileDefinition? switchTarget = null;
            string? restoreKey = null;
            bool stateChanged = false;

            lock (_sync)
            {
                if (_isActive == active)
                {
                    return;
                }

                var settings = SettingsService.Instance.Current;
                if (active)
                {
                    _previousProfileKey = PowerPlanService.Instance.ActiveProfile?.Key;
                    _isActive = true;
                    stateChanged = true;
                    switchTarget = ResolveTargetProfile(settings);
                    if (settings.AutoPauseBgTrimInGameReady && !StandbyPurgeService.Instance.IsSessionTrimPaused)
                    {
                        _pausedTrimByGameReady = true;
                        StandbyPurgeService.Instance.SetSessionTrimPaused(true);
                    }
                }
                else
                {
                    _isActive = false;
                    stateChanged = true;
                    restoreKey = ResolveRestoreProfileKey(
                        AutopilotService.Instance.CurrentState.IsActive,
                        _previousProfileKey,
                        settings);
                    _previousProfileKey = null;
                    if (_pausedTrimByGameReady)
                    {
                        _pausedTrimByGameReady = false;
                        StandbyPurgeService.Instance.SetSessionTrimPaused(false);
                    }
                }
            }

            if (stateChanged)
            {
                StateChanged?.Invoke(active);
            }

            var targetSettings = SettingsService.Instance.Current;
            if (active && switchTarget != null)
            {
                PowerProfileDefinition chosen = switchTarget;
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Info,
                    "profile",
                    "Activity_GameReadyOn",
                    chosen.SchemeName);

                _ = Task.Run(async () =>
                {
                    try
                    {
                        PowerPlanService.Instance.SwitchToProfile(chosen);
                    }
                    catch
                    {
                    }

                    if (triggerRamSweep)
                    {
                        try
                        {
                            await MemoryOptimizerService.Instance.OptimizeAsync(
                                MemoryOptimizationTrigger.Manual,
                                CancellationToken.None,
                                overrideFreeWorkingSets: false,
                                overrideClearStandby: true).ConfigureAwait(false);
                        }
                        catch
                        {
                        }
                    }
                });
            }
            else if (!active)
            {
                ActivityLogService.Instance.Record(
                    ActivitySeverity.Info,
                    "profile",
                    "Activity_GameReadyOff");

                if (!string.IsNullOrWhiteSpace(restoreKey))
                {
                    PowerProfileDefinition? restoreProfile = PowerProfiles.Resolve(restoreKey, targetSettings);
                    if (restoreProfile != null)
                    {
                        _ = Task.Run(() =>
                        {
                            try
                            {
                                PowerPlanService.Instance.SwitchToProfile(restoreProfile);
                            }
                            catch
                            {
                            }
                        });
                    }
                }
            }
        }

        /// <summary>Synchronously clears Game Ready state and restores prior plan on shutdown.</summary>
        public void ReleaseForExit()
        {
            string? restoreKey = null;
            bool wasActive;

            lock (_sync)
            {
                wasActive = _isActive;
                if (wasActive)
                {
                    _isActive = false;
                    restoreKey = ResolveRestoreProfileKey(
                        AutopilotService.Instance.CurrentState.IsActive,
                        _previousProfileKey,
                        SettingsService.Instance.Current);
                }
                _previousProfileKey = null;
                if (_pausedTrimByGameReady)
                {
                    _pausedTrimByGameReady = false;
                    StandbyPurgeService.Instance.SetSessionTrimPaused(false);
                }
            }

            if (!wasActive)
            {
                return;
            }

            StateChanged?.Invoke(false);

            if (!string.IsNullOrWhiteSpace(restoreKey))
            {
                PowerProfileDefinition? restoreProfile = PowerProfiles.Resolve(
                    restoreKey, SettingsService.Instance.Current);
                if (restoreProfile != null)
                {
                    try
                    {
                        PowerPlanService.Instance.SwitchToProfile(restoreProfile);
                    }
                    catch
                    {
                    }
                }
            }
        }

        internal static PowerProfileDefinition ResolveTargetProfile(AppSettings? settings)
        {
            string? preferred = settings?.PreferredGamingProfile;
            if (!string.IsNullOrWhiteSpace(preferred))
            {
                PowerProfileDefinition? resolved = PowerProfiles.Resolve(preferred, settings);
                if (resolved != null && !resolved.IsCooling)
                {
                    return resolved;
                }
            }

            return PowerProfiles.GamingHighProfile;
        }

        internal static string? ResolveRestoreProfileKey(
            bool isAutopilotActive,
            string? previousProfileKey,
            AppSettings? settings)
        {
            if (isAutopilotActive || string.IsNullOrWhiteSpace(previousProfileKey))
            {
                return null;
            }

            return PowerProfiles.Resolve(previousProfileKey, settings)?.Key;
        }
    }
}
