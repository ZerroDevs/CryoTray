using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CryoTray.Models;

namespace CryoTray.Services
{
    public class SystemInfoQueryService
    {
        private static SystemInfoQueryService? _instance;
        public static SystemInfoQueryService Instance => _instance ??= new SystemInfoQueryService();

        private static readonly TimeSpan DynamicCacheLifetime = TimeSpan.FromMinutes(2);
        private readonly object _cacheLock = new();
        private string? _cachedProcessorName;
        private int? _cachedProcessorPhysicalCores;
        private string? _cachedOperatingSystem;
        private double? _cachedBootTimeSeconds;
        private string? _cachedMonitors;
        private string? _cachedNetwork;
        private int? _cachedBsodCount;
        private bool _hasCachedBsodCount;
        private IReadOnlyList<string>? _cachedGpuNames;
        private DateTime _dynamicCachedAtUtc = DateTime.MinValue;

        internal void InvalidateCacheForTest()
        {
            lock (_cacheLock)
            {
                _cachedProcessorName = null;
                _cachedProcessorPhysicalCores = null;
                _cachedOperatingSystem = null;
                _cachedBootTimeSeconds = null;
                _cachedMonitors = null;
                _cachedNetwork = null;
                _cachedBsodCount = null;
                _hasCachedBsodCount = false;
                _cachedGpuNames = null;
                _dynamicCachedAtUtc = DateTime.MinValue;
            }
        }

        public SystemInfoData CreateImmediateSnapshotData(out bool needsAsyncEnrichment)
        {
            var snapshot = HardwareMonitorService.Instance.CurrentSnapshot;
            var settings = SettingsService.Instance.Current;

            string? cachedCpuName;
            int? cachedCpuCores;
            string? cachedOs;
            double? cachedBootSeconds;
            string? cachedMonitors;
            string? cachedNetwork;
            int? cachedBsod;
            bool hasBsod;
            IReadOnlyList<string>? cachedGpus;
            bool dynamicFresh;

            lock (_cacheLock)
            {
                cachedCpuName = _cachedProcessorName;
                cachedCpuCores = _cachedProcessorPhysicalCores;
                cachedOs = _cachedOperatingSystem;
                cachedBootSeconds = _cachedBootTimeSeconds;
                dynamicFresh = _dynamicCachedAtUtc != DateTime.MinValue &&
                    DateTime.UtcNow - _dynamicCachedAtUtc < DynamicCacheLifetime;
                cachedMonitors = dynamicFresh ? _cachedMonitors : null;
                cachedNetwork = dynamicFresh ? _cachedNetwork : null;
                hasBsod = dynamicFresh && _hasCachedBsodCount;
                cachedBsod = _cachedBsodCount;
                cachedGpus = dynamicFresh ? _cachedGpuNames : null;
            }

            bool hasMappedTelemetryStorage = HasMappedTelemetryStorage(snapshot.StorageDrives);
            bool gpuStaticFresh = GpuDiagnosticsService.HasFreshStaticCache();

            needsAsyncEnrichment =
                string.IsNullOrEmpty(cachedCpuName) ||
                string.IsNullOrEmpty(cachedOs) ||
                !cachedBootSeconds.HasValue ||
                !dynamicFresh ||
                !gpuStaticFresh ||
                !hasMappedTelemetryStorage;

            string cpuName = !string.IsNullOrWhiteSpace(cachedCpuName)
                ? cachedCpuName
                : (!string.IsNullOrWhiteSpace(snapshot.CpuName)
                    ? snapshot.CpuName
                    : LocalizationService.Get("System_LoadingHardware"));
            int cores = cachedCpuCores ?? (snapshot.CpuCores > 0 ? snapshot.CpuCores : Environment.ProcessorCount);

            var info = new SystemInfoData
            {
                PcName = Environment.MachineName,
                ProcessorName = cpuName,
                ProcessorCores = LocalizationService.Format("Main_CpuProcessor", cores),
                Memory = QueryMemoryImmediate(snapshot),
                GraphicsCard = SelectGraphicsCardSummary(
                    cachedGpus ?? Array.Empty<string>(),
                    snapshot.GpuName),
                StorageDevices = BuildStorageFromTelemetry(snapshot.StorageDrives),
                OperatingSystem = !string.IsNullOrWhiteSpace(cachedOs)
                    ? cachedOs
                    : LocalizationService.Get("System_LoadingHardware"),
                WindowsUptime = FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64)),
                StartupSpeed = cachedBootSeconds.HasValue
                    ? (cachedBootSeconds.Value > 0
                        ? LocalizationService.Format("System_SecondsFormat", $"{cachedBootSeconds.Value:0.0}")
                        : LocalizationService.Get("Common_NotReported"))
                    : LocalizationService.Get("System_LoadingBootLog"),
                TempStats = BuildTempStatsText(settings),
                BatteryHealthSummary = FormatBatteryHealthSummary(
                    BatteryTelemetryService.Read(),
                    default),
                BatteryPowerSummary = FormatBatteryPowerSummary(
                    BatteryTelemetryService.Read(),
                    BatteryTelemetryService.ReadLivePowerState()),
                BatteryCoolingGainSummary = FormatBatteryCoolingGainSummary(
                    BatteryTelemetryService.Read(),
                    BatteryTelemetryService.ReadLivePowerState(),
                    default,
                    HardwareMonitorService.Instance.RingBuffer.GetRecentSamples(HardwareMonitorService.Instance.RingBuffer.Capacity),
                    PowerPlanService.Instance.IsCoolingModeActive),
                Monitors = cachedMonitors ?? LocalizationService.Get("System_LoadingMonitors"),
                Network = cachedNetwork ?? LocalizationService.Get("System_LoadingNetwork"),
                SystemErrors = hasBsod
                    ? (cachedBsod.HasValue
                        ? LocalizationService.Format("System_BsodCount", cachedBsod.Value)
                        : LocalizationService.Get("Common_NotReported"))
                    : LocalizationService.Get("System_LoadingSystemLog"),
                FanSpeeds = settings.ShowFanSpeeds
                    ? FormatFanSpeeds(snapshot.Fans)
                    : ""
            };

