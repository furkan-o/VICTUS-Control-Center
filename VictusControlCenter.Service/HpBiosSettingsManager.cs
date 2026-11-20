using System.Management;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Queries and updates supported HP InstrumentedBIOS toggles (Action Keys, Fan Always On, USB Charging)
/// via root\hp\InstrumentedBIOS (HP_BIOSSetting / HP_BIOSSettingInterface).
/// </summary>
public sealed class HpBiosSettingsManager
{
    private const string HpInstrumentedBiosNamespace = @"root\hp\InstrumentedBIOS";

    private sealed class ToggleSpec
    {
        public string Key { get; init; } = string.Empty;
        public string DisplayName { get; init; } = string.Empty;
        public string[] MatchNames { get; init; } = [];
    }

    private static readonly ToggleSpec[] Specs =
    [
        new ToggleSpec
        {
            Key = "action_keys",
            DisplayName = "Action Keys Mode (Fn Lock)",
            MatchNames = ["Action Keys Mode", "Fn Key Switch"]
        },
        new ToggleSpec
        {
            Key = "fan_always_on",
            DisplayName = "Fan Always On (AC)",
            MatchNames = ["Fan Always on while on AC Power", "Fan Always On"]
        },
        new ToggleSpec
        {
            Key = "usb_charging",
            DisplayName = "USB Charging When Off",
            MatchNames = ["USB Charging", "USB Charging When Off", "Always On USB"]
        }
    ];

    private readonly object _lock = new();
    private List<BiosToggleItemDto>? _cachedItems;
    private readonly Dictionary<string, (string BiosName, string RawValue, bool IsReadOnly)> _cachedRaw = new(StringComparer.OrdinalIgnoreCase);

    public List<BiosToggleItemDto> GetToggles(bool forceRefresh = false)
    {
        lock (_lock)
        {
            if (_cachedItems is not null && !forceRefresh)
            {
                return CloneList(_cachedItems);
            }

            RefreshLocked();
            return CloneList(_cachedItems ?? []);
        }
    }

    public (bool Success, string? Error, List<BiosToggleItemDto> Items) SetToggle(string key, bool enabled)
    {
        lock (_lock)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return (false, "BIOS toggle key is required.", GetToggles(forceRefresh: false));
            }

            if (_cachedItems is null || !_cachedRaw.ContainsKey(key))
            {
                RefreshLocked();
            }

            if (!_cachedRaw.TryGetValue(key, out var meta))
            {
                return (false, $"BIOS setting '{key}' is not exposed on this system.", CloneList(_cachedItems ?? []));
            }

            if (meta.IsReadOnly)
            {
                return (false, $"BIOS setting '{meta.BiosName}' is read-only.", CloneList(_cachedItems ?? []));
            }

