using System;
using System.Diagnostics;
using System.Runtime;
using System.Threading;

namespace CryoTray.Services
{
    /// <summary>
    /// Coalesces working-set trims into a single off-UI pass once burst UI/background work
    /// settles. Runs a compacting full GC only when the managed heap exceeds threshold or
    /// grew meaningfully; otherwise performs a fast native EmptyWorkingSet call.
    /// </summary>
    public sealed class MemoryTrimService
    {
        public static readonly TimeSpan DefaultDelay = TimeSpan.FromSeconds(1.5);
        public static readonly TimeSpan LoadedDelay = TimeSpan.FromSeconds(3.5);
        public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(2.5);
        public static readonly TimeSpan InteractionCooldown = TimeSpan.FromMilliseconds(1200);
        public static readonly TimeSpan MinDeactivatedInterval = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan IdleMonitorInterval = TimeSpan.FromMinutes(5);
        public const long IdleWorkingSetThresholdBytes = 26L * 1024L * 1024L;
        public const long IdleCalmWorkingSetBytes = 20L * 1024L * 1024L;
        public const int IdleCalmChecksBeforePause = 3;
        public const long ManagedHeapCompactionThresholdBytes = 24L * 1024L * 1024L;
        public const long MinManagedHeapGrowthForGcBytes = 4L * 1024L * 1024L;

        private static MemoryTrimService? _instance;
        public static MemoryTrimService Instance => _instance ??= new MemoryTrimService();

        private readonly object _lock = new();
        private Timer? _debounceTimer;
        private Timer? _idleMonitorTimer;
        private Func<bool>? _idleCanTrimPredicate;
        private Func<long>? _idleWorkingSetProvider;
        private int _trimInFlight;
        private long _lastTrimCompletedTimestamp;
        private long _suppressUntilTimestamp;
        private long _lastManagedHeapBytes;
        private long _trimCount;
        private long _lastTrimSavedBytes;
        private long _totalTrimSavedBytes;
        private int _consecutiveCalmChecks;
        private bool _idleMonitorPaused;
        private bool _hasPendingTrim;
        private bool _shuttingDown;
        private int _pendingGeneration;

        public long TrimCount => Interlocked.Read(ref _trimCount);
        public long LastTrimSavedBytes => Interlocked.Read(ref _lastTrimSavedBytes);
        public long TotalTrimSavedBytes => Interlocked.Read(ref _totalTrimSavedBytes);

        /// <summary>
        /// Temporarily defers working-set trims during brief UI bursts (such as tab switches)
        /// without blocking trims for the full lifetime of open windows.
        /// </summary>
        public void PauseForInteraction(TimeSpan? duration = null)
        {
            TimeSpan effective = duration ?? InteractionCooldown;
            if (effective <= TimeSpan.Zero)
            {
                return;
            }

            long untilTimestamp = Stopwatch.GetTimestamp() + (long)(effective.TotalSeconds * Stopwatch.Frequency);
            while (true)
            {
                long current = Interlocked.Read(ref _suppressUntilTimestamp);
                if (untilTimestamp <= current)
                {
                    break;
                }

                if (Interlocked.CompareExchange(ref _suppressUntilTimestamp, untilTimestamp, current) == current)
                {
                    break;
                }
            }

            lock (_lock)
            {
                if (_shuttingDown || !_hasPendingTrim || _debounceTimer == null)
                {
                    return;
                }

                long remaining = Interlocked.Read(ref _suppressUntilTimestamp) - Stopwatch.GetTimestamp();
                if (remaining <= 0)
                {
                    return;
                }

                TimeSpan pushedDelay = TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency)
                    + TimeSpan.FromMilliseconds(100);
                ++_pendingGeneration;
                _debounceTimer.Change(pushedDelay, Timeout.InfiniteTimeSpan);
            }
        }

        internal Action? TrimExecutorForTest { get; set; }
        internal int ScheduledCountForTest { get; private set; }
        internal int ExecutedCountForTest { get; private set; }

        private MemoryTrimService()
        {
        }

        public bool HasPendingTrim
        {
            get
            {
                lock (_lock)
                {
                    return _hasPendingTrim;
                }
            }
        }

