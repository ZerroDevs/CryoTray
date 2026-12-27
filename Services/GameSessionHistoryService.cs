using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using CryoTray.Models;

namespace CryoTray.Services
{
    public sealed class GameSessionRecord
    {
        public string GameName { get; set; } = "";
        public DateTime EndedUtc { get; set; } = DateTime.UtcNow;
        public double DurationMinutes { get; set; }
        public double AvgCpuTempC { get; set; }
        public double MaxCpuTempC { get; set; }
        public double AvgGpuTempC { get; set; }
        public double MaxGpuTempC { get; set; }
        public double MaxSharedVramMb { get; set; }
        public ulong MinFreeRamBytes { get; set; }
        public ulong RamFreedBytes { get; set; }
        public long CleanupCount { get; set; }
        public long SkippedTrimCount { get; set; }
    }

    /// <summary>
    /// Ultra-lightweight store for recent completed game sessions.
    /// Zero background timers or polling; subscribes to existing telemetry only while a game runs
    /// and writes a single small JSON file once when the game exits.
    /// </summary>
    public sealed class GameSessionHistoryService
    {
        public const int MaxSessions = 10;
        public const int MinAllowedSessions = 3;
        public const int MaxAllowedSessions = 200;

        public static int CurrentMaxSessions
        {
            get
            {
                try
                {
                    int val = SettingsService.Instance.Current.MaxSavedGameSessions;
                    return Math.Clamp(val > 0 ? val : MaxSessions, MinAllowedSessions, MaxAllowedSessions);
                }
                catch
                {
                    return MaxSessions;
                }
            }
        }
        private static readonly UTF8Encoding Utf8NoBom = new(false);
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = false
        };

        private static GameSessionHistoryService? _instance;
        public static GameSessionHistoryService Instance => _instance ??= new GameSessionHistoryService();

        private readonly object _lock = new();
        private readonly List<GameSessionRecord> _sessions = new(MaxSessions);
        private readonly string _folder;
        private readonly string _filePath;

        private bool _tracking;
        private string _activeGame = "";
        private double _cpuTempSum;
        private int _cpuTempCount;
        private double _cpuTempMax;
        private double _gpuTempSum;
        private int _gpuTempCount;
        private double _gpuTempMax;
        private double _sharedVramMaxMb;

        public event Action? Changed;

        private GameSessionHistoryService()
        {
            _folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CryoTray");
            _filePath = Path.Combine(_folder, "game-sessions.json");
            Load();
        }

        internal GameSessionHistoryService(string folder)
        {
            _folder = folder;
            _filePath = Path.Combine(_folder, "game-sessions.json");
            Load();
        }

        public void BeginSession(string gameName)
        {
            bool subscribe = false;
            lock (_lock)
            {
                _activeGame = string.IsNullOrWhiteSpace(gameName) ? "Game" : gameName.Trim();
                _cpuTempSum = 0;
                _cpuTempCount = 0;
                _cpuTempMax = 0;
                _gpuTempSum = 0;
                _gpuTempCount = 0;
                _gpuTempMax = 0;
                _sharedVramMaxMb = 0;
                if (!_tracking)
                {
                    _tracking = true;
                    subscribe = true;
                }
            }

            if (subscribe)
            {
                HardwareMonitorService.Instance.TelemetryUpdated += OnTelemetryUpdated;
            }
        }

        public double CurrentPeakSharedVramMb
        {
            get
            {
                lock (_lock)
                {
                    return _sharedVramMaxMb;
                }
            }
        }

        public void EndSession(double durationMinutes, ulong minFreeRamBytes, ulong ramFreedBytes, long cleanupCount)
            => EndSession(durationMinutes, minFreeRamBytes, ramFreedBytes, cleanupCount, 0);

        public void EndSession(double durationMinutes, ulong minFreeRamBytes, ulong ramFreedBytes, long cleanupCount, long skippedTrimCount)
        {
            bool unsubscribe = false;
            GameSessionRecord? record = null;

            lock (_lock)
            {
                if (_tracking)
                {
                    _tracking = false;
                    unsubscribe = true;
                }

                if (durationMinutes >= 0.5)
                {
                    record = new GameSessionRecord
                    {
                        GameName = string.IsNullOrWhiteSpace(_activeGame) ? "Game" : _activeGame,
                        EndedUtc = DateTime.UtcNow,
                        DurationMinutes = Math.Round(durationMinutes, 1),
                        AvgCpuTempC = _cpuTempCount > 0 ? Math.Round(_cpuTempSum / _cpuTempCount, 1) : 0,
                        MaxCpuTempC = Math.Round(_cpuTempMax, 1),
                        AvgGpuTempC = _gpuTempCount > 0 ? Math.Round(_gpuTempSum / _gpuTempCount, 1) : 0,
                        MaxGpuTempC = Math.Round(_gpuTempMax, 1),
                        MaxSharedVramMb = Math.Round(_sharedVramMaxMb, 0),
                        MinFreeRamBytes = minFreeRamBytes,
                        RamFreedBytes = ramFreedBytes,
                        CleanupCount = cleanupCount,
                        SkippedTrimCount = skippedTrimCount
                    };

                    int limit = CurrentMaxSessions;
                    _sessions.Insert(0, record);
                    if (_sessions.Count > limit)
                    {
                        _sessions.RemoveRange(limit, _sessions.Count - limit);
                    }

                    SaveLocked();
                }

                _activeGame = "";
            }

            if (unsubscribe)
            {
                HardwareMonitorService.Instance.TelemetryUpdated -= OnTelemetryUpdated;
            }

            if (record != null)
            {
                Changed?.Invoke();
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _sessions.Clear();
                try
                {
                    if (File.Exists(_filePath))
                    {
                        File.Delete(_filePath);
                    }
                }
                catch
                {
                }
            }

            Changed?.Invoke();
        }