            string targetValue = ResolveTargetOption(meta.RawValue, enabled);
            try
            {
                var scope = new ManagementScope(HpInstrumentedBiosNamespace);
                scope.Connect();

                using var ifaceSearcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT * FROM HP_BIOSSettingInterface"));
                using var ifaceResults = ifaceSearcher.Get();

                uint lastReturnCode = 0xFFFF;
                bool invoked = false;

                foreach (ManagementObject iface in ifaceResults)
                {
                    using (iface)
                    {
                        foreach (string pwd in new[] { string.Empty, "<utf-16/>" })
                        {
                            using ManagementBaseObject inParams = iface.GetMethodParameters("SetBIOSSetting");
                            inParams["Name"] = meta.BiosName;
                            inParams["Value"] = targetValue;
                            inParams["Password"] = pwd;

                            using ManagementBaseObject? outParams = iface.InvokeMethod("SetBIOSSetting", inParams, null);
                            invoked = true;
                            lastReturnCode = outParams?["Return"] is not null ? Convert.ToUInt32(outParams["Return"]) : 0u;
                            if (lastReturnCode == 0)
                            {
                                break;
                            }
                        }

                        if (lastReturnCode == 0)
                        {
                            break;
                        }
                    }
                }

                if (!invoked)
                {
                    return (false, "HP_BIOSSettingInterface is unavailable on this platform.", CloneList(_cachedItems ?? []));
                }

                if (lastReturnCode != 0)
                {
                    string reason = lastReturnCode switch
                    {
                        1 => "Not Supported by BIOS",
                        2 => "Unspecified BIOS Error",
                        3 => "Operation Timed Out",
                        4 => "Operation Failed",
                        5 => "Invalid Parameter",
                        6 => "Access Denied (BIOS setup password required or locked by firmware)",
                        _ => $"BIOS Return Code {lastReturnCode}"
                    };
                    return (false, $"Failed to set {meta.BiosName} to {targetValue}: {reason}.", CloneList(_cachedItems ?? []));
                }

                RefreshLocked();
                return (true, null, CloneList(_cachedItems ?? []));
            }
            catch (Exception ex)
            {
                return (false, $"WMI SetBIOSSetting error: {ex.Message}", CloneList(_cachedItems ?? []));
            }
        }
    }

    private void RefreshLocked()
    {
        _cachedRaw.Clear();
        var discovered = new Dictionary<string, (string BiosName, string RawValue, bool IsReadOnly)>(StringComparer.OrdinalIgnoreCase);

        try
        {
            var scope = new ManagementScope(HpInstrumentedBiosNamespace);
            scope.Connect();

            ManagementObjectCollection? results = null;
            try
            {
                using var searcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT Name, Value, IsReadOnly FROM HP_BIOSSetting"));
                results = searcher.Get();
            }
            catch
            {
                using var fallbackSearcher = new ManagementObjectSearcher(scope, new SelectQuery("SELECT Name, Value FROM HP_BIOSSetting"));
                results = fallbackSearcher.Get();
            }

            using (results)
            {
                foreach (ManagementObject obj in results)
                {
                    using (obj)
                    {
                        string? name = obj["Name"]?.ToString()?.Trim();
                        string? val = obj["Value"]?.ToString()?.Trim();
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(val))
                        {
                            continue;
                        }

                        bool isReadOnly = false;
                        try
                        {
                            object? roObj = obj["IsReadOnly"];
                            if (roObj is not null)
                            {
                                isReadOnly = Convert.ToBoolean(roObj);
                            }
                        }
                        catch
                        {
                            // Property absent on some BIOS versions.
                        }

                        discovered[name] = (name, val, isReadOnly);
                    }
                }
            }
        }
        catch
        {
            // HP InstrumentedBIOS namespace absent or inaccessible.
        }

        var items = new List<BiosToggleItemDto>(Specs.Length);
        foreach (ToggleSpec spec in Specs)
        {
            (string BiosName, string RawValue, bool IsReadOnly)? match = null;
            foreach (string candidateName in spec.MatchNames)
            {
                if (discovered.TryGetValue(candidateName, out var exact))
                {
                    match = exact;
                    break;
                }
            }

            if (match is null)
            {
                foreach (string candidateName in spec.MatchNames)
                {
                    var partial = discovered.Values.FirstOrDefault(v =>
                        v.BiosName.Contains(candidateName, StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(partial.BiosName))
                    {
                        match = partial;
                        break;
                    }
                }
            }

            if (match is { } found)
            {
                _cachedRaw[spec.Key] = found;
                bool enabled = ParseActiveEnabled(found.RawValue);
                items.Add(new BiosToggleItemDto
                {
                    Key = spec.Key,
                    BiosName = found.BiosName,
                    DisplayName = spec.DisplayName,
                    Supported = true,
                    IsReadOnly = found.IsReadOnly,
                    Enabled = enabled,
                    RawValue = found.RawValue
                });
            }
            else
            {
                items.Add(new BiosToggleItemDto
                {
                    Key = spec.Key,
                    BiosName = spec.MatchNames[0],
                    DisplayName = spec.DisplayName,
                    Supported = false,
                    IsReadOnly = true,
                    Enabled = false,
                    RawValue = "Unsupported"
                });
            }
        }

        _cachedItems = items;
    }

    private static bool ParseActiveEnabled(string rawValue)
    {
        foreach (string token in rawValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (token.StartsWith('*'))
            {
                string active = token.TrimStart('*').Trim();
                return active.StartsWith("Enable", StringComparison.OrdinalIgnoreCase) ||
                       active.Equals("On", StringComparison.OrdinalIgnoreCase) ||
                       active.Equals("Yes", StringComparison.OrdinalIgnoreCase) ||
                       active.Equals("1", StringComparison.OrdinalIgnoreCase);
            }
        }

        return rawValue.StartsWith("Enable", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveTargetOption(string rawValue, bool enabled)
    {
        foreach (string rawOpt in rawValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string opt = rawOpt.TrimStart('*').Trim();
            if (enabled && (opt.StartsWith("Enable", StringComparison.OrdinalIgnoreCase) || opt.Equals("On", StringComparison.OrdinalIgnoreCase)))
            {
                return opt;
            }
            if (!enabled && (opt.StartsWith("Disable", StringComparison.OrdinalIgnoreCase) || opt.Equals("Off", StringComparison.OrdinalIgnoreCase)))
            {
                return opt;
            }
        }

        return enabled ? "Enable" : "Disable";
    }

    private static List<BiosToggleItemDto> CloneList(IEnumerable<BiosToggleItemDto> src) =>
        src.Select(i => new BiosToggleItemDto
        {
            Key = i.Key,
            BiosName = i.BiosName,
            DisplayName = i.DisplayName,
            Supported = i.Supported,
            IsReadOnly = i.IsReadOnly,
            Enabled = i.Enabled,
            RawValue = i.RawValue
        }).ToList();
}