        public void ScheduleTrim(TimeSpan? delay = null, bool skipIfRecentlyTrimmed = false)
        {
            if (skipIfRecentlyTrimmed)
            {
                long lastTs = Interlocked.Read(ref _lastTrimCompletedTimestamp);
                if (lastTs > 0 && Stopwatch.GetElapsedTime(lastTs) < MinDeactivatedInterval)
                {
                    return;
                }
            }

            TimeSpan effectiveDelay = delay ?? DefaultDelay;
            if (effectiveDelay < TimeSpan.FromMilliseconds(50))
            {
                effectiveDelay = TimeSpan.FromMilliseconds(50);
            }

            lock (_lock)
            {
                if (_shuttingDown)
                {
                    return;
                }

                ScheduledCountForTest++;
                ++_pendingGeneration;
                _hasPendingTrim = true;
                if (_debounceTimer == null)
                {
                    _debounceTimer = new Timer(OnTimerElapsed, null, effectiveDelay, Timeout.InfiniteTimeSpan);
                }
                else
                {
                    _debounceTimer.Change(effectiveDelay, Timeout.InfiniteTimeSpan);
                }
            }
        }

        public void CancelPending(bool shuttingDown = false)
        {
            Timer? timer = null;
            Timer? idleTimer = null;
            lock (_lock)
            {
                _pendingGeneration++;
                _hasPendingTrim = false;
                if (shuttingDown)
                {
                    _shuttingDown = true;
                    timer = _debounceTimer;
                    _debounceTimer = null;
                    idleTimer = _idleMonitorTimer;
                    _idleMonitorTimer = null;
                    _idleCanTrimPredicate = null;
                    _idleWorkingSetProvider = null;
                    _idleMonitorPaused = false;
                }
                else
                {
                    _debounceTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                }
            }

            timer?.Dispose();
            idleTimer?.Dispose();
        }

        public static bool ShouldTrimIdleWorkingSet(long workingSetBytes, bool isInteractive) =>
            !isInteractive && workingSetBytes > IdleWorkingSetThresholdBytes;

        public void StartIdleMonitor(Func<bool> canTrimPredicate, Func<long>? workingSetProvider = null)
        {
            lock (_lock)
            {
                if (_shuttingDown)
                {
                    return;
                }

                _idleCanTrimPredicate = canTrimPredicate;
                _idleWorkingSetProvider = workingSetProvider ?? ReadCurrentProcessWorkingSetBytes;
                _consecutiveCalmChecks = 0;
                _idleMonitorPaused = false;
                if (_idleMonitorTimer == null)
                {
                    _idleMonitorTimer = new Timer(OnIdleMonitorElapsed, null, IdleMonitorInterval, IdleMonitorInterval);
                }
                else
                {
                    _idleMonitorTimer.Change(IdleMonitorInterval, IdleMonitorInterval);
                }
            }
        }

        public void ResumeIdleMonitor()
        {
            lock (_lock)
            {
                if (_shuttingDown || !_idleMonitorPaused || _idleMonitorTimer == null)
                {
                    return;
                }

                _consecutiveCalmChecks = 0;
                _idleMonitorPaused = false;
                _idleMonitorTimer.Change(IdleMonitorInterval, IdleMonitorInterval);
            }
        }

        private void OnIdleMonitorElapsed(object? state)
        {
            Func<bool>? predicate;
            Func<long>? wsProvider;
            lock (_lock)
            {
                if (_shuttingDown)
                {
                    return;
                }

                predicate = _idleCanTrimPredicate;
                wsProvider = _idleWorkingSetProvider;
            }

            try
            {
                if (predicate == null || !predicate())
                {
                    return;
                }

                long ws = wsProvider != null ? wsProvider() : ReadCurrentProcessWorkingSetBytes();
                if (ShouldTrimIdleWorkingSet(ws, isInteractive: false))
                {
                    lock (_lock)
                    {
                        _consecutiveCalmChecks = 0;
                    }

                    ScheduleTrim(TimeSpan.FromMilliseconds(250), skipIfRecentlyTrimmed: true);
                    return;
                }

                if (ws > 0 && ws < IdleCalmWorkingSetBytes)
                {
                    lock (_lock)
                    {
                        if (++_consecutiveCalmChecks >= IdleCalmChecksBeforePause && _idleMonitorTimer != null)
                        {
                            _idleMonitorPaused = true;
                            _idleMonitorTimer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
                        }
                    }
                }
                else
                {
                    lock (_lock)
                    {
                        _consecutiveCalmChecks = 0;
                    }
                }
            }
            catch
            {
            }
        }

