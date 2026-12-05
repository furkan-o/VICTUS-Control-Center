using System.Runtime.InteropServices;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Automatically switches the primary display refresh rate between AC and Battery power states.
/// </summary>
public sealed class DisplayRefreshRateService : IDisposable
{
    private const int EnumCurrentSettings = -1;
    private const uint DmPelsWidth = 0x00080000;
    private const uint DmPelsHeight = 0x00100000;
    private const uint DmBitsPerPel = 0x00040000;
    private const uint DmDisplayFrequency = 0x00400000;
    private const uint CdsUpdateRegistry = 0x00000001;
    private const int DispChangeSuccessful = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        private const int CchDeviceName = 32;
        private const int CchFormName = 32;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchDeviceName)]
        public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public uint dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = CchFormName)]
        public string dmFormName;
        public short dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(string? lpszDeviceName, int iModeNum, ref DEVMODEW lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string? lpszDeviceName, ref DEVMODEW lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    private readonly object _ratesLock = new();
    private List<int>? _cachedSupportedRates;
    private bool _started;
    private bool? _lastOnAc;
    private bool _quietHoursOverrideActive;
    private int _preQuietHoursRefreshRateHz;

    public void Start()
    {
        if (_started)
        {
            return;
        }

        _started = true;
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        // Apply once after startup without continuous background timer polling;
        // AC/DC transitions and display changes arrive via WM_POWERBROADCAST / WM_DISPLAYCHANGE.
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(500).ConfigureAwait(false);
                if (_started)
                {
                    EvaluateAndApply(force: true);
                }
            }
            catch
            {
                // Ignore transient startup display errors.
            }
        });
    }

    public void HandlePowerBroadcast()
    {
        if (_started)
        {
            EvaluateAndApply(force: false);
        }
    }

    public void HandleDisplayChange()
    {
        lock (_ratesLock)
        {
            _cachedSupportedRates = null;
        }

        if (_started)
        {
            EvaluateAndApply(force: true);
        }
    }

    public int GetCurrentRefreshRateHz()
    {
        DEVMODEW dm = CreateDevMode();
        return EnumDisplaySettingsW(null, EnumCurrentSettings, ref dm)
            ? (int)dm.dmDisplayFrequency
            : 0;
    }

    public List<int> GetSupportedRefreshRates()
    {
        lock (_ratesLock)
        {
            if (_cachedSupportedRates is not null)
            {
                return [.. _cachedSupportedRates];
            }
        }

        var rates = new SortedSet<int>();
        DEVMODEW current = CreateDevMode();
        if (!EnumDisplaySettingsW(null, EnumCurrentSettings, ref current))
        {
            return [];
        }

        int modeIndex = 0;
        DEVMODEW mode = CreateDevMode();
        while (EnumDisplaySettingsW(null, modeIndex++, ref mode))
        {
            if (mode.dmPelsWidth == current.dmPelsWidth &&
                mode.dmPelsHeight == current.dmPelsHeight &&
                mode.dmBitsPerPel == current.dmBitsPerPel &&
                mode.dmDisplayFrequency > 0)
            {
                rates.Add((int)mode.dmDisplayFrequency);
            }
            mode = CreateDevMode();
        }

        var result = rates.ToList();
        lock (_ratesLock)
        {
            _cachedSupportedRates = result;
        }

        return [.. result];
    }

    public bool EvaluateAndApply(bool force = false)
    {
        if (_quietHoursOverrideActive)
        {
            return true;
        }

        var prefs = AppServiceLocator.Preferences;
        if (!prefs.AutoRefreshRateEnabled)
        {
            _lastOnAc = null;
            return false;
        }

        if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS status) ||
            (status.ACLineStatus != 0 && status.ACLineStatus != 1))
        {
            return false;
        }

        bool onAc = status.ACLineStatus == 1;
        if (!force && _lastOnAc == onAc)
        {
            // Still verify current refresh rate if it matches target.
            int currentHz = GetCurrentRefreshRateHz();
            int expectedHz = ResolveTargetHz(onAc, prefs);
            if (expectedHz <= 0 || currentHz == expectedHz)
            {
                return true;
            }
        }

        _lastOnAc = onAc;
        int targetHz = ResolveTargetHz(onAc, prefs);
        if (targetHz <= 0)
        {
            return false;
        }

        return TrySetRefreshRateHz(targetHz);
    }

    private int ResolveTargetHz(bool onAc, AppPreferencesService prefs)
    {
        List<int> supported = GetSupportedRefreshRates();
        if (supported.Count == 0)
        {
            return 0;
        }

        int configured = onAc ? prefs.AcRefreshRateHz : prefs.BatteryRefreshRateHz;
        if (configured > 0 && supported.Contains(configured))
        {
            return configured;
        }

        return onAc ? supported[^1] : supported[0];
    }

    public void SetQuietHoursActive(bool active)
    {
        if (active == _quietHoursOverrideActive)
        {
            return;
        }

        _quietHoursOverrideActive = active;
        if (active)
        {
            _preQuietHoursRefreshRateHz = GetCurrentRefreshRateHz();
            List<int> supported = GetSupportedRefreshRates();
            if (supported.Count > 0)
            {
                int targetHz = supported.Contains(60) ? 60 : supported[0];
                TrySetRefreshRateHz(targetHz);
            }
            return;
        }

        if (AppServiceLocator.Preferences.AutoRefreshRateEnabled)
        {
            _ = EvaluateAndApply(force: true);
        }
        else if (_preQuietHoursRefreshRateHz > 0)
        {
            TrySetRefreshRateHz(_preQuietHoursRefreshRateHz);
        }
        _preQuietHoursRefreshRateHz = 0;
    }

    public bool ApplyPresetRefreshRate(int targetHz)
    {
        if (targetHz > 0)
        {
            return TrySetRefreshRateHz(targetHz);
        }

        return EvaluateAndApply(force: true);
    }

    public static bool TrySetRefreshRateHz(int targetHz)
    {
        DEVMODEW dm = CreateDevMode();
        if (!EnumDisplaySettingsW(null, EnumCurrentSettings, ref dm))
        {
            return false;
        }

        if ((int)dm.dmDisplayFrequency == targetHz)
        {
            return true;
        }

        dm.dmDisplayFrequency = (uint)targetHz;
        dm.dmFields = DmPelsWidth | DmPelsHeight | DmBitsPerPel | DmDisplayFrequency;
        int result = ChangeDisplaySettingsExW(null, ref dm, IntPtr.Zero, CdsUpdateRegistry, IntPtr.Zero);
        return result == DispChangeSuccessful;
    }

    private static DEVMODEW CreateDevMode() => new()
    {
        dmSize = (short)Marshal.SizeOf<DEVMODEW>()
    };

    private void OnPreferencesChanged()
    {
        if (AppServiceLocator.Preferences.AutoRefreshRateEnabled)
        {
            EvaluateAndApply(force: true);
        }
    }

    public void Dispose()
    {
        if (!_started)
        {
            return;
        }

        _started = false;
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;
    }
}