            return info;
        }

        public async Task<(SystemInfoData Data, GpuDiagnosticsInfo GpuDiagnostics)> QuerySystemInfoWithGpuAsync(
            bool forceRefresh = false,
            CancellationToken cancellationToken = default)
        {
            var snapshot = HardwareMonitorService.Instance.CurrentSnapshot;
            var settings = SettingsService.Instance.Current;

            string? cachedCpuName;
            int? cachedCpuCores;
            string? cachedOs;
            double? cachedBootSeconds;
            bool dynamicFresh;
            string? cachedMonitors;
            string? cachedNetwork;
            int? cachedBsod;
            bool hasBsod;
            IReadOnlyList<string>? cachedGpus;

            lock (_cacheLock)
            {
                cachedCpuName = !forceRefresh ? _cachedProcessorName : null;
                cachedCpuCores = !forceRefresh ? _cachedProcessorPhysicalCores : null;
                cachedOs = !forceRefresh ? _cachedOperatingSystem : null;
                cachedBootSeconds = !forceRefresh ? _cachedBootTimeSeconds : null;
                dynamicFresh = !forceRefresh &&
                    _dynamicCachedAtUtc != DateTime.MinValue &&
                    DateTime.UtcNow - _dynamicCachedAtUtc < DynamicCacheLifetime;
                cachedMonitors = dynamicFresh ? _cachedMonitors : null;
                cachedNetwork = dynamicFresh ? _cachedNetwork : null;
                hasBsod = dynamicFresh && _hasCachedBsodCount;
                cachedBsod = _cachedBsodCount;
                cachedGpus = dynamicFresh ? _cachedGpuNames : null;
            }

            Task<(string Name, int Cores)> cpuTask = !string.IsNullOrWhiteSpace(cachedCpuName) && cachedCpuCores.HasValue
                ? Task.FromResult((cachedCpuName, cachedCpuCores.Value))
                : Task.Run(QueryProcessorWmi, cancellationToken);

            Task<string> osTask = !string.IsNullOrWhiteSpace(cachedOs)
                ? Task.FromResult(cachedOs)
                : Task.Run(QueryOperatingSystemWmi, cancellationToken);

            Task<double> bootTask = cachedBootSeconds.HasValue
                ? Task.FromResult(cachedBootSeconds.Value)
                : Task.Run(QueryBootTimeSeconds, cancellationToken);

            Task<string> monitorTask = cachedMonitors != null
                ? Task.FromResult(cachedMonitors)
                : Task.Run(QueryMonitorNames, cancellationToken);

            Task<string> networkTask = cachedNetwork != null
                ? Task.FromResult(cachedNetwork)
                : Task.Run(QueryActiveNetwork, cancellationToken);

            Task<List<StorageInfoItem>> storageTask = Task.Run(
                () => QueryStorageDevices(snapshot.StorageDrives),
                cancellationToken);

            bool needLogCounters = forceRefresh || !hasBsod || !GpuDiagnosticsService.HasFreshStaticCache();
            Task<(int? BsodCount, int? TdrCount)> logCountersTask = needLogCounters
                ? Task.Run(() => QuerySystemLogCounters(cancellationToken), cancellationToken)
                : Task.FromResult<(int?, int?)>((cachedBsod, null));

            bool needStaticGpu = forceRefresh || !GpuDiagnosticsService.HasFreshStaticCache() || cachedGpus == null;
            Task<GpuDiagnosticsService.StaticGpuAdapterInfo?> gpuStaticTask = needStaticGpu
                ? Task.Run<GpuDiagnosticsService.StaticGpuAdapterInfo?>(async () =>
                {
                    var logCounts = await logCountersTask.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    return GpuDiagnosticsService.QueryStaticAdapterInfo(
                        preReadTdrCount: logCounts.TdrCount,
                        useSharedTdr: true,
                        out _);
                }, cancellationToken)
                : Task.FromResult<GpuDiagnosticsService.StaticGpuAdapterInfo?>(null);

            var batterySummary = BatteryTelemetryService.Read();
            Task<BatteryStaticSpecs> batterySpecsTask = batterySummary.HasBattery
                ? Task.Run(() => BatteryTelemetryService.ReadStaticSpecs(forceRefresh), cancellationToken)
                : Task.FromResult(default(BatteryStaticSpecs));

            await Task.WhenAll(
                cpuTask,
                osTask,
                bootTask,
                monitorTask,
                networkTask,
                storageTask,
                logCountersTask,
                gpuStaticTask,
                batterySpecsTask).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            var cpuResult = await cpuTask.ConfigureAwait(false);
            string osResult = await osTask.ConfigureAwait(false);
            double bootSeconds = await bootTask.ConfigureAwait(false);
            string monitors = await monitorTask.ConfigureAwait(false);
            string network = await networkTask.ConfigureAwait(false);
            List<StorageInfoItem> storageDevices = await storageTask.ConfigureAwait(false);
            var logCounters = await logCountersTask.ConfigureAwait(false);
            var batterySpecs = await batterySpecsTask.ConfigureAwait(false);
            var batteryLive = batterySummary.HasBattery ? BatteryTelemetryService.ReadLivePowerState() : default;
            IReadOnlyList<string> gpuNames = needStaticGpu
                ? GpuDiagnosticsService.GetCachedControllerNames()
                : (cachedGpus ?? Array.Empty<string>());

            lock (_cacheLock)
            {
                if (!string.IsNullOrWhiteSpace(cpuResult.Name))
                {
                    _cachedProcessorName = cpuResult.Name;
                    _cachedProcessorPhysicalCores = cpuResult.Cores;
                }
                if (!string.IsNullOrWhiteSpace(osResult))
                {
                    _cachedOperatingSystem = osResult;
                }
                _cachedBootTimeSeconds = bootSeconds;
                _cachedMonitors = monitors;
                _cachedNetwork = network;
                _cachedBsodCount = logCounters.BsodCount;
                _hasCachedBsodCount = true;
                _cachedGpuNames = gpuNames;
                _dynamicCachedAtUtc = DateTime.UtcNow;
            }

            HardwareSnapshot liveSnapshot = HardwareMonitorService.Instance.CurrentSnapshot;
            AppSettings liveSettings = SettingsService.Instance.Current;

            var info = new SystemInfoData
            {
                PcName = Environment.MachineName,
                ProcessorName = !string.IsNullOrWhiteSpace(cpuResult.Name)
                    ? cpuResult.Name
                    : LocalizationService.Get("Common_NotReported"),
                ProcessorCores = LocalizationService.Format("Main_CpuProcessor", cpuResult.Cores),
                Memory = QueryMemoryImmediate(liveSnapshot),
                GraphicsCard = SelectGraphicsCardSummary(gpuNames, liveSnapshot.GpuName),
                StorageDevices = storageDevices,
                OperatingSystem = !string.IsNullOrWhiteSpace(osResult)
                    ? osResult
                    : LocalizationService.Get("Common_NotReported"),
                WindowsUptime = FormatUptime(TimeSpan.FromMilliseconds(Environment.TickCount64)),
                StartupSpeed = bootSeconds > 0
                    ? LocalizationService.Format("System_SecondsFormat", $"{bootSeconds:0.0}")
                    : LocalizationService.Get("Common_NotReported"),
                TempStats = BuildTempStatsText(liveSettings),
                BatteryHealthSummary = FormatBatteryHealthSummary(batterySummary, batterySpecs),
                BatteryPowerSummary = FormatBatteryPowerSummary(batterySummary, batteryLive),
                BatteryCoolingGainSummary = FormatBatteryCoolingGainSummary(
                    batterySummary,
                    batteryLive,
                    batterySpecs,
                    HardwareMonitorService.Instance.RingBuffer.GetRecentSamples(HardwareMonitorService.Instance.RingBuffer.Capacity),
                    PowerPlanService.Instance.IsCoolingModeActive),
                Monitors = monitors,
                Network = network,
                SystemErrors = logCounters.BsodCount.HasValue
                    ? LocalizationService.Format("System_BsodCount", logCounters.BsodCount.Value)
                    : LocalizationService.Get("Common_NotReported"),
                FanSpeeds = liveSettings.ShowFanSpeeds
                    ? FormatFanSpeeds(liveSnapshot.Fans)
                    : ""
            };

            GpuDiagnosticsInfo gpuDiagnostics = (await gpuStaticTask.ConfigureAwait(false)) is { } staticInfo
                ? GpuDiagnosticsService.ComposeDiagnostics(staticInfo, liveSnapshot, liveSettings)
                : GpuDiagnosticsService.Query(force: false);

            return (info, gpuDiagnostics);
        }

        public SystemInfoData QuerySystemInfo()
        {
            return QuerySystemInfoWithGpuAsync(forceRefresh: true, CancellationToken.None)
                .GetAwaiter()
                .GetResult()
                .Data;
        }

        private static string QueryMemoryImmediate(HardwareSnapshot snapshot)
        {
            if (MemoryTelemetryService.TryReadBreakdown(out var breakdown) &&
                breakdown.TotalUsableBytes > 0)
            {
                double gb = breakdown.TotalUsableBytes / (1024.0 * 1024.0 * 1024.0);
                return $"{gb:0.00} GB";
            }

            if (double.IsFinite(snapshot.RamTotalGb) && snapshot.RamTotalGb > 0)
            {
                return $"{snapshot.RamTotalGb:0.00} GB";
            }

            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT TotalPhysicalMemory FROM Win32_ComputerSystem");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using var row = obj;
                    if (ulong.TryParse(obj["TotalPhysicalMemory"]?.ToString(), out ulong bytes))
                    {
                        double gb = bytes / (1024.0 * 1024.0 * 1024.0);
                        return $"{gb:0.00} GB";
                    }
                    break;
                }
            }
            catch
            {
            }

            return LocalizationService.Get("Common_NotReported");
        }

        private static (string Name, int Cores) QueryProcessorWmi()
        {
            string name = "";
            int cores = 0;
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Name, NumberOfCores FROM Win32_Processor");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using var row = obj;
                    name = obj["Name"]?.ToString()?.Trim() ?? "";
                    if (int.TryParse(obj["NumberOfCores"]?.ToString(), out int parsedCores) && parsedCores > 0)
                    {
                        cores = parsedCores;
                    }
                    break;
                }
            }
            catch
            {
            }

            if (cores <= 0)
            {
                cores = Environment.ProcessorCount;
            }

            return (name, cores);
        }

        private static string QueryOperatingSystemWmi()
        {
            try
            {
                using var searcher = new ManagementObjectSearcher("SELECT Caption, OSArchitecture FROM Win32_OperatingSystem");
                using var results = searcher.Get();
                foreach (ManagementObject obj in results)
                {
                    using var row = obj;
                    string? caption = obj["Caption"]?.ToString()?.Replace("Microsoft", "")?.Trim();
                    string arch = FormatOsArchitecture(obj["OSArchitecture"]?.ToString());
                    if (!string.IsNullOrWhiteSpace(caption))
                    {
                        return $"{caption} {arch}".Trim();
                    }
                    break;
                }
            }
            catch
            {
            }

            return "";
        }

        private static bool HasMappedTelemetryStorage(IReadOnlyList<DriveTelemetry>? telemetryDrives) =>
            telemetryDrives != null &&
            telemetryDrives.Count > 0 &&
            telemetryDrives.Any(d => !string.IsNullOrWhiteSpace(d.DriveLetters));

        private static List<StorageInfoItem> BuildStorageFromTelemetry(IReadOnlyList<DriveTelemetry>? telemetryDrives)
        {
            if (telemetryDrives == null || telemetryDrives.Count == 0)
            {
                return new List<StorageInfoItem>();
            }

            DriveInfo[] driveInfos;
            try
            {
                driveInfos = DriveInfo.GetDrives();
            }
            catch
            {
                driveInfos = Array.Empty<DriveInfo>();
            }

            var items = new List<StorageInfoItem>(telemetryDrives.Count);
            for (int index = 0; index < telemetryDrives.Count; index++)
            {
                DriveTelemetry drive = telemetryDrives[index];
                string type = drive.IsSolidState == false ? "HDD" : "SSD";
                string letters = !string.IsNullOrWhiteSpace(drive.DriveLetters)
                    ? drive.DriveLetters
                    : LocalizationService.Format("System_DriveFallback", index + 1);

                double freeGb = 0;
                bool hasFreeSpace = false;
                if (!string.IsNullOrWhiteSpace(drive.DriveLetters))
                {
                    foreach (string raw in drive.DriveLetters.Split(','))
                    {
                        string letter = raw.Trim().TrimEnd(':');
                        if (letter.Length == 0)
                        {
                            continue;
                        }

                        try
                        {
                            var logicalDrive = driveInfos.FirstOrDefault(di =>
                                di.Name.StartsWith(letter + ":", StringComparison.OrdinalIgnoreCase));
                            if (logicalDrive != null && logicalDrive.IsReady)
                            {
                                freeGb += logicalDrive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                                hasFreeSpace = true;
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                else if (double.IsFinite(drive.FreeSpaceGb) && drive.FreeSpaceGb >= 0)
                {
                    freeGb = drive.FreeSpaceGb;
                    hasFreeSpace = true;
                }

                items.Add(new StorageInfoItem
                {
                    Header = LocalizationService.Get("System_StorageDevice"),
                    Title = drive.SmartHealthPercent.HasValue
                        ? LocalizationService.Format(
                            "System_StorageTitle",
                            type,
                            LocalizationService.Format(
                                "System_HealthFormat",
                                drive.SmartHealthPercent.Value,
                                LocalizationService.Health(drive.StatusText)))
                        : LocalizationService.Format(
                            "System_StorageTitle",
                            type,
                            LocalizationService.Get("Common_Unknown")),
                    Subtitle = LocalizationService.Format(
                        "System_StorageSubtitle",
                        letters,
                        $"{drive.CapacityGb:0.00}"),
                    FreeSpace = hasFreeSpace
                        ? LocalizationService.Format("System_FreeSpace", $"{freeGb:0.00}")
                        : ""
                });
            }

            return items;
        }

        private List<StorageInfoItem> QueryStorageDevices(IReadOnlyList<DriveTelemetry> telemetryDrives)
        {
            if (HasMappedTelemetryStorage(telemetryDrives))
            {
                return BuildStorageFromTelemetry(telemetryDrives);
            }

            var result = new List<StorageInfoItem>();
            try
            {
                var driveInfos = DriveInfo.GetDrives();
                var consumedTelemetry = new HashSet<DriveTelemetry>();
                using var driveSearcher = new ManagementObjectSearcher("SELECT Model, Size, Index, DeviceID, SerialNumber FROM Win32_DiskDrive");
                using var driveResults = driveSearcher.Get();
                foreach (ManagementObject drive in driveResults)
                {
                    using var driveRow = drive;
                    string rawModel = drive["Model"]?.ToString()?.Trim() ?? "";
                    string rawSerial = drive["SerialNumber"]?.ToString()?.Trim() ?? "";
                    int? diskIndex = int.TryParse(
                        drive["Index"]?.ToString(),
                        NumberStyles.Integer,
                        CultureInfo.InvariantCulture,
                        out int parsedIndex)
                        ? parsedIndex
                        : null;
                    ulong sizeBytes = 0;
                    if (ulong.TryParse(drive["Size"]?.ToString(), out ulong sz)) sizeBytes = sz;
                    double sizeGb = Math.Round(sizeBytes / (1024.0 * 1024.0 * 1024.0), 2);

                    DriveTelemetry? driveTelemetry = MatchDriveTelemetry(
                        rawModel,
                        rawSerial,
                        diskIndex,
                        sizeGb,
                        telemetryDrives,
                        consumedTelemetry);

                    string type = driveTelemetry?.IsSolidState switch
                    {
                        true => "SSD",
                        false => "HDD",
                        _ => rawModel.ToUpperInvariant().Contains("NVME") || rawModel.ToUpperInvariant().Contains("SSD")
                            ? "SSD"
                            : "HDD"
                    };

                    int? health = driveTelemetry?.SmartHealthPercent;
                    string healthText = health.HasValue
                        ? LocalizationService.Format(
                            "System_HealthFormat",
                            health.Value,
                            LocalizationService.Health(driveTelemetry?.StatusText))
                        : LocalizationService.Get("Common_Unknown");
                    string letters = "";
                    var lettersList = new List<string>();

                    try
                    {
                        string devId = EscapeWqlValue(drive["DeviceID"]?.ToString());
                        string q = $"ASSOCIATORS OF {{Win32_DiskDrive.DeviceID='{devId}'}} WHERE AssocClass = Win32_DiskDriveToDiskPartition";
                        using var partSearcher = new ManagementObjectSearcher(q);
                        using var partResults = partSearcher.Get();

                        foreach (ManagementObject part in partResults)
                        {
                            using var partRow = part;
                            string partDevId = EscapeWqlValue(part["DeviceID"]?.ToString());
                            string qLogical = $"ASSOCIATORS OF {{Win32_DiskPartition.DeviceID='{partDevId}'}} WHERE AssocClass = Win32_LogicalDiskToPartition";
                            using var logSearcher = new ManagementObjectSearcher(qLogical);
                            using var logResults = logSearcher.Get();
                            foreach (ManagementObject log in logResults)
                            {
                                using var logRow = log;
                                string letter = log["DeviceID"]?.ToString()?.TrimEnd(':') ?? "";
                                if (!string.IsNullOrEmpty(letter) && !lettersList.Contains(letter))
                                {
                                    lettersList.Add(letter);
                                }
                            }
                        }

                        if (lettersList.Count > 0)
                        {
                            letters = string.Join(", ", lettersList);
                        }
                    }
                    catch
                    {
                    }

                    if (string.IsNullOrEmpty(letters) &&
                        !string.IsNullOrWhiteSpace(driveTelemetry?.DriveLetters))
                    {
                        letters = driveTelemetry.DriveLetters;
                        lettersList.AddRange(letters.Split(',')
                            .Select(letter => letter.Trim().TrimEnd(':'))
                            .Where(letter => letter.Length > 0));
                    }

                    if (string.IsNullOrEmpty(letters))
                    {
                        letters = LocalizationService.Get("Common_NotReported");
                    }

                    double freeGb = 0;
                    bool hasFreeSpace = false;
                    foreach (string letter in lettersList)
                    {
                        try
                        {
                            var logicalDrive = driveInfos.FirstOrDefault(d =>
                                d.Name.StartsWith(letter + ":", StringComparison.OrdinalIgnoreCase));
                            if (logicalDrive != null && logicalDrive.IsReady)
                            {
                                freeGb += logicalDrive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                                hasFreeSpace = true;
                            }
                        }
                        catch
                        {
                        }
                    }

                    result.Add(new StorageInfoItem
                    {
                        Header = LocalizationService.Get("System_StorageDevice"),
                        Title = LocalizationService.Format("System_StorageTitle", type, healthText),
                        Subtitle = LocalizationService.Format("System_StorageSubtitle", letters, $"{sizeGb:0.00}"),
                        FreeSpace = hasFreeSpace
                            ? LocalizationService.Format("System_FreeSpace", $"{freeGb:0.00}")
                            : ""
                    });
                }
            }
            catch
            {
            }

            return result.Count > 0 ? result : BuildStorageFromTelemetry(telemetryDrives);
        }

        private static string BuildTempStatsText(AppSettings settings)
        {
            var (min, avg, max) = HardwareMonitorService.Instance.RingBuffer.GetCpuStats(coolingOnly: true);
            if (min > 0 && max > 0)
            {
                bool isFahrenheit = settings.TemperatureUnit == "Fahrenheit";
                string formatKey = isFahrenheit ? "System_TempStatsFormatF" : "System_TempStatsFormat";
                return LocalizationService.Format(
                    formatKey,
                    Math.Round(isFahrenheit ? (min * 9 / 5) + 32 : min),
                    Math.Round(isFahrenheit ? (avg * 9 / 5) + 32 : avg),
                    Math.Round(isFahrenheit ? (max * 9 / 5) + 32 : max));
            }

            if (HardwareMonitorService.Instance.RingBuffer.GetCpuStats(coolingOnly: false).MinCpu > 0)
            {
                return LocalizationService.Get("System_TempStatsNoCooling");
            }

            return LocalizationService.Get("Common_NotReported");
        }

        internal static string FormatBatteryHealthSummary(BatteryTelemetry summary, BatteryStaticSpecs specs)
        {
            if (!summary.HasBattery || !specs.Available)
            {
                return "";
            }

            int wear = specs.WearPercent ?? 0;
            int health = Math.Clamp(100 - wear, 0, 100);
            string baseText = LocalizationService.Format(
                "System_BatteryHealthFormat",
                health,
                wear,
                specs.FullChargedCapacityWh,
                specs.DesignedCapacityWh);
            if (specs.CycleCount.HasValue && specs.CycleCount.Value > 0)
            {
                baseText = $"{baseText} · {LocalizationService.Format("System_BatteryHealthCyclesSuffix", specs.CycleCount.Value)}";
            }
            return baseText;
        }

        internal static string FormatBatteryPowerSummary(BatteryTelemetry summary, BatteryLivePowerState live)
        {
            if (!summary.HasBattery)
            {
                return "";
            }

            var parts = new List<string>
            {
                $"{summary.Percent}%",
                BatteryTelemetryService.GetStateLabel(summary)
            };

            if (live.Available && live.ChargeOrDischargeWatts.HasValue)
            {
                double w = live.ChargeOrDischargeWatts.Value;
                if (w < -0.1)
                {
                    parts.Add(LocalizationService.Format("System_BatteryDischargingWatts", Math.Abs(w)));
                }
                else if (w > 0.1)
                {
                    parts.Add(LocalizationService.Format("System_BatteryChargingWatts", w));
                }
            }

            if (live.Available && live.EstimatedRemaining.HasValue)
            {
                parts.Add(LocalizationService.Format("System_BatteryRemainingTime", FormatShortDuration(live.EstimatedRemaining.Value)));
            }

            return string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
        }

        internal static string FormatBatteryCoolingGainSummary(
            BatteryTelemetry summary,
            BatteryLivePowerState live,
            BatteryStaticSpecs specs,
            IReadOnlyList<TelemetrySample> samples,
            bool currentlyCooling)
        {
            if (!summary.HasBattery)
            {
                return "";
            }

            double capacityBasisWh = live.RemainingCapacityWh > 1.0
                ? live.RemainingCapacityWh
                : (specs.FullChargedCapacityWh > 1.0 ? specs.FullChargedCapacityWh : live.MaxCapacityWh);
            if (capacityBasisWh <= 1.0)
            {
                return LocalizationService.Get("System_BatteryGainUnavailable");
            }

            double? dischargeW = live.Available && live.IsDischarging && live.ChargeOrDischargeWatts.HasValue
                ? Math.Abs(live.ChargeOrDischargeWatts.Value)
                : null;
            var gain = BatteryTelemetryService.ComputeCoolingRuntimeGain(
                samples,
                capacityBasisWh,
                dischargeW,
                currentlyCooling);
            if (!gain.HasComparison)
            {
                return LocalizationService.Get("System_BatteryGainUnavailable");
            }

            return LocalizationService.Format(
                "System_BatteryGainFormat",
                FormatShortDuration(gain.ExtraRuntime),
                gain.PowerSavedWatts);
        }

        private static string FormatShortDuration(TimeSpan duration)
        {
            int totalMinutes = (int)Math.Max(1, Math.Round(duration.TotalMinutes));
            int hours = totalMinutes / 60;
            int mins = totalMinutes % 60;
            return hours > 0 ? $"{hours}h {mins}m" : $"{mins}m";
        }

        public static string FormatUptime(TimeSpan uptime)
        {
            return LocalizationService.Format(
                "System_UptimeFormat",
                uptime.Days,
                uptime.Hours,
                uptime.Minutes,
                uptime.Seconds);
        }

        public static DriveTelemetry? MatchDriveTelemetry(
            string? wmiModel,
            string? wmiSerial,
            int? wmiDiskIndex,
            double wmiSizeGb,
            IReadOnlyList<DriveTelemetry> candidates,
            ISet<DriveTelemetry> consumed)
        {
            if (candidates.Count == 0)
            {
                return null;
            }

            var available = candidates.Where(candidate => !consumed.Contains(candidate)).ToList();
            if (available.Count == 0)
            {
                return null;
            }

            DriveTelemetry? matched = null;
            string normSerial = NormalizeAlphaNumeric(wmiSerial);
            if (!string.IsNullOrEmpty(normSerial))
            {
                matched = available.FirstOrDefault(candidate =>
                {
                    string candSerial = NormalizeAlphaNumeric(candidate.SerialNumber);
                    return !string.IsNullOrEmpty(candSerial) &&
                        string.Equals(candSerial, normSerial, StringComparison.Ordinal);
                });

                if (matched == null && normSerial.Length >= 6)
                {
                    matched = available.FirstOrDefault(candidate =>
                    {
                        string candSerial = NormalizeAlphaNumeric(candidate.SerialNumber);
                        return candSerial.Length >= 6 &&
                            (normSerial.Contains(candSerial, StringComparison.Ordinal) ||
                             candSerial.Contains(normSerial, StringComparison.Ordinal));
                    });
                }
            }

            if (matched == null && wmiDiskIndex.HasValue)
            {
                matched = available.FirstOrDefault(candidate =>
                    candidate.PhysicalDriveNumber == wmiDiskIndex.Value);
            }

            string normModel = NormalizeAlphaNumeric(wmiModel);
            if (matched == null && !string.IsNullOrEmpty(normModel))
            {
                var exactModelMatches = available
                    .Where(candidate => string.Equals(
                        NormalizeAlphaNumeric(candidate.Model),
                        normModel,
                        StringComparison.Ordinal))
                    .ToList();
                if (exactModelMatches.Count > 0)
                {
                    matched = SelectClosestByCapacity(exactModelMatches, wmiSizeGb);
                }

                if (matched == null && normModel.Length >= 4)
                {
                    var partialMatches = available
                        .Where(candidate =>
                        {
                            string candModel = NormalizeAlphaNumeric(candidate.Model);
                            return candModel.Length >= 4 &&
                                (normModel.Contains(candModel, StringComparison.Ordinal) ||
                                 candModel.Contains(normModel, StringComparison.Ordinal));
                        })
                        .ToList();
                    if (partialMatches.Count > 0)
                    {
                        matched = SelectClosestByCapacity(partialMatches, wmiSizeGb);
                    }
                }
            }

            if (matched != null)
            {
                consumed.Add(matched);
            }

            return matched;
        }

        private static DriveTelemetry SelectClosestByCapacity(IReadOnlyList<DriveTelemetry> matches, double targetGb)
        {
            if (matches.Count == 1 || targetGb <= 0)
            {
                return matches[0];
            }

            return matches
                .OrderBy(candidate => candidate.CapacityGb > 0
                    ? Math.Abs(candidate.CapacityGb - targetGb)
                    : double.MaxValue)
                .First();
        }

        private static string NormalizeAlphaNumeric(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return "";
            }

            var sb = new StringBuilder(value.Length);
            foreach (char ch in value)
            {
                if (char.IsLetterOrDigit(ch))
                {
                    sb.Append(char.ToUpperInvariant(ch));
                }
            }

            return sb.ToString();
        }

        private static double QueryBootTimeSeconds()
        {
            try
            {
                string query = "*[System[(EventID=100)]]";
                var eventQuery = new EventLogQuery(
                    "Microsoft-Windows-Diagnostics-Performance/Operational",
                    PathType.LogName, query)
                {
                    ReverseDirection = true
                };

                using var reader = new EventLogReader(eventQuery);
                using EventRecord? record = reader.ReadEvent();
                if (record == null)
                {
                    return 0;
                }

                // Event 100 stores the total boot duration in milliseconds.
                var document = XDocument.Parse(record.ToXml());
                XElement? bootTimeData = document.Descendants()
                    .FirstOrDefault(element =>
                        element.Name.LocalName == "Data" &&
                        string.Equals((string?)element.Attribute("Name"), "BootTime", StringComparison.Ordinal));
                if (bootTimeData == null ||
                    !double.TryParse(bootTimeData.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double milliseconds))
                {
                    return 0;
                }

                return milliseconds / 1000.0;
            }
            catch
            {
                return 0;
            }
        }

        internal static string SelectGraphicsCardSummary(IEnumerable<string?> wmiNames, string? primaryGpuName)
        {
            var distinct = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string? raw in wmiNames)
            {
                string trimmed = raw?.Trim() ?? "";
                if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                {
                    distinct.Add(trimmed);
                }
            }

            var physical = distinct.Where(n => !IsVirtualDisplayAdapter(n)).ToList();
            List<string> candidates = physical.Count > 0 ? physical : distinct;

            string primary = primaryGpuName?.Trim() ?? "";
            if (!string.IsNullOrEmpty(primary))
            {
                if (candidates.Count == 0)
                {
                    return primary;
                }

                int matchIndex = candidates.FindIndex(c =>
                    string.Equals(c, primary, StringComparison.OrdinalIgnoreCase) ||
                    c.Contains(primary, StringComparison.OrdinalIgnoreCase) ||
                    primary.Contains(c, StringComparison.OrdinalIgnoreCase));
                if (matchIndex > 0)
                {
                    string matched = candidates[matchIndex];
                    candidates.RemoveAt(matchIndex);
                    candidates.Insert(0, matched);
                }
            }

            return candidates.Count > 0
                ? string.Join(", ", candidates)
                : LocalizationService.Get("Common_NotReported");
        }

        private static bool IsVirtualDisplayAdapter(string name)
        {
            return name.Contains("Microsoft Basic Display", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Microsoft Remote Display", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Microsoft Hyper-V Video", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Parsec Virtual", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Citrix Indirect", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("spacedesk", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("LuminonCore", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Virtual Desktop Monitor", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("Indirect Display", StringComparison.OrdinalIgnoreCase);
        }

        private string QueryMonitorNames()
        {
            try
            {
                using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT UserFriendlyName FROM WmiMonitorID");
                using var results = searcher.Get();
                var names = new List<string>();
                foreach (ManagementObject obj in results)
                {
                    using var row = obj;
                    if (obj["UserFriendlyName"] is ushort[] chars)
                    {
                        var sb = new StringBuilder();
                        foreach (ushort c in chars)
                        {
                            if (c == 0) break;
                            sb.Append((char)c);
                        }
                        string name = sb.ToString().Trim();
                        if (!string.IsNullOrEmpty(name))
                        {
                            names.Add(name);
                        }
                    }
                }

                if (names.Count > 0)
                {
                    return string.Join(", ", names);
                }
            }
            catch
            {
                // Ignore
            }

            return LocalizationService.Get("Common_NotReported");
        }

        internal static string EscapeWqlValue(string? value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return "";
            }

            return value.Replace("\\", "\\\\").Replace("'", "\\'");
        }

        internal static string FormatOsArchitecture(string? rawArchitecture)
        {
            if (string.IsNullOrWhiteSpace(rawArchitecture))
            {
                return Environment.Is64BitOperatingSystem ? "x64" : "x86";
            }

            string lower = rawArchitecture.ToLowerInvariant();
            if (lower.Contains("arm"))
            {
                return lower.Contains("64") ? "ARM64" : "ARM";
            }

            return lower.Contains("64") ? "x64" : "x86";
        }

        internal static string? SelectActiveNetworkSummary(IEnumerable<(string ConnectionId, string Name)> adapters)
        {
            string? virtualFallback = null;
            foreach (var (idRaw, nameRaw) in adapters)
            {
                string name = nameRaw?.Trim() ?? "";
                if (string.IsNullOrEmpty(name))
                {
                    continue;
                }

                string id = string.IsNullOrWhiteSpace(idRaw) ? "Ethernet" : idRaw.Trim();
                if (name.Contains("WARP", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("TAP", StringComparison.OrdinalIgnoreCase) ||
                    name.Contains("VPN", StringComparison.OrdinalIgnoreCase))
                {
                    virtualFallback ??= LocalizationService.Format("System_NetworkFormat", id, name);
                    continue;
                }

                return LocalizationService.Format("System_NetworkFormat", id, name);
            }

            return virtualFallback;
        }

        private static string QueryActiveNetwork()
        {
            try
            {
                var fastAdapters = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(ni => ni.OperationalStatus == OperationalStatus.Up &&
                                 ni.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                 ni.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .Select(ni => (ni.Name, ni.Description));
                string? fastMatch = SelectActiveNetworkSummary(fastAdapters);
                if (!string.IsNullOrEmpty(fastMatch))
                {
                    return fastMatch;
                }
            }
            catch
            {
            }

            try
            {
                using var searcher = new ManagementObjectSearcher(
                    "SELECT NetConnectionID, Name, NetConnectionStatus FROM Win32_NetworkAdapter WHERE NetConnectionStatus = 2");
                using var results = searcher.Get();
                var wmiAdapters = new List<(string ConnectionId, string Name)>();
                foreach (ManagementObject obj in results)
                {
                    using var row = obj;
                    wmiAdapters.Add((
                        obj["NetConnectionID"]?.ToString() ?? "Ethernet",
                        obj["Name"]?.ToString() ?? ""));
                }

                string? wmiMatch = SelectActiveNetworkSummary(wmiAdapters);
                if (!string.IsNullOrEmpty(wmiMatch))
                {
                    return wmiMatch;
                }
            }
            catch
            {
                // Ignore
            }

            return LocalizationService.Get("Common_NotReported");
        }

        internal static (int? BsodCount, int? TdrCount) QuerySystemLogCounters(
            CancellationToken cancellationToken = default)
        {
            const int MaxBsodEvents = 10000;
            int bsodCount = 0;
            int tdrCount = 0;
            try
            {
                string query =
                    "*[System[" +
                    "(EventID=1001 and Provider[@Name='BugCheck' or @Name='Microsoft-Windows-WER-SystemErrorReporting']) " +
                    "or (EventID=4101 and Provider[@Name='Display'])" +
                    "]]";
                var eventQuery = new EventLogQuery("System", PathType.LogName, query)
                {
                    TolerateQueryErrors = true
                };
                using var reader = new EventLogReader(eventQuery);
                while (!cancellationToken.IsCancellationRequested)
                {
                    using var record = reader.ReadEvent();
                    if (record == null)
                    {
                        break;
                    }

                    if (record.Id == 1001)
                    {
                        if (bsodCount < MaxBsodEvents)
                        {
                            bsodCount++;
                        }
                    }
                    else if (record.Id == 4101)
                    {
                        tdrCount++;
                    }
                }

                return (bsodCount, tdrCount);
            }
            catch
            {
                return (null, null);
            }
        }

        internal static string FormatFanSpeeds(IReadOnlyList<FanTelemetry> fans)
        {
            if (fans.Count == 0)
            {
                return "--";
            }

            var sb = new StringBuilder();
            foreach (var fan in fans)
            {
                if (string.IsNullOrWhiteSpace(fan.Name) || fan.Rpm <= 0)
                {
                    continue;
                }

                if (sb.Length > 0)
                {
                    sb.AppendLine();
                }

                string fanName = FanHealthService.GetDisplayName(
                    $"fan:{fan.Name}", fan.Name, false);
                sb.Append(LocalizationService.Format(
                    "System_FanLine",
                    fanName,
                    fan.Rpm,
                    LocalizationService.Get("Main_RpmUnit")));
            }

            return sb.Length > 0 ? sb.ToString() : "--";
        }

        public string GenerateDiagnosticsSnapshot(
            SystemInfoData data,
            HardwareSnapshot snapshot,
            IReadOnlyList<FanHealthStatus>? fanStatuses,
            bool isFahrenheit)
        {
            var sb = new StringBuilder();
            string unit = isFahrenheit ? "F" : "C";

            string FormatTemp(double celsius)
            {
                if (!double.IsFinite(celsius) || celsius <= 0)
                {
                    return "--";
                }

                double value = isFahrenheit ? (celsius * 9 / 5) + 32 : celsius;
                return $"{Math.Round(value).ToString(CultureInfo.InvariantCulture)}°{unit}";
            }

            string FormatPercent(double percent)
            {
                return double.IsFinite(percent) && percent >= 0
                    ? $"{Math.Round(percent).ToString(CultureInfo.InvariantCulture)}%"
                    : "--";
            }

            string FormatWatts(int? watts)
            {
                return watts.HasValue
                    ? $"{watts.Value.ToString(CultureInfo.InvariantCulture)}W"
                    : "--";
            }

            sb.AppendLine($"CryoTray {UpdateService.CurrentVersion}");
            sb.AppendLine($"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            sb.AppendLine($"OS: {data.OperatingSystem}");
            var activeProfile = PowerPlanService.Instance.GetActiveProfile();
            string activeProfileName = activeProfile != null
                ? LocalizationService.GetProfileName(activeProfile)
                : PowerPlanService.Instance.GetInstalledSchemes()
                    .FirstOrDefault(scheme => scheme.IsActive)?.Name ?? "Unknown";
            Guid activeProfileGuid = activeProfile?.SchemeGuid ?? PowerPlanService.Instance.GetActiveSchemeGuid();
            sb.AppendLine($"Power profile: {activeProfileName} ({activeProfileGuid})");
            sb.AppendLine($"CPU: {(string.IsNullOrWhiteSpace(data.ProcessorName) ? snapshot.CpuName : data.ProcessorName)}");
            sb.AppendLine(
                $"  Temp: {FormatTemp(snapshot.CpuTemp)} | Load: {FormatPercent(snapshot.CpuLoad)} | Power: {FormatWatts(snapshot.CpuPackageWatts)}");
            sb.AppendLine($"GPU: {(string.IsNullOrWhiteSpace(data.GraphicsCard) ? snapshot.GpuName : data.GraphicsCard)}");
            var gpuMetrics = new List<string>
            {
                $"Temp: {FormatTemp(snapshot.GpuTemp)}",
                $"Load: {FormatPercent(snapshot.GpuLoad)}",
                $"Power: {FormatWatts(snapshot.GpuPowerWatts)}",
                $"Fan: {(snapshot.GpuFanRpm.HasValue ? $"{snapshot.GpuFanRpm.Value} RPM" : "--")}"
            };
            if (snapshot.GpuHotspotTemp.HasValue && double.IsFinite(snapshot.GpuHotspotTemp.Value) && snapshot.GpuHotspotTemp.Value > 0)
            {
                gpuMetrics.Add($"Hotspot: {FormatTemp(snapshot.GpuHotspotTemp.Value)}");
            }
            if (snapshot.GpuVramTemp.HasValue && double.IsFinite(snapshot.GpuVramTemp.Value) && snapshot.GpuVramTemp.Value > 0)
            {
                gpuMetrics.Add($"VRAM Temp: {FormatTemp(snapshot.GpuVramTemp.Value)}");
            }
            if (snapshot.GpuCoreClockMhz.HasValue && double.IsFinite(snapshot.GpuCoreClockMhz.Value) && snapshot.GpuCoreClockMhz.Value > 0)
            {
                gpuMetrics.Add($"Clock: {Math.Round(snapshot.GpuCoreClockMhz.Value).ToString(CultureInfo.InvariantCulture)} MHz");
            }
            if (snapshot.GpuVramUsedMb.HasValue && snapshot.GpuVramTotalMb.HasValue && snapshot.GpuVramTotalMb.Value > 0)
            {
                gpuMetrics.Add(
                    $"VRAM: {Math.Round(snapshot.GpuVramUsedMb.Value).ToString(CultureInfo.InvariantCulture)} / {Math.Round(snapshot.GpuVramTotalMb.Value).ToString(CultureInfo.InvariantCulture)} MB");
            }
            sb.AppendLine($"  {string.Join(" | ", gpuMetrics)}");
            string ramUsed = double.IsFinite(snapshot.RamUsedGb) && snapshot.RamUsedGb > 0
                ? snapshot.RamUsedGb.ToString("0.0", CultureInfo.InvariantCulture)
                : "--";
            string ramTotal = double.IsFinite(snapshot.RamTotalGb) && snapshot.RamTotalGb > 0
                ? snapshot.RamTotalGb.ToString("0.0", CultureInfo.InvariantCulture)
                : "--";
            sb.AppendLine($"RAM: {ramUsed} / {ramTotal} GB ({FormatPercent(snapshot.RamUsagePercent)})");

            try
            {
                var timer = TimerResolutionService.Instance.GetStatus();
                string currentTimer = double.IsFinite(timer.CurrentMs)
                    ? $"{timer.CurrentMs.ToString("0.000", CultureInfo.InvariantCulture)} ms"
                    : "--";
                string requestedTimer = timer.RequestedMs.HasValue
                    ? $"{timer.RequestedMs.Value.ToString("0.000", CultureInfo.InvariantCulture)} ms"
                    : "Off";
                sb.AppendLine(
                    $"Timer resolution: Mode={timer.Mode} | Current={currentTimer} | Requested={requestedTimer} | Holding={timer.IsHolding} | BatteryPaused={timer.IsPausedOnBattery} | Windows11GlobalRequests={timer.GlobalRequestsEnabled}");

                var purge = StandbyPurgeService.Instance.GetStatus();
                string lastPurge = purge.LastAttemptUtc.HasValue
                    ? $"{purge.LastAttemptUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss} ({(purge.LastSucceeded ? "ok" : "failed")}, freed {MemoryTelemetryService.FormatBytes(purge.LastFreedBytes)})"
                    : "never";
                var purgeSettings = SettingsService.Instance.Current;
                sb.AppendLine(
                    $"Standby auto-purge: Enabled={purge.Enabled} | Free<{purgeSettings.AutoPurgeFreeRamThresholdMb} MB | Standby>{purgeSettings.AutoPurgeStandbyThresholdMb} MB | Cooldown={purgeSettings.AutoPurgeCooldownMinutes} min | DuringGames={purgeSettings.AllowAutoPurgeDuringGames} | Last={lastPurge}");

                var keepAwake = KeepAwakeService.Instance.GetStatus();
                string keepAwakeRemaining = keepAwake.Remaining.HasValue
                    ? $" | Remaining={KeepAwakeService.FormatRemaining(keepAwake.Remaining.Value)}"
                    : string.Empty;
                sb.AppendLine(
                    $"Keep Awake: {keepAwake.Mode}{keepAwakeRemaining} | DisplayMayTurnOff={keepAwake.AllowDisplayOff}");
            }
            catch
            {
                sb.AppendLine("Power utilities: unavailable");
            }

            sb.AppendLine("Fans:");
            if (fanStatuses == null || fanStatuses.Count == 0)
            {
                sb.AppendLine("  --");
            }
            else
            {
                foreach (var fan in fanStatuses)
                {
                    string fanName = FanHealthService.GetDisplayName(fan);
                    string state = fan.State switch
                    {
                        FanHealthState.Armed => "Armed",
                        FanHealthState.IdleAtZero => "Idle at 0 RPM",
                        FanHealthState.Stopped => "Stopped",
                        _ => "Watching"
                    };
                    sb.AppendLine($"  {fanName}: {fan.Rpm} RPM, {state}");
                }
            }

            sb.AppendLine("Drives:");
            if (snapshot.StorageDrives.Count == 0)
            {
                sb.AppendLine("  --");
            }
            else
            {
                foreach (var drive in snapshot.StorageDrives)
                {
                    string driveName = string.IsNullOrWhiteSpace(drive.DriveLetters)
                        ? $"Drive {drive.Index + 1}"
                        : drive.DriveLetters.Trim();
                    string health = drive.SmartHealthPercent.HasValue
                        ? $"{drive.SmartHealthPercent.Value}%"
                        : "--";
                    string status = string.IsNullOrWhiteSpace(drive.StatusText)
                        ? "Unknown"
                        : drive.StatusText.Trim();
                    string separator = driveName.EndsWith(":", StringComparison.Ordinal) ? " " : ": ";
                    sb.AppendLine($"  {driveName}{separator}{health} ({status})");
                }
            }

            return sb.ToString().TrimEnd();
        }

        public string GenerateTextReport(SystemInfoData data)
        {
            var sb = new StringBuilder();
            sb.AppendLine("=================================================");
            sb.AppendLine(LocalizationService.Get("System_ReportTitle"));
            sb.AppendLine(LocalizationService.Format(
                "System_ReportGenerated",
                DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")));
            sb.AppendLine("=================================================");
            sb.AppendLine();
            sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_Pc"), data.PcName));
            sb.AppendLine(LocalizationService.Format(
                "System_ReportLine",
                LocalizationService.Get("System_Processor"),
                $"{data.ProcessorName} ({data.ProcessorCores})"));
            sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_Memory"), data.Memory));
            sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_GraphicsCard"), data.GraphicsCard));
            sb.AppendLine();
            sb.AppendLine(LocalizationService.Get("System_ReportStorage"));
            foreach (var d in data.StorageDevices)
            {
                string free = string.IsNullOrWhiteSpace(d.FreeSpace) ? "" : $" ({d.FreeSpace})";
                sb.AppendLine($"  - {LocalizationService.Format("System_ReportLine", d.Title, d.Subtitle)}{free}");
            }
            sb.AppendLine();
            sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_OperatingSystem"), data.OperatingSystem));
            sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_Uptime"), data.WindowsUptime));
            sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_StartupSpeed"), data.StartupSpeed));
            sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_ReportTempStats"), data.TempStats));
            if (!string.IsNullOrEmpty(data.BatteryHealthSummary))
            {
                sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_BatteryHealth"), data.BatteryHealthSummary));
            }
            if (!string.IsNullOrEmpty(data.BatteryPowerSummary))
            {
                sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_BatteryPower"), data.BatteryPowerSummary));
            }
            if (!string.IsNullOrEmpty(data.BatteryCoolingGainSummary))
            {
                sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_BatteryCoolingGain"), data.BatteryCoolingGainSummary));
            }
            if (!string.IsNullOrEmpty(data.FanSpeeds))
            {
                sb.AppendLine(LocalizationService.Format(
                    "System_ReportLine",
                    LocalizationService.Get("System_FanSpeeds"),
                    data.FanSpeeds));
            }
            sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_Monitors"), data.Monitors));
            sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_Network"), data.Network));
            sb.AppendLine(LocalizationService.Format("System_ReportLine", LocalizationService.Get("System_ReportSystemErrors"), data.SystemErrors));
            sb.AppendLine();
            sb.AppendLine("=================================================");
            return sb.ToString();
        }
    }
}
