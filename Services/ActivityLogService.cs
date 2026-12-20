using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace CryoTray.Services
{
    public enum ActivitySeverity
    {
        Info,
        Warning,
        Error
    }

    public sealed class ActivityEvent
    {
        public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
        public ActivitySeverity Severity { get; set; } = ActivitySeverity.Info;
        public string Kind { get; set; } = "";
        public string MessageKey { get; set; } = "";
        public string[] Args { get; set; } = Array.Empty<string>();
        public string Detail { get; set; } = "";
    }

    /// <summary>
    /// Bounded local activity trail. Writes JSONL under the user's CryoTray settings folder
    /// so a support bundle can include the latest events after a crash or failed update.
    /// </summary>
    public sealed class ActivityLogService
    {
        private const int MaxEvents = 250;
        private const int RewriteSlack = 50;
        private const long MaxFileBytes = 256 * 1024;
        private static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(5);
        private static readonly TimeSpan PersistDebounceDelay = TimeSpan.FromMilliseconds(350);
        private static readonly UTF8Encoding Utf8NoBom = new(false);
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = false
        };

        private static ActivityLogService? _instance;
        public static ActivityLogService Instance => _instance ??= new ActivityLogService();

        private readonly object _lock = new();
        private readonly List<ActivityEvent> _events = new();
        private readonly List<ActivityEvent> _pendingAppends = new();
        private readonly string _folder;
        private readonly string _filePath;
        private Timer? _flushTimer;
        private int _diskEventCount;
        private bool _pendingRewrite;
        internal int RewriteCountForTest { get; private set; }
        internal int DiskWriteCountForTest { get; private set; }

        public event Action? Changed;

        public ActivityLogService()
        {
            _folder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "CryoTray");
            _filePath = Path.Combine(_folder, "activity.jsonl");
            Load();
        }

        internal ActivityLogService(string folder)
        {
            _folder = folder;
            _filePath = Path.Combine(_folder, "activity.jsonl");
            Load();
        }

        public void Record(
            ActivitySeverity severity,
            string kind,
            string messageKey,
            params object?[] args)
        {
            RecordCore(severity, kind, messageKey, "", args);
        }

        public void RecordDetail(
            ActivitySeverity severity,
            string kind,
            string messageKey,
            string detail,
            params object?[] args)
        {
            RecordCore(severity, kind, messageKey, detail ?? "", args);
        }

        private void RecordCore(
            ActivitySeverity severity,
            string kind,
            string messageKey,
            string detail,
            object?[] args)
        {
            var item = new ActivityEvent
            {
                TimestampUtc = DateTime.UtcNow,
                Severity = severity,
                Kind = kind ?? "",
                MessageKey = messageKey ?? "",
                Args = (args ?? Array.Empty<object?>())
                    .Select(arg => arg?.ToString() ?? "")
                    .ToArray(),
                Detail = Sanitize(detail)
            };

            lock (_lock)
            {
                if (_events.Count > 0 && IsDuplicate(_events[^1], item))
                {
                    return;
                }

                _events.Add(item);
                TrimMemory();
                _pendingAppends.Add(item);
                SchedulePersistLocked();
            }

            Changed?.Invoke();
        }

        public IReadOnlyList<ActivityEvent> Snapshot()
        {
            lock (_lock)
            {
                return _events.ToList();
            }
        }

        public string Format(ActivityEvent item)
        {
            if (item == null)
            {
                return "";
            }

            object?[] args = item.Args.Cast<object?>().ToArray();
            string message = LocalizationService.Format(item.MessageKey, args);
            return string.IsNullOrWhiteSpace(item.Detail)
                ? message
                : $"{message} {item.Detail}";
        }

        public string SerializeForBundle()
        {
            var builder = new StringBuilder();
            lock (_lock)
            {
                foreach (ActivityEvent item in _events)
                {
                    builder.AppendLine(JsonSerializer.Serialize(item, JsonOptions));
                }
            }

            return builder.ToString();
        }

        public string FormatForBundle()
        {
            var builder = new StringBuilder();
            lock (_lock)
            {
                foreach (ActivityEvent item in _events)
                {
                    builder.Append(item.TimestampUtc.ToLocalTime()
                        .ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
                    builder.Append(" [");
                    builder.Append(item.Severity);
                    builder.Append("] ");
                    builder.AppendLine(Format(item));
                }
            }

            return builder.ToString();
        }

        public void Clear()
        {
            lock (_lock)
            {
                _events.Clear();
                _pendingAppends.Clear();
                _pendingRewrite = false;
                _diskEventCount = 0;
                _flushTimer?.Change(Timeout.Infinite, Timeout.Infinite);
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

        /// <summary>Flushes any coalesced activity events to disk (and compacts excess lines when requested).</summary>
        public void FlushPendingWrites(bool compact = false)
        {
            lock (_lock)
            {
                _flushTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                FlushPendingLocked(forceCompact: compact);
            }
        }

        public static string Sanitize(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "";
            }

            string result = value;
            result = ReplacePath(result, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%");
            result = ReplacePath(result, Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "%APPDATA%");
            result = ReplacePath(result, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "%LOCALAPPDATA%");
            return result;
        }

        private static string ReplacePath(string text, string? path, string replacement)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return text;
            }

            return text.Replace(path, replacement, StringComparison.OrdinalIgnoreCase);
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

                    bool compacted = false;
                    foreach (string line in File.ReadLines(_filePath))
                    {
                        if (string.IsNullOrWhiteSpace(line))
                        {
                            continue;
                        }

                        try
                        {
                            ActivityEvent? item = JsonSerializer.Deserialize<ActivityEvent>(line);
                            if (item == null || string.IsNullOrWhiteSpace(item.MessageKey))
                            {
                                continue;
                            }

                            if (_events.Count > 0 && IsDuplicate(_events[^1], item))
                            {
                                compacted = true;
                                continue;
                            }

                            _events.Add(item);
                        }
                        catch
                        {
                            // Ignore a truncated or malformed line from a previous crash.
                        }
                    }

                    _diskEventCount = _events.Count;
                    compacted |= TrimMemory();
                    if (compacted)
                    {
                        RewriteFileLocked();
                    }
                }
                catch
                {
                }
            }
        }

        private static bool IsDuplicate(ActivityEvent previous, ActivityEvent item)
        {
            TimeSpan elapsed = item.TimestampUtc - previous.TimestampUtc;
            return elapsed >= TimeSpan.Zero &&
                   elapsed <= DuplicateWindow &&
                   previous.Severity == item.Severity &&
                   string.Equals(previous.Kind, item.Kind, StringComparison.Ordinal) &&
                   string.Equals(previous.MessageKey, item.MessageKey, StringComparison.Ordinal) &&
                   string.Equals(previous.Detail, item.Detail, StringComparison.Ordinal) &&
                   previous.Args.SequenceEqual(item.Args, StringComparer.Ordinal);
        }

        private bool TrimMemory()
        {
            if (_events.Count <= MaxEvents)
            {
                return false;
            }

            _events.RemoveRange(0, _events.Count - MaxEvents);
            return true;
        }

        private void SchedulePersistLocked()
        {
            _flushTimer ??= new Timer(OnFlushTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
            _flushTimer.Change(PersistDebounceDelay, Timeout.InfiniteTimeSpan);
        }

        private void OnFlushTimerElapsed(object? _)
        {
            lock (_lock)
            {
                FlushPendingLocked(forceCompact: false);
            }
        }

        private void FlushPendingLocked(bool forceCompact)
        {
            bool hasPending = _pendingAppends.Count > 0;
            bool exceedsSlack = _diskEventCount + _pendingAppends.Count >= MaxEvents + RewriteSlack;
            bool compactOnFlush = forceCompact && _diskEventCount + _pendingAppends.Count > MaxEvents;

            if (!hasPending && !_pendingRewrite && !compactOnFlush)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(_folder);
                if (_pendingRewrite ||
                    exceedsSlack ||
                    compactOnFlush ||
                    (File.Exists(_filePath) && new FileInfo(_filePath).Length > MaxFileBytes))
                {
                    _pendingAppends.Clear();
                    _pendingRewrite = false;
                    RewriteFileLocked();
                    return;
                }

                var builder = new StringBuilder();
                foreach (ActivityEvent item in _pendingAppends)
                {
                    builder.AppendLine(JsonSerializer.Serialize(item, JsonOptions));
                }

                int flushedCount = _pendingAppends.Count;
                _pendingAppends.Clear();
                File.AppendAllText(_filePath, builder.ToString(), Utf8NoBom);
                _diskEventCount += flushedCount;
                DiskWriteCountForTest++;
            }
            catch
            {
            }
        }

        private void RewriteFileLocked()
        {
            var builder = new StringBuilder();
            foreach (ActivityEvent item in _events)
            {
                builder.AppendLine(JsonSerializer.Serialize(item, JsonOptions));
            }

            File.WriteAllText(_filePath, builder.ToString(), Utf8NoBom);
            _diskEventCount = _events.Count;
            RewriteCountForTest++;
            DiskWriteCountForTest++;
        }
    }
}
