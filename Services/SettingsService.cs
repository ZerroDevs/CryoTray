using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using CryoTray.Models;

namespace CryoTray.Services
{
    public class SettingsService
    {
        private static readonly string SettingsFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CryoTray");
        private static readonly string SettingsFile = Path.Combine(SettingsFolder, "settings.json");

        private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
        private static readonly TimeSpan SaveDebounceDelay = TimeSpan.FromMilliseconds(300);

        private static SettingsService? _instance;
        public static SettingsService Instance => _instance ??= new SettingsService();

        private readonly object _ioLock = new();
        private Timer? _saveTimer;
        private bool _pendingSave;

        public AppSettings Current { get; private set; }

        public event Action? SettingsChanged;

        public SettingsService()
        {
            Current = Load();
        }

        public AppSettings Load()
        {
            lock (_ioLock)
            {
                try
                {
                    if (File.Exists(SettingsFile))
                    {
                        string json = File.ReadAllText(SettingsFile);
                        var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                        if (loaded != null) return loaded;
                    }
                }
                catch
                {
                    // Fall back to default
                }

                return new AppSettings();
            }
        }

        public void Save()
        {
            lock (_ioLock)
            {
                ScheduleSaveLocked();
            }

            SettingsChanged?.Invoke();
        }

        internal void SaveWithoutNotification()
        {
            lock (_ioLock)
            {
                ScheduleSaveLocked();
            }
        }

        /// <summary>Immediately writes any debounced settings changes to disk.</summary>
        public void FlushPendingSave()
        {
            lock (_ioLock)
            {
                _saveTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                if (!_pendingSave)
                {
                    return;
                }

                _pendingSave = false;
                try
                {
                    WriteAtomicJson(SettingsFile, Current);
                }
                catch
                {
                    // Ignore
                }
            }
        }

        private void ScheduleSaveLocked()
        {
            _pendingSave = true;
            _saveTimer ??= new Timer(_ => FlushPendingSave(), null, Timeout.Infinite, Timeout.Infinite);
            _saveTimer.Change(SaveDebounceDelay, Timeout.InfiniteTimeSpan);
        }

        internal static void WriteAtomicJson(string targetPath, AppSettings settings)
        {
            string? directory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(settings, WriteOptions);
            string tempPath = $"{targetPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(tempPath, json);
                File.Move(tempPath, targetPath, overwrite: true);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                }
                throw;
            }
        }

        public void Export(string filePath)
        {
            lock (_ioLock)
            {
                WriteAtomicJson(filePath, Current);
            }
        }

        public void Import(string filePath)
        {
            string json = File.ReadAllText(filePath);
            var imported = JsonSerializer.Deserialize<AppSettings>(json)
                ?? throw new InvalidDataException("Settings file did not contain valid configuration data.");
            lock (_ioLock)
            {
                Current = imported;
                _pendingSave = true;
            }
            FlushPendingSave();
            SettingsChanged?.Invoke();
        }

        public void Reset()
        {
            lock (_ioLock)
            {
                Current = new AppSettings();
                _pendingSave = true;
            }
            FlushPendingSave();
            SettingsChanged?.Invoke();
        }
    }
}