        public IReadOnlyList<GameSessionRecord> GetRecentSessions()
        {
            lock (_lock)
            {
                return _sessions.Count == 0 ? Array.Empty<GameSessionRecord>() : _sessions.ToArray();
            }
        }

        public void ApplyMaxSessions(int limit)
        {
            int clamped = Math.Clamp(limit, MinAllowedSessions, MaxAllowedSessions);
            bool changed = false;
            lock (_lock)
            {
                if (_sessions.Count > clamped)
                {
                    _sessions.RemoveRange(clamped, _sessions.Count - clamped);
                    SaveLocked();
                    changed = true;
                }
            }

            if (changed)
            {
                Changed?.Invoke();
            }
        }

        public static string FormatSessionSummary(GameSessionRecord s)
        {
            string cpu = s.MaxCpuTempC > 0
                ? $"CPU {s.AvgCpuTempC:0}/{s.MaxCpuTempC:0}°C"
                : "CPU --";
            string gpu = s.MaxGpuTempC > 0
                ? $"GPU {s.AvgGpuTempC:0}/{s.MaxGpuTempC:0}°C"
                : "GPU --";
            string minFree = s.MinFreeRamBytes > 0
                ? MemoryTelemetryService.FormatBytes(s.MinFreeRamBytes)
                : "--";
            string freed = MemoryTelemetryService.FormatBytes(s.RamFreedBytes);
            string dur = s.DurationMinutes.ToString("0.0", CultureInfo.InvariantCulture);
            string shared = s.MaxSharedVramMb >= 64
                ? (s.MaxSharedVramMb >= 1024
                    ? $" | SharedPeak {s.MaxSharedVramMb / 1024.0:0.0}G"
                    : $" | SharedPeak {Math.Round(s.MaxSharedVramMb)}M")
                : "";

            string skipText = s.SkippedTrimCount > 0 ? $" / {s.SkippedTrimCount} skip" : "";
            return $"• {s.GameName} · {dur}m | {cpu} | {gpu} | MinAvail {minFree} | Freed {freed} ({s.CleanupCount}x{skipText}){shared}";
        }

        public string FormatRecentSummary()
        {
            IReadOnlyList<GameSessionRecord> items = GetRecentSessions();
            if (items.Count == 0)
            {
                return "";
            }

            var sb = new StringBuilder();
            for (int i = 0; i < items.Count; i++)
            {
                if (i > 0)
                {
                    sb.AppendLine();
                }

                sb.Append(FormatSessionSummary(items[i]));
            }

            return sb.ToString();
        }

        private void OnTelemetryUpdated(HardwareSnapshot snap)
        {
            lock (_lock)
            {
                if (!_tracking)
                {
                    return;
                }

                if (double.IsFinite(snap.CpuTemp) && snap.CpuTemp > 0)
                {
                    double t = snap.CpuTemp;
                    _cpuTempSum += t;
                    _cpuTempCount++;
                    if (t > _cpuTempMax)
                    {
                        _cpuTempMax = t;
                    }
                }

                if (double.IsFinite(snap.GpuTemp) && snap.GpuTemp > 0)
                {
                    double t = snap.GpuTemp;
                    _gpuTempSum += t;
                    _gpuTempCount++;
                    if (t > _gpuTempMax)
                    {
                        _gpuTempMax = t;
                    }
                }

                if (snap.GpuVramSharedUsedMb.HasValue && double.IsFinite(snap.GpuVramSharedUsedMb.Value) && snap.GpuVramSharedUsedMb.Value > _sharedVramMaxMb)
                {
                    _sharedVramMaxMb = snap.GpuVramSharedUsedMb.Value;
                }
            }
        }

        private void Load()
        {
            lock (_lock)
            {
                try
                {
                    if (!File.Exists(_filePath))
                    {
                        return;
                    }

                    string json = File.ReadAllText(_filePath, Utf8NoBom);
                    var loaded = JsonSerializer.Deserialize<List<GameSessionRecord>>(json);
                    if (loaded == null)
                    {
                        return;
                    }

                    _sessions.Clear();
                    int limit = CurrentMaxSessions;
                    foreach (GameSessionRecord item in loaded)
                    {
                        if (_sessions.Count >= limit)
                        {
                            break;
                        }

                        if (item != null)
                        {
                            _sessions.Add(item);
                        }
                    }
                }
                catch
                {
                }
            }
        }

        private void SaveLocked()
        {
            try
            {
                Directory.CreateDirectory(_folder);
                string json = JsonSerializer.Serialize(_sessions, JsonOptions);
                File.WriteAllText(_filePath, json, Utf8NoBom);
            }
            catch
            {
            }
        }
    }
}
