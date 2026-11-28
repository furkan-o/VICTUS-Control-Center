using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VictusControlCenter.Contracts;

/// <summary>
/// Loads OMEN JSON/JSONC asset files with in-memory caching and implements fan table / EWMA curve helpers.
/// </summary>
public static class OmenDataLoader
{
    public const string RoareeProfileFileName = "HP.Omen.Core.Common.PowerControl.JSON.Roaree_RPLH_N21X2X4X6.json";
    public const string DeviceListFileName = "HP.Omen.Core.Model.Device.JSON.DeviceList.json";
    public const string PerformancePlatformListFileName = "HP.Omen.Core.Model.Device.JSON.PerformancePlatformList.json";
    public const string GpuListFileName = "HP.Omen.Core.Common.JSON.GpuList.json";

    private static readonly ConcurrentDictionary<string, object> FileCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, GpuThermalThreshold?> GpuThresholdCache = new(StringComparer.OrdinalIgnoreCase);
    private static string? _cachedDefaultDataDir;

    public static readonly JsonSerializerOptions JsoncSerializerOptions = new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true
    };

    public static readonly JsonDocumentOptions JsoncDocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Resolves the Assets\OmenData folder from an explicit path, application base directory, or ancestor probe.
    /// </summary>
    public static string ResolveOmenDataDirectory(string? explicitDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory) && Directory.Exists(explicitDirectory))
        {
            return explicitDirectory;
        }

        if (_cachedDefaultDataDir is not null && Directory.Exists(_cachedDefaultDataDir))
        {
            return _cachedDefaultDataDir;
        }

        string appCandidate = Path.Combine(AppContext.BaseDirectory, "Assets", "OmenData");
        if (Directory.Exists(appCandidate))
        {
            _cachedDefaultDataDir = appCandidate;
            return appCandidate;
        }

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            string probe = Path.Combine(dir.FullName, "Assets", "OmenData");
            if (Directory.Exists(probe))
            {
                _cachedDefaultDataDir = probe;
                return probe;
            }
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Assets\\OmenData directory.");
    }

    public static T LoadJsonFile<T>(string fileName, string? dataDirectory = null)
    {
        string dir = ResolveOmenDataDirectory(dataDirectory);
        string fullPath = Path.Combine(dir, fileName);
        string cacheKey = $"{typeof(T).FullName}|{fullPath}";

        return (T)FileCache.GetOrAdd(cacheKey, _ =>
        {
            string json = File.ReadAllText(fullPath);
            return JsonSerializer.Deserialize<T>(json, JsoncSerializerOptions)
                ?? throw new InvalidDataException($"Deserializing '{fullPath}' produced null.");
        });
    }

    public static JsonDocument LoadJsonDocument(string fileName, string? dataDirectory = null)
    {
        string dir = ResolveOmenDataDirectory(dataDirectory);
        string fullPath = Path.Combine(dir, fileName);
        string json = File.ReadAllText(fullPath);
        return JsonDocument.Parse(json, JsoncDocumentOptions);
    }

    public static PowerControlProfile LoadRoareeProfile(string? dataDirectory = null) =>
        LoadJsonFile<PowerControlProfile>(RoareeProfileFileName, dataDirectory);

    public static IReadOnlyList<DeviceEntry> LoadDeviceList(string? dataDirectory = null) =>
        LoadJsonFile<List<DeviceEntry>>(DeviceListFileName, dataDirectory);

    public static IReadOnlyList<PerformancePlatformEntry> LoadPerformancePlatformList(string? dataDirectory = null) =>
        LoadJsonFile<List<PerformancePlatformEntry>>(PerformancePlatformListFileName, dataDirectory);

    public static PerformancePlatformEntry? LoadPerformancePlatformBySsid(string? ssid, string? dataDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(ssid))
        {
            return null;
        }

        string normalized = ssid.Trim();
        return LoadPerformancePlatformList(dataDirectory)
            .FirstOrDefault(x => string.Equals(x.Ssid?.Trim(), normalized, StringComparison.OrdinalIgnoreCase));
    }

    public static PowerControlProfile LoadPowerControlProfileForDevice(
        string? systemId,
        string? cpuName,
        IReadOnlyList<string>? gpuNames,
        out string matchedFileName,
        string? dataDirectory = null)
    {
        matchedFileName = RoareeProfileFileName;
        try
        {
            string dir = ResolveOmenDataDirectory(dataDirectory);
            DeviceEntry? device = !string.IsNullOrWhiteSpace(systemId)
                ? FindDeviceBySsid(systemId.Trim(), dir)?.Device
                : null;
            PerformancePlatformEntry? platform = !string.IsNullOrWhiteSpace(systemId)
                ? LoadPerformancePlatformBySsid(systemId.Trim(), dir)
                : null;

            if (device is not null && !string.IsNullOrWhiteSpace(device.Name))
            {
                string devName = device.Name.Trim();
                if (platform is not null && !string.IsNullOrWhiteSpace(platform.Sku))
                {
                    string exactName = $"HP.Omen.Core.Common.PowerControl.JSON.{devName}_{platform.Sku.Trim()}.json";
                    string exactPath = Path.Combine(dir, exactName);
                    if (File.Exists(exactPath))
                    {
                        matchedFileName = exactName;
                        return LoadJsonFile<PowerControlProfile>(exactName, dir);
                    }
                }

                string[] candidates = Directory.GetFiles(dir, $"HP.Omen.Core.Common.PowerControl.JSON.{devName}*.json");
                if (candidates.Length > 0)
                {
                    string cpuUpper = (cpuName ?? string.Empty).ToUpperInvariant();
                    string gpuJoined = string.Join(" ", gpuNames ?? []).ToUpperInvariant();
                    string? skuUpper = platform?.Sku?.ToUpperInvariant();

                    string bestFile = Path.GetFileName(candidates[0]);
                    int bestScore = int.MinValue;
                    foreach (string candPath in candidates)
                    {
                        string file = Path.GetFileName(candPath);
                        string upper = file.ToUpperInvariant();
                        int score = 0;

                        if (!string.IsNullOrEmpty(skuUpper) && upper.Contains(skuUpper, StringComparison.Ordinal))
                        {
                            score += 100;
                        }
                        if (cpuUpper.Contains("HX", StringComparison.Ordinal) && upper.Contains("HX", StringComparison.Ordinal))
                        {
                            score += 20;
                        }
                        else if (cpuUpper.Contains("-H", StringComparison.Ordinal) && upper.Contains("RPLH_", StringComparison.Ordinal))
                        {
                            score += 15;
                        }
                        if ((gpuJoined.Contains("4060") || gpuJoined.Contains("4070") || gpuJoined.Contains("4050")) &&
                            upper.Contains("N21", StringComparison.Ordinal))
                        {
                            score += 15;
                        }
                        else if ((gpuJoined.Contains("3050") || gpuJoined.Contains("3060") || gpuJoined.Contains("3070") || gpuJoined.Contains("2050")) &&
                                 upper.Contains("N20", StringComparison.Ordinal))
                        {
                            score += 15;
                        }
                        else if ((gpuJoined.Contains("5050") || gpuJoined.Contains("5060") || gpuJoined.Contains("5070") || gpuJoined.Contains("5080")) &&
                                 upper.Contains("N22", StringComparison.Ordinal))
                        {
                            score += 15;
                        }

                        if (score > bestScore)
                        {
                            bestScore = score;
                            bestFile = file;
                        }
                    }

                    matchedFileName = bestFile;
                    return LoadJsonFile<PowerControlProfile>(bestFile, dir);
                }
            }
        }
        catch
        {
            // Fall back to Roaree profile below.
        }

        matchedFileName = RoareeProfileFileName;
        return LoadRoareeProfile(dataDirectory);
    }

    public static (int MinCoreMhz, int MaxCoreMhz, int MinMemMhz, int MaxMemMhz) LoadGpuOcBounds(
        string? systemId,
        string? gpuName,
        string? dataDirectory = null)
    {
        const int defaultMinCore = -200;
        const int defaultMaxCore = 200;
        const int defaultMinMem = -400;
        const int defaultMaxMem = 400;

        try
        {
            string dir = ResolveOmenDataDirectory(dataDirectory);
            DeviceEntry? device = !string.IsNullOrWhiteSpace(systemId)
                ? FindDeviceBySsid(systemId.Trim(), dir)?.Device
                : null;
            if (device is null || string.IsNullOrWhiteSpace(device.Name))
            {
                return (defaultMinCore, defaultMaxCore, defaultMinMem, defaultMaxMem);
            }

            string[] ocFiles = Directory.GetFiles(dir, $"HP.Omen.Core.Common.GpuOC.JSON.GPU_{device.Name.Trim()}*.json");
            if (ocFiles.Length == 0)
            {
                return (defaultMinCore, defaultMaxCore, defaultMinMem, defaultMaxMem);
            }

            string gpuUpper = (gpuName ?? string.Empty).ToUpperInvariant();
            var parsedDocs = new List<GpuOcDocument>(ocFiles.Length);
            foreach (string ocPath in ocFiles)
            {
                GpuOcDocument doc = LoadJsonFile<GpuOcDocument>(Path.GetFileName(ocPath), dir);
                parsedDocs.Add(doc);
                GpuOcInfoEntry? matchedEntry = doc.GpuOcInfo
                    .Where(e => !string.IsNullOrWhiteSpace(e.GpuName) &&
                                gpuUpper.Contains(e.GpuName.Trim(), StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(e => e.GpuName.Trim().Length)
                    .FirstOrDefault();

                if (matchedEntry is not null && TryExtractOcBounds(matchedEntry, defaultMinCore, defaultMinMem, out var bounds))
                {
                    return bounds;
                }
            }

            foreach (GpuOcDocument doc in parsedDocs)
            {
                GpuOcInfoEntry? fallbackEntry = doc.GpuOcInfo.FirstOrDefault();
                if (fallbackEntry is not null && TryExtractOcBounds(fallbackEntry, defaultMinCore, defaultMinMem, out var bounds))
                {
                    return bounds;
                }
            }
        }
        catch
        {
            // Keep safe defaults.
        }

        return (defaultMinCore, defaultMaxCore, defaultMinMem, defaultMaxMem);
    }

    private static bool TryExtractOcBounds(
        GpuOcInfoEntry entry,
        int defaultMinCore,
        int defaultMinMem,
        out (int MinCoreMhz, int MaxCoreMhz, int MinMemMhz, int MaxMemMhz) bounds)
    {
        List<GpuOcMetricSpec>? specs = entry.Performance.Count >= 2
            ? entry.Performance
            : entry.Unleashed;
        if (specs.Count >= 2)
        {
            int minCore = Math.Clamp(Math.Min(specs[0].MinValue, defaultMinCore), -300, 0);
            int maxCore = Math.Clamp(specs[0].MaxValue, 50, 300);
            int minMem = Math.Clamp(Math.Min(specs[1].MinValue, defaultMinMem), -600, 0);
            int maxMem = Math.Clamp(specs[1].MaxValue, 100, 600);
            bounds = (minCore, maxCore, minMem, maxMem);
            return true;
        }

        bounds = default;
        return false;
    }

    public static (DeviceEntry Device, DeviceProductEntry Product)? FindDeviceBySsid(
        string ssid,
        string? dataDirectory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ssid);
        foreach (DeviceEntry device in LoadDeviceList(dataDirectory))
        {
            foreach (DeviceProductEntry product in device.ProductNum)
            {
                if (string.Equals(product.Ssid, ssid, StringComparison.OrdinalIgnoreCase))
                {
                    return (device, product);
                }
            }
        }
        return null;
    }

    public static IReadOnlyList<GpuThermalThreshold> LoadGpuList(string? dataDirectory = null) =>
        LoadJsonFile<List<GpuThermalThreshold>>(GpuListFileName, dataDirectory);

    public static GpuThermalThreshold? GetGpuThreshold(
        string gpuName,
        string platform = "Notebook",
        string? dataDirectory = null)
    {
        string key = $"{platform}|{gpuName}|{dataDirectory ?? string.Empty}";
        return GpuThresholdCache.GetOrAdd(key, _ =>
        {
            IReadOnlyList<GpuThermalThreshold> list = LoadGpuList(dataDirectory);
            GpuThermalThreshold? exact = list.FirstOrDefault(x =>
                string.Equals(x.Platform, platform, StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(x.Gpu) &&
                gpuName.Contains(x.Gpu, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }

            string fallbackName = gpuName.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
                                  gpuName.Contains("RTX", StringComparison.OrdinalIgnoreCase) ||
                                  gpuName.Contains("GTX", StringComparison.OrdinalIgnoreCase)
                ? "NVIDIA Default"
                : gpuName.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                  gpuName.Contains("Radeon", StringComparison.OrdinalIgnoreCase)
                    ? "AMD Default"
                    : "Default";

            return list.FirstOrDefault(x =>
                string.Equals(x.Platform, platform, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(x.Gpu, fallbackName, StringComparison.OrdinalIgnoreCase));
        });
    }

    /// <summary>
    /// Parses the raw byte array returned by BIOS WMI GetFanTable (0x20008 / 0x2F).
    /// Layout: [0]=NumOfFans, [1]=reserved, [2..]=entries of stride (NumOfFans + 1)
    /// containing [fan0_krpm, ..., noise_dB], stopping at an all-zero entry.
    /// </summary>
    public static SwFanControlTable ParseSwFanControlTable(byte[] rawData, byte minRpm = 0)
    {
        ArgumentNullException.ThrowIfNull(rawData);
        if (rawData.Length < 2 || rawData[0] == 0)
        {
            return new SwFanControlTable(0, minRpm, []);
        }

        int numOfFans = rawData[0];
        int stride = numOfFans + 1;
        var levels = new List<FanTableLevelDto>();

        for (int offset = 2, idx = 0; offset + stride <= rawData.Length; offset += stride, idx++)
        {
            bool allZero = true;
            for (int j = 0; j < stride; j++)
            {
                if (rawData[offset + j] != 0)
                {
                    allZero = false;
                    break;
                }
            }
            if (allZero)
            {
                break;
            }

            var rpms = new List<int>(numOfFans);
            for (int f = 0; f < numOfFans; f++)
            {
                rpms.Add(rawData[offset + f] * 100);
            }

            int noiseDb = rawData[offset + numOfFans];
            levels.Add(new FanTableLevelDto
            {
                LevelIndex = idx,
                FanRpms = rpms,
                NoiseDb = noiseDb
            });
        }

        int? minTableFan0Krpm = levels
            .Where(l => l.FanRpms.Count > 0 && l.FanRpms[0] > 0)
            .Select(l => (int?)(l.FanRpms[0] / 100))
            .Min();
        byte effectiveMinKrpm = minTableFan0Krpm is > 0 and <= byte.MaxValue
            ? (byte)(minRpm > 0 ? Math.Min(minRpm, minTableFan0Krpm.Value) : minTableFan0Krpm.Value)
            : minRpm;

        return new SwFanControlTable(numOfFans, effectiveMinKrpm, levels);
    }

    public static FanCurveTableDto ToFanCurveTableDto(SwFanControlPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);
        FanTableProfile t = preset.FanTable;
        return NormalizeFanCurveTable(new FanCurveTableDto
        {
            CpuPoints = ZipCurve(t.CpuTemperatures, t.CpuFanSpeeds),
            GpuPoints = ZipCurve(t.GpuTemperatures, t.GpuFanSpeeds),
            IrPoints = ZipCurve(t.IrTemperatures, t.IrFanSpeeds)
        });
    }

    /// <summary>
    /// Ensures CPU/GPU curves cover desktop-to-load temperatures (35°C..90°C) instead of clamping flat below 50°C,
    /// and expands legacy 2-point IR curves (40..55°C) into a 6-point (30..55°C) adjustable curve.
    /// </summary>
    public static FanCurveTableDto NormalizeFanCurveTable(FanCurveTableDto? table)
    {
        table ??= new FanCurveTableDto();
        return new FanCurveTableDto
        {
            CpuPoints = NormalizeCpuOrGpuPoints(table.CpuPoints),
            GpuPoints = NormalizeCpuOrGpuPoints(table.GpuPoints),
            IrPoints = NormalizeIrPoints(table.IrPoints)
        };
    }

    private static List<FanCurvePointDto> NormalizeCpuOrGpuPoints(List<FanCurvePointDto>? points)
    {
        if (points is null || points.Count == 0)
        {
            return
            [
                new(35, 18), new(45, 20), new(50, 22), new(55, 24), new(60, 26),
                new(65, 29), new(70, 33), new(75, 38), new(80, 44), new(85, 50), new(90, 58)
            ];
        }

        var ordered = points
            .OrderBy(p => p.TemperatureC)
            .GroupBy(p => p.TemperatureC)
            .Select(g => g.Last())
            .ToList();

        // Migrate legacy 9-point (50..90°C) curves by prepending 35°C and 45°C anchor nodes
        if (ordered[0].TemperatureC >= 50)
        {
            int s50 = Math.Clamp(ordered[0].SpeedKrpm, 18, 58);
            int s35 = Math.Clamp(s50 - 4, 18, s50);
            int s45 = Math.Clamp(s50 - 2, s35, s50);
            ordered.Insert(0, new FanCurvePointDto(45, s45));
            ordered.Insert(0, new FanCurvePointDto(35, s35));
        }

        return ordered;
    }

    private static List<FanCurvePointDto> NormalizeIrPoints(List<FanCurvePointDto>? points)
    {
        if (points is null || points.Count == 0)
        {
            return
            [
                new(30, 18), new(35, 20), new(40, 24), new(45, 30), new(50, 38), new(55, 48)
            ];
        }

        var ordered = points
            .OrderBy(p => p.TemperatureC)
            .GroupBy(p => p.TemperatureC)
            .Select(g => g.Last())
            .ToList();

        // Migrate legacy 2-point (40°C, 55°C) IR table into a 6-point (30..55°C) curve
        if (ordered.Count <= 2)
        {
            int s40 = ordered[0].SpeedKrpm <= 0 ? 18 : Math.Clamp(ordered[0].SpeedKrpm, 18, 58);
            int s55 = ordered.Count > 1 ? Math.Clamp(ordered[^1].SpeedKrpm, Math.Max(18, s40), 58) : Math.Clamp(s40 + 20, 18, 58);
            int s30 = Math.Clamp(s40 - 4, 18, s40);
            int s35 = Math.Clamp(s40 - 2, s30, s40);
            int s45 = (int)Math.Round(s40 + (s55 - s40) * (1.0 / 3.0));
            int s50 = (int)Math.Round(s40 + (s55 - s40) * (2.0 / 3.0));
            return
            [
                new(30, s30),
                new(35, s35),
                new(40, s40),
                new(45, Math.Clamp(s45, 18, 58)),
                new(50, Math.Clamp(s50, 18, 58)),
                new(55, s55)
            ];
        }

        return ordered;
    }

    private static List<FanCurvePointDto> ZipCurve(IReadOnlyList<int> temps, IReadOnlyList<int> speeds)
    {
        int count = Math.Min(temps.Count, speeds.Count);
        var points = new List<FanCurvePointDto>(count);
        for (int i = 0; i < count; i++)
        {
            points.Add(new FanCurvePointDto(temps[i], speeds[i]));
        }
        return points;
    }

    /// <summary>
    /// Computes one EWMA step matching OMEN PerformanceControl.dll EWMA::Update.
    /// </summary>
    public static double UpdateEwma(
        double current,
        double target,
        double lambdaIncrease,
        double lambdaDecrease,
        bool isIdle = false)
    {
        double lambda = isIdle
            ? 0.1
            : target >= current
                ? lambdaIncrease
                : lambdaDecrease;
        return lambda * target + (1.0 - lambda) * current;
    }

    /// <summary>
    /// Piece-wise linear fan curve interpolation over temperature/speed arrays.
    /// </summary>
    public static double InterpolateCurve(
        IReadOnlyList<int> temperaturesC,
        IReadOnlyList<int> speedsKrpm,
        double currentTempC)
    {
        int count = Math.Min(temperaturesC.Count, speedsKrpm.Count);
        if (count == 0)
        {
            return 0;
        }
        if (currentTempC <= temperaturesC[0])
        {
            return speedsKrpm[0];
        }
        for (int i = 1; i < count; i++)
        {
            if (currentTempC <= temperaturesC[i])
            {
                double t0 = temperaturesC[i - 1];
                double t1 = temperaturesC[i];
                double s0 = speedsKrpm[i - 1];
                double s1 = speedsKrpm[i];
                if (Math.Abs(t1 - t0) < 1e-6)
                {
                    return s1;
                }
                return s0 + (currentTempC - t0) / (t1 - t0) * (s1 - s0);
            }
        }
        return speedsKrpm[count - 1];
    }
}

public sealed class SwFanControlTable
{
    public const int DefaultMinDb = 33;
    public const int PerformanceMinDb = 42;

    public SwFanControlTable(int numOfFans, byte minLevelKrpm, IReadOnlyList<FanTableLevelDto> levels)
    {
        NumOfFans = numOfFans;
        MinLevelKrpm = minLevelKrpm;
        MinRpm = minLevelKrpm * 100;
        Levels = levels;
        MinDb = DefaultMinDb;
        MaxDb = levels.Count > 0 ? levels[^1].NoiseDb : DefaultMinDb;
        MinRpmPerformanceMode = GetMaxRpmAtOrBelowDb(PerformanceMinDb);
        MaxRpm = GetMaxRpmAtOrBelowDb(MaxDb);
        int maxFan0Rpm = levels
            .Where(l => l.FanRpms.Count > 0)
            .Select(l => l.FanRpms[0])
            .DefaultIfEmpty(MaxRpm)
            .Max();
        MaxLevelKrpm = (maxFan0Rpm > 0 ? maxFan0Rpm : MaxRpm) / 100;
        NumOfLevels = Math.Max(0, MaxLevelKrpm - MinLevelKrpm);
    }

    public int NumOfFans { get; }
    public byte MinLevelKrpm { get; }
    public int MaxLevelKrpm { get; }
    public int MinRpm { get; }
    public int MinDb { get; }
    public int MaxDb { get; }
    public int MinRpmPerformanceMode { get; }
    public int MaxRpm { get; }
    public int NumOfLevels { get; }
    public IReadOnlyList<FanTableLevelDto> Levels { get; }

    public byte PercentToLevelKrpm(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        if (NumOfLevels <= 0)
        {
            return MinLevelKrpm;
        }
        return (byte)Math.Clamp((int)Math.Round(MinLevelKrpm + NumOfLevels * (clamped / 100.0)), 0, byte.MaxValue);
    }

    public (byte Fan0Krpm, byte Fan1Krpm, byte Fan2Krpm) GetSameLevelFans(byte cpuFanKrpm)
    {
        if (cpuFanKrpm == 0)
        {
            return (0, 0, 0);
        }

        FanTableLevelDto? matched = null;
        foreach (FanTableLevelDto level in Levels)
        {
            if (level.FanRpms.Count == 0 || level.FanRpms[0] <= 0)
            {
                continue;
            }

            int rowFan0Krpm = level.FanRpms[0] / 100;
            if (rowFan0Krpm <= cpuFanKrpm)
            {
                matched = level;
            }
            else if (matched is null)
            {
                matched = level;
                break;
            }
        }

        if (matched is null || matched.FanRpms.Count < 2)
        {
            return (cpuFanKrpm, cpuFanKrpm, cpuFanKrpm);
        }

        int baseFan0 = matched.FanRpms[0] / 100;
        int baseFan1 = matched.FanRpms[1] / 100;
        int baseFan2 = matched.FanRpms.Count > 2 ? matched.FanRpms[2] / 100 : baseFan1;

        byte fan1 = (byte)Math.Clamp(cpuFanKrpm + (baseFan1 - baseFan0), 0, byte.MaxValue);
        byte fan2 = (byte)Math.Clamp(cpuFanKrpm + (baseFan2 - baseFan0), 0, byte.MaxValue);
        return (cpuFanKrpm, fan1, fan2);
    }

    public byte PercentToFanKrpm(int percent, int fanIndex)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        int minKrpm = int.MaxValue;
        int maxKrpm = 0;

        foreach (FanTableLevelDto level in Levels)
        {
            if (fanIndex < level.FanRpms.Count && level.FanRpms[fanIndex] > 0)
            {
                int krpm = level.FanRpms[fanIndex] / 100;
                if (krpm < minKrpm) minKrpm = krpm;
                if (krpm > maxKrpm) maxKrpm = krpm;
            }
        }

        if (minKrpm == int.MaxValue || maxKrpm <= 0)
        {
            return PercentToLevelKrpm(clamped);
        }

        if (maxKrpm <= minKrpm)
        {
            return (byte)Math.Clamp(minKrpm, 0, byte.MaxValue);
        }

        return (byte)Math.Clamp((int)Math.Round(minKrpm + (maxKrpm - minKrpm) * (clamped / 100.0)), 0, byte.MaxValue);
    }

    public int GetMaxRpmAtOrBelowDb(int targetDb)
    {
        int best = 0;
        foreach (FanTableLevelDto level in Levels)
        {
            if (level.NoiseDb <= targetDb && level.FanRpms.Count > 0)
            {
                best = Math.Max(best, level.FanRpms.Max());
            }
        }
        return best;
    }
}

public sealed class DeviceEntry
{
    public string Name { get; set; } = string.Empty;
    public int ChipsetVendor { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public List<DeviceProductEntry> ProductNum { get; set; } = [];
    public List<string> Feature { get; set; } = [];
    public List<string> BackgroundFeature { get; set; } = [];
}

public sealed class DeviceProductEntry
{
    [JsonPropertyName("SSID")]
    public string Ssid { get; set; } = string.Empty;

    public List<string> PlugAbleFeatures { get; set; } = [];
    public List<string> BackgroundPlugAbleFeatures { get; set; } = [];
}

public sealed class GpuThermalThreshold
{
    public string Platform { get; set; } = string.Empty;

    [JsonPropertyName("GPU")]
    public string Gpu { get; set; } = string.Empty;

    public int Normal { get; set; }
    public int Warning { get; set; }
}

public sealed class PowerControlProfile
{
    public int Version { get; set; }
    public double WorkingRatioPL1 { get; set; }
    public double Decrease { get; set; }
    public double Increase { get; set; }
    public int PL1DeltaValue { get; set; }
    public int RecorderLong { get; set; }
    public int RecorderShort { get; set; }
    public int NbPL1LowerBoundMaxQ { get; set; }
    public int NbPL1LowerBoundMaxP { get; set; }
    public int IntervalHeartbeat { get; set; }
    public int IntervalAlgoLong { get; set; }
    public int IntervalAlgoShort { get; set; }
    public int PL1DefaultValueI5 { get; set; }
    public int NbPL1UpperBound { get; set; }
    public int NbPL1UpperBoundDefault { get; set; }
    public int NbPL1UpperBoundPerformance { get; set; }
    public bool TppSupport { get; set; }
    public int TppSupportVersion { get; set; }
    public int TppMaxValue { get; set; }
    public List<int> IrGpsThreshold { get; set; } = [];
    public List<int> IrOverheatThreshold { get; set; } = [];
    public List<int> IrPl1Threshold { get; set; } = [];
    public List<int> IrReleaseThreshold { get; set; } = [];
    public List<int> NbPL1LowerBound { get; set; } = [];
    public int IrCycle { get; set; }
    public int IrOverheatPl1Reduce { get; set; }
    public int IrPl1Reduce { get; set; }
    public int TemperatureThrottlingBalance { get; set; }
    public int TemperatureThrottlingPerformance { get; set; }
    public bool PpabOnInPerformanceMode { get; set; }
    public bool PpabOffWhenIrOverheat { get; set; }
    [JsonPropertyName("PL4_Threshold")]
    public int PL4Threshold { get; set; }
    public PowerControlGpuSettings GpuSettings { get; set; } = new();
    public SwFanControlPreset SwFanControlCustomDefault { get; set; } = new();
    public SwFanControlPreset SwFanControlCustomPerformance { get; set; } = new();
    public SwFanControlPreset SwFanControlCustomFanCurve { get; set; } = new();
}

public sealed class PowerControlGpuSettings
{
    public int UsageThreshold { get; set; }
    public int DataCount { get; set; }
    public int UsageCount { get; set; }
    public int UsageGaming { get; set; }
    public int UsageVideo { get; set; }
}

public sealed class SwFanControlPreset
{
    public FanTableProfile FanTable { get; set; } = new();
    public FanCurveBoundary? Boundary { get; set; }

    [JsonPropertyName("Lamda_Increase")]
    public double LambdaIncrease { get; set; } = 0.1;

    [JsonPropertyName("Lamda_Decrease")]
    public double LambdaDecrease { get; set; } = 0.1;
}

public sealed class FanTableProfile
{
    [JsonPropertyName("Fan_Table_CPU_Temperature_List")]
    public List<int> CpuTemperatures { get; set; } = [];

    [JsonPropertyName("Fan_Table_CPU_Fan_Speed_List")]
    public List<int> CpuFanSpeeds { get; set; } = [];

    [JsonPropertyName("Fan_Table_GPU_Temperature_List")]
    public List<int> GpuTemperatures { get; set; } = [];

    [JsonPropertyName("Fan_Table_GPU_Fan_Speed_List")]
    public List<int> GpuFanSpeeds { get; set; } = [];

    [JsonPropertyName("Fan_Table_IR_Temperature_List")]
    public List<int> IrTemperatures { get; set; } = [];

    [JsonPropertyName("Fan_Table_IR_Fan_Speed_List")]
    public List<int> IrFanSpeeds { get; set; } = [];
}

public sealed class FanCurveBoundary
{
    [JsonPropertyName("CPU_Fan_Speed_Upper_Bound_List")]
    public List<int> CpuUpperBounds { get; set; } = [];

    [JsonPropertyName("CPU_Fan_Speed_Lower_Bound_List")]
    public List<int> CpuLowerBounds { get; set; } = [];

    [JsonPropertyName("GPU_Fan_Speed_Upper_Bound_List")]
    public List<int> GpuUpperBounds { get; set; } = [];

    [JsonPropertyName("GPU_Fan_Speed_Lower_Bound_List")]
    public List<int> GpuLowerBounds { get; set; } = [];

    [JsonPropertyName("IR_Fan_Speed_Upper_Bound_List")]
    public List<int> IrUpperBounds { get; set; } = [];

    [JsonPropertyName("IR_Fan_Speed_Lower_Bound_List")]
    public List<int> IrLowerBounds { get; set; } = [];
}

public sealed class PerformancePlatformEntry
{
    [JsonPropertyName("SSID")]
    public string Ssid { get; set; } = string.Empty;

    public bool AlwaysSupport { get; set; }
    public bool IsPowerAwareSupported { get; set; }
    public bool IsMaxFanSupported { get; set; }
    public string? Sku { get; set; }
}

public sealed class GpuOcDocument
{
    public int Version { get; set; }

    [JsonPropertyName("GPUOCInfo")]
    public List<GpuOcInfoEntry> GpuOcInfo { get; set; } = [];
}

public sealed class GpuOcInfoEntry
{
    [JsonPropertyName("GPUName")]
    public string GpuName { get; set; } = string.Empty;

    public List<GpuOcMetricSpec> Unleashed { get; set; } = [];
    public List<GpuOcMetricSpec> Performance { get; set; } = [];
    public List<GpuOcMetricSpec> Balanced { get; set; } = [];

    [JsonPropertyName("ECO")]
    public List<GpuOcMetricSpec> Eco { get; set; } = [];
}

public sealed class GpuOcMetricSpec
{
    [JsonPropertyName("OCValue")]
    public int OcValue { get; set; }

    public int MinValue { get; set; }
    public int MaxValue { get; set; }
}
