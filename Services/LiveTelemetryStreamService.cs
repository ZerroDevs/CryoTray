using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using CryoTray.Models;

namespace CryoTray.Services
{
    public sealed class LiveTelemetryStreamService
    {
        public const string ModeSharedMemory = "SharedMemory";
        public const string ModeJsonFile = "JsonFile";
        public const string SharedMemoryName = @"Local\CryoTrayLiveTelemetry";
        private const int SharedMemorySize = 16;
        private const int JsonDeadbandC = 2;

        private static readonly TimeSpan MinJsonWriteInterval = TimeSpan.FromSeconds(2);
        private static readonly TimeSpan JsonHeartbeatInterval = TimeSpan.FromSeconds(60);

        public static LiveTelemetryStreamService Instance { get; } = new();

        private readonly string _filePath;
        private readonly object _lock = new();
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _accessor;
        private DateTime _lastJsonWriteUtc = DateTime.MinValue;
        private int? _lastJsonCpuTemp;
        private int? _lastJsonGpuTemp;
        private bool _jsonFileActive;

        private LiveTelemetryStreamService()
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            _filePath = Path.Combine(appData, "CryoTray", "telemetry-live.json");
        }

        public void Observe(HardwareSnapshot snapshot, AppSettings settings)
        {
            lock (_lock)
            {
                if (!settings.EnableLiveTelemetryStream)
                {
                    CloseSharedMemory();
                    CleanupJsonFile();
                    return;
                }

                string mode = string.Equals(settings.LiveTelemetryStreamMode, ModeJsonFile, StringComparison.OrdinalIgnoreCase)
                    ? ModeJsonFile
                    : ModeSharedMemory;

                int? cpuTemp = double.IsFinite(snapshot.CpuTemp) ? (int)Math.Round(snapshot.CpuTemp) : null;
                int? gpuTemp = double.IsFinite(snapshot.GpuTemp) ? (int)Math.Round(snapshot.GpuTemp) : null;

                if (mode == ModeSharedMemory)
                {
                    CleanupJsonFile();
                    WriteSharedMemory(cpuTemp, gpuTemp);
                }
                else
                {
                    CloseSharedMemory();
                    WriteJsonFile(cpuTemp, gpuTemp);
                }
            }
        }

        public void Shutdown()
        {
            lock (_lock)
            {
                CloseSharedMemory();
                CleanupJsonFile();
            }
        }

        private void WriteSharedMemory(int? cpuTemp, int? gpuTemp)
        {
            try
            {
                if (_mmf == null || _accessor == null)
                {
                    _mmf = MemoryMappedFile.CreateOrOpen(SharedMemoryName, SharedMemorySize);
                    _accessor = _mmf.CreateViewAccessor(0, SharedMemorySize, MemoryMappedFileAccess.ReadWrite);
                }

                _accessor.Write(0, cpuTemp ?? -1);
                _accessor.Write(4, gpuTemp ?? -1);
                _accessor.Write(8, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
            catch
            {
                CloseSharedMemory();
            }
        }

        private void WriteJsonFile(int? cpuTemp, int? gpuTemp)
        {
            DateTime now = DateTime.UtcNow;
            TimeSpan elapsed = now - _lastJsonWriteUtc;
            if (elapsed < MinJsonWriteInterval)
                return;

            bool cpuChanged = HasExceededDeadband(_lastJsonCpuTemp, cpuTemp, JsonDeadbandC);
            bool gpuChanged = HasExceededDeadband(_lastJsonGpuTemp, gpuTemp, JsonDeadbandC);

            if (!cpuChanged && !gpuChanged && elapsed < JsonHeartbeatInterval)
                return;

            try
            {
                string? dir = Path.GetDirectoryName(_filePath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                string cpuStr = cpuTemp.HasValue ? cpuTemp.Value.ToString() : "null";
                string gpuStr = gpuTemp.HasValue ? gpuTemp.Value.ToString() : "null";
                File.WriteAllText(_filePath, $"{{\"c\":{cpuStr},\"g\":{gpuStr}}}");

                _lastJsonWriteUtc = now;
                _lastJsonCpuTemp = cpuTemp;
                _lastJsonGpuTemp = gpuTemp;
                _jsonFileActive = true;
            }
            catch
            {
                // Never disrupt telemetry loop for optional file export
            }
        }

        private static bool HasExceededDeadband(int? previous, int? current, int deadband)
        {
            if (previous == null && current == null)
                return false;
            if (previous == null || current == null)
                return true;
            return Math.Abs(current.Value - previous.Value) >= deadband;
        }

        private void CloseSharedMemory()
        {
            try { _accessor?.Dispose(); } catch { }
            try { _mmf?.Dispose(); } catch { }
            _accessor = null;
            _mmf = null;
        }

        private void CleanupJsonFile()
        {
            if (!_jsonFileActive)
                return;

            _jsonFileActive = false;
            _lastJsonWriteUtc = DateTime.MinValue;
            _lastJsonCpuTemp = null;
            _lastJsonGpuTemp = null;
            try
            {
                if (File.Exists(_filePath))
                    File.Delete(_filePath);
            }
            catch
            {
                // Ignore cleanup failures
            }
        }
    }
}