        private static long ReadCurrentProcessWorkingSetBytes() =>
            NativeProcessMemory.TryGetWorkingSetBytes((uint)Environment.ProcessId, out long ws)
                ? ws
                : 0;

        internal void ResetForTest()
        {
            CancelPending(shuttingDown: false);
            Interlocked.Exchange(ref _suppressUntilTimestamp, 0);
            Interlocked.Exchange(ref _lastTrimCompletedTimestamp, 0);
            Interlocked.Exchange(ref _lastManagedHeapBytes, 0);
            Interlocked.Exchange(ref _trimCount, 0);
            Interlocked.Exchange(ref _lastTrimSavedBytes, 0);
            Interlocked.Exchange(ref _totalTrimSavedBytes, 0);
            lock (_lock)
            {
                _shuttingDown = false;
                _consecutiveCalmChecks = 0;
                _idleMonitorPaused = false;
                ScheduledCountForTest = 0;
                ExecutedCountForTest = 0;
            }
            TrimExecutorForTest = null;
        }

        private void OnTimerElapsed(object? state)
        {
            lock (_lock)
            {
                if (_shuttingDown || !_hasPendingTrim)
                {
                    return;
                }

                _hasPendingTrim = false;
            }

            ExecuteTrimCore();
        }

        private void ExecuteTrimCore()
        {
            if (Volatile.Read(ref _trimInFlight) != 0 || IsShuttingDown())
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _trimInFlight, 1, 0) != 0)
            {
                return;
            }

            try
            {
                if (IsShuttingDown())
                {
                    return;
                }

                long remaining = Interlocked.Read(ref _suppressUntilTimestamp) - Stopwatch.GetTimestamp();
                if (remaining > 0)
                {
                    ScheduleTrim(TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency)
                        + TimeSpan.FromMilliseconds(100));
                    return;
                }

                ExecutedCountForTest++;
                Interlocked.Exchange(ref _lastTrimCompletedTimestamp, Stopwatch.GetTimestamp());
                Action? custom = TrimExecutorForTest;
                if (custom != null)
                {
                    custom();
                    return;
                }

                long beforeWs = ReadCurrentProcessWorkingSetBytes();
                long currentHeap = GC.GetTotalMemory(forceFullCollection: false);
                long previousHeap = Interlocked.Read(ref _lastManagedHeapBytes);
                bool shouldCollect = currentHeap >= ManagedHeapCompactionThresholdBytes ||
                    currentHeap - previousHeap >= MinManagedHeapGrowthForGcBytes;

                if (shouldCollect)
                {
                    GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    if (IsShuttingDown())
                    {
                        return;
                    }

                    Interlocked.Exchange(ref _lastManagedHeapBytes, GC.GetTotalMemory(forceFullCollection: false));
                }

                NativeProcessMemory.TryEmptyCurrentWorkingSet();
                long afterWs = ReadCurrentProcessWorkingSetBytes();
                long saved = beforeWs > afterWs ? beforeWs - afterWs : 0;

                Interlocked.Increment(ref _trimCount);
                Interlocked.Exchange(ref _lastTrimSavedBytes, saved);
                if (saved > 0)
                {
                    Interlocked.Add(ref _totalTrimSavedBytes, saved);
                }

                Interlocked.Exchange(ref _lastTrimCompletedTimestamp, Stopwatch.GetTimestamp());
            }
            catch
            {
            }
            finally
            {
                Volatile.Write(ref _trimInFlight, 0);
            }
        }

        private bool IsShuttingDown()
        {
            lock (_lock)
            {
                return _shuttingDown;
            }
        }
    }
}
