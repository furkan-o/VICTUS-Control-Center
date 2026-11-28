using System.IO;
using System.Runtime.InteropServices;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Manages a native Win32 system tray icon (Shell_NotifyIconW) with localized submenus, tooltip telemetry, and power/display hooks.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const int GwlpWndProc = -4;
    private const uint WmNull = 0x0000;
    private const uint WmDestroy = 0x0002;
    private const uint WmDisplayChange = 0x007E;
    private const uint WmPowerBroadcast = 0x0218;
    private const uint WmApp = 0x8000;
    private const uint WmTrayCallback = WmApp + 0x101;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint LrDefaultSize = 0x00000040;

    private const uint MfString = 0x00000000;
    private const uint MfChecked = 0x00000008;
    private const uint MfUnchecked = 0x00000000;
    private const uint MfPopup = 0x00000010;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmLeftAlign = 0x0000;
    private const uint TpmBottomAlign = 0x0020;

    private const uint CmdOpen = 1001;
    private const uint CmdVitals = 1002;
    private const uint CmdPerformance = 1003;
    private const uint CmdGraphics = 1004;
    private const uint CmdLighting = 1005;
    private const uint CmdChargeControl = 1007;
    private const uint CmdSettings = 1006;
    private const uint CmdExit = 1099;

    private const uint CmdPowerEco = 1101;
    private const uint CmdPowerBalanced = 1102;
    private const uint CmdPowerPerformance = 1103;
    private const uint CmdThermalAuto = 1110;
    private const uint CmdThermalQuiet = 1111;
    private const uint CmdThermalMax = 1112;
    private const uint CmdThermalManual = 1113;
    private const uint CmdFanPurgeToggle = 1114;
    private const uint CmdBypassOff = 1120;
    private const uint CmdBypassFullOnce = 1121;
    private const uint CmdBypass1Hour = 1122;
    private const uint CmdBypass2Hours = 1123;
    private const uint CmdWinKeyLockToggle = 1130;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(
        IntPtr hMenu,
        uint uFlags,
        int x,
        int y,
        int nReserved,
        IntPtr hWnd,
        IntPtr prcRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    private readonly IntPtr _hwnd;
    private readonly uint _taskbarCreatedMsg;
    private readonly WndProcDelegate _wndProcDelegate;
    private IntPtr _prevWndProc;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private bool _isAdded;
    private bool _shouldBeVisible;
    private bool _disposed;
    private string _tooltip = "VICTUS Control Center";
    private DateTime _lastTooltipUpdateUtc = DateTime.MinValue;
    private OmenPowerMode _currentPowerMode = OmenPowerMode.Balanced;
    private OmenThermalMode _currentThermalMode = OmenThermalMode.Auto;
    private int _fanPurgeRemainingSeconds;
    private ChargeBypassType _currentBypassMode = ChargeBypassType.Off;
    private int? _bypassRemainingMinutes;
    private bool _winKeyLocked;

    public event Action? OpenRequested;
    public event Action<string>? SectionRequested;
    public event Action? ExitRequested;
    public event Action? PowerBroadcastReceived;
    public event Action? DisplayChanged;
    public event Action<OmenPowerMode>? PowerModeRequested;
    public event Action<OmenThermalMode>? ThermalModeRequested;
    public event Action? FanPurgeToggleRequested;
    public event Action<ChargeBypassRequestDto>? ChargeBypassRequested;
    public event Action? WinKeyLockToggleRequested;

    public bool IsVisible => _isAdded;

    public TrayIconService(IntPtr hwnd)
    {
        _hwnd = hwnd;
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
        _wndProcDelegate = WndProc;
        _prevWndProc = SetWindowLongPtr(_hwnd, GwlpWndProc, Marshal.GetFunctionPointerForDelegate(_wndProcDelegate));
        LoadIconHandle();
    }

    public void SetVisible(bool visible, string? tooltip = null)
    {
        if (_disposed)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(tooltip))
        {
            _tooltip = TruncateTooltip(tooltip);
        }

        _shouldBeVisible = visible;
        if (visible)
        {
            if (_isAdded)
            {
                ModifyIcon();
            }
            else
            {
                AddIcon();
            }
        }
        else if (_isAdded)
        {
            RemoveIcon();
        }
    }

    public void UpdateStatus(ServiceStateDto? state, ChargeControlStatusDto? charge, bool winKeyLocked)
    {
        if (state is not null)
        {
            _currentPowerMode = state.PowerMode;
            _currentThermalMode = state.ThermalMode;
            _fanPurgeRemainingSeconds = state.FanPurgeRemainingSeconds;
        }

        if (charge is not null)
        {
            _currentBypassMode = charge.BypassActive ? charge.BypassMode : ChargeBypassType.Off;
            _bypassRemainingMinutes = charge.BypassRemainingMinutes;
        }

        _winKeyLocked = winKeyLocked;
    }

    public void UpdateTooltip(string tooltip)
    {
        if (_disposed || string.IsNullOrWhiteSpace(tooltip))
        {
            return;
        }

        string truncated = TruncateTooltip(tooltip);
        DateTime now = DateTime.UtcNow;
        if (string.Equals(_tooltip, truncated, StringComparison.Ordinal) ||
            (now - _lastTooltipUpdateUtc).TotalSeconds < 2.0)
        {
            return;
        }

        _tooltip = truncated;
        _lastTooltipUpdateUtc = now;
        if (_isAdded)
        {
            ModifyIcon();
        }
    }

    private void LoadIconHandle()
    {
        try
        {
            string trayIcoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "TrayIcon.ico");
            string fallbackIcoPath = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
            string icoPath = File.Exists(trayIcoPath) ? trayIcoPath : fallbackIcoPath;
            if (File.Exists(icoPath))
            {
                int cx = Math.Max(16, GetSystemMetrics(49)); // SM_CXSMICON
                int cy = Math.Max(16, GetSystemMetrics(50)); // SM_CYSMICON
                IntPtr loaded = LoadImageW(IntPtr.Zero, icoPath, ImageIcon, cx, cy, LrLoadFromFile);
                if (loaded == IntPtr.Zero)
                {
                    loaded = LoadImageW(IntPtr.Zero, icoPath, ImageIcon, 0, 0, LrLoadFromFile | LrDefaultSize);
                }
                if (loaded != IntPtr.Zero)
                {
                    _hIcon = loaded;
                    _ownsIcon = true;
                    return;
                }
            }
        }
        catch
        {
            // Fall through to default Windows application icon.
        }

        // IDI_APPLICATION = 32512 (shared system icon; do not destroy).
        _hIcon = LoadIconW(IntPtr.Zero, new IntPtr(32512));
        _ownsIcon = false;
    }

    private NOTIFYICONDATAW CreateNotifyIconData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WmTrayCallback,
        hIcon = _hIcon,
        szTip = _tooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private void AddIcon()
    {
        var nid = CreateNotifyIconData(NifMessage | NifIcon | NifTip);
        _isAdded = Shell_NotifyIconW(NimAdd, ref nid);
    }

    private void ModifyIcon()
    {
        var nid = CreateNotifyIconData(NifMessage | NifIcon | NifTip);
        Shell_NotifyIconW(NimModify, ref nid);
    }

    private void RemoveIcon()
    {
        if (!_isAdded)
        {
            return;
        }

        var nid = CreateNotifyIconData(0);
        Shell_NotifyIconW(NimDelete, ref nid);
        _isAdded = false;
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            if (_shouldBeVisible)
            {
                _isAdded = false;
                AddIcon();
            }
        }
        else if (msg == WmTrayCallback)
        {
            uint mouseMsg = unchecked((uint)((long)lParam & 0xFFFF));
            switch (mouseMsg)
            {
                case WmLButtonUp:
                case WmLButtonDblClk:
                    OpenRequested?.Invoke();
                    return IntPtr.Zero;

                case WmRButtonUp:
                case WmContextMenu:
                    ShowContextMenu();
                    return IntPtr.Zero;
            }
        }
        else if (msg == WmPowerBroadcast)
        {
            PowerBroadcastReceived?.Invoke();
        }
        else if (msg == WmDisplayChange)
        {
            DisplayChanged?.Invoke();
        }
        else if (msg == WmDestroy)
        {
            RemoveIcon();
        }

        IntPtr prevWndProc = _prevWndProc;
        if (msg == 0x0082 && prevWndProc != IntPtr.Zero) // WM_NCDESTROY: restore original WndProc before handle disappears
        {
            SetWindowLongPtr(_hwnd, GwlpWndProc, prevWndProc);
            _prevWndProc = IntPtr.Zero;
        }

        return prevWndProc != IntPtr.Zero
            ? CallWindowProc(prevWndProc, hWnd, msg, wParam, lParam)
            : IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        var prefs = AppServiceLocator.Preferences;
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdOpen, prefs.GetString("Tray_Open"));
            SetMenuDefaultItem(hMenu, 0, 1);
            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);

            IntPtr hPowerMenu = CreatePopupMenu();
            if (hPowerMenu != IntPtr.Zero)
            {
                AppendCheckedItem(hPowerMenu, CmdPowerEco, prefs.GetString("Mode_Eco"), _currentPowerMode == OmenPowerMode.Eco);
                AppendCheckedItem(hPowerMenu, CmdPowerBalanced, prefs.GetString("Mode_Balanced"), _currentPowerMode == OmenPowerMode.Balanced);
                AppendCheckedItem(hPowerMenu, CmdPowerPerformance, prefs.GetString("Mode_Performance"), _currentPowerMode == OmenPowerMode.Performance);
                AppendMenuW(hMenu, MfString | MfPopup, (UIntPtr)(ulong)hPowerMenu, prefs.GetString("Tray_PowerMode"));
            }

            IntPtr hThermalMenu = CreatePopupMenu();
            if (hThermalMenu != IntPtr.Zero)
            {
                AppendCheckedItem(hThermalMenu, CmdThermalAuto, prefs.GetString("Thermal_Auto"), _currentThermalMode == OmenThermalMode.Auto);
                AppendCheckedItem(hThermalMenu, CmdThermalQuiet, prefs.GetString("Thermal_Quiet"), _currentThermalMode == OmenThermalMode.Quiet);
                AppendCheckedItem(hThermalMenu, CmdThermalMax, prefs.GetString("Thermal_Max"), _currentThermalMode == OmenThermalMode.Max);
                AppendCheckedItem(hThermalMenu, CmdThermalManual, prefs.GetString("Thermal_Manual"), _currentThermalMode == OmenThermalMode.Manual);
                AppendMenuW(hThermalMenu, MfSeparator, UIntPtr.Zero, null);
                string purgeText = _fanPurgeRemainingSeconds > 0
                    ? string.Format(prefs.GetString("Tray_FanPurgeStopFormat"), _fanPurgeRemainingSeconds)
                    : prefs.GetString("Tray_FanPurgeStart");
                AppendCheckedItem(hThermalMenu, CmdFanPurgeToggle, purgeText, _fanPurgeRemainingSeconds > 0);
                AppendMenuW(hMenu, MfString | MfPopup, (UIntPtr)(ulong)hThermalMenu, prefs.GetString("Tray_ThermalMode"));
            }

            IntPtr hBypassMenu = CreatePopupMenu();
            if (hBypassMenu != IntPtr.Zero)
            {
                AppendCheckedItem(hBypassMenu, CmdBypassOff, prefs.GetString("Charge_BypassOff"), _currentBypassMode == ChargeBypassType.Off);
                AppendCheckedItem(hBypassMenu, CmdBypassFullOnce, prefs.GetString("Charge_BypassFullBtn"), _currentBypassMode == ChargeBypassType.UntilFull);
                AppendCheckedItem(hBypassMenu, CmdBypass1Hour, prefs.GetString("Charge_Bypass1HourBtn"), _currentBypassMode == ChargeBypassType.Timed && (_bypassRemainingMinutes ?? 0) <= 75);
                AppendCheckedItem(hBypassMenu, CmdBypass2Hours, prefs.GetString("Charge_Bypass2HoursBtn"), _currentBypassMode == ChargeBypassType.Timed && (_bypassRemainingMinutes ?? 0) > 75);
                AppendMenuW(hMenu, MfString | MfPopup, (UIntPtr)(ulong)hBypassMenu, prefs.GetString("Tray_ChargeBypass"));
            }

            AppendCheckedItem(hMenu, CmdWinKeyLockToggle, prefs.GetString("Perf_WinKeyLock"), _winKeyLocked);
            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);

            AppendMenuW(hMenu, MfString, (UIntPtr)CmdVitals, prefs.GetString("Nav_SystemVitals"));
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdPerformance, prefs.GetString("Nav_PerformanceControl"));
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdGraphics, prefs.GetString("Nav_GraphicsSwitcher"));
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdLighting, prefs.GetString("Nav_Lighting"));
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdChargeControl, prefs.GetString("Nav_ChargeControl"));
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdSettings, prefs.GetString("Nav_Settings"));
            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MfString, (UIntPtr)CmdExit, prefs.GetString("Tray_Exit"));

            GetCursorPos(out POINT pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenu(
                hMenu,
                TpmReturnCmd | TpmRightButton | TpmLeftAlign | TpmBottomAlign,
                pt.X,
                pt.Y,
                0,
                _hwnd,
                IntPtr.Zero);
            PostMessageW(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CmdOpen:
                    OpenRequested?.Invoke();
                    break;
                case CmdVitals:
                    OpenRequested?.Invoke();
                    SectionRequested?.Invoke("SystemVitals");
                    break;
                case CmdPerformance:
                    OpenRequested?.Invoke();
                    SectionRequested?.Invoke("PerformanceControl");
                    break;
                case CmdGraphics:
                    OpenRequested?.Invoke();
                    SectionRequested?.Invoke("GraphicsSwitcher");
                    break;
                case CmdLighting:
                    OpenRequested?.Invoke();
                    SectionRequested?.Invoke("Lighting");
                    break;
                case CmdChargeControl:
                    OpenRequested?.Invoke();
                    SectionRequested?.Invoke("ChargeControl");
                    break;
                case CmdSettings:
                    OpenRequested?.Invoke();
                    SectionRequested?.Invoke("Settings");
                    break;
                case CmdPowerEco:
                    PowerModeRequested?.Invoke(OmenPowerMode.Eco);
                    break;
                case CmdPowerBalanced:
                    PowerModeRequested?.Invoke(OmenPowerMode.Balanced);
                    break;
                case CmdPowerPerformance:
                    PowerModeRequested?.Invoke(OmenPowerMode.Performance);
                    break;
                case CmdThermalAuto:
                    ThermalModeRequested?.Invoke(OmenThermalMode.Auto);
                    break;
                case CmdThermalQuiet:
                    ThermalModeRequested?.Invoke(OmenThermalMode.Quiet);
                    break;
                case CmdThermalMax:
                    ThermalModeRequested?.Invoke(OmenThermalMode.Max);
                    break;
                case CmdThermalManual:
                    ThermalModeRequested?.Invoke(OmenThermalMode.Manual);
                    break;
                case CmdFanPurgeToggle:
                    FanPurgeToggleRequested?.Invoke();
                    break;
                case CmdBypassOff:
                    ChargeBypassRequested?.Invoke(new ChargeBypassRequestDto { BypassType = ChargeBypassType.Off });
                    break;
                case CmdBypassFullOnce:
                    ChargeBypassRequested?.Invoke(new ChargeBypassRequestDto { BypassType = ChargeBypassType.UntilFull });
                    break;
                case CmdBypass1Hour:
                    ChargeBypassRequested?.Invoke(new ChargeBypassRequestDto { BypassType = ChargeBypassType.Timed, Minutes = 60 });
                    break;
                case CmdBypass2Hours:
                    ChargeBypassRequested?.Invoke(new ChargeBypassRequestDto { BypassType = ChargeBypassType.Timed, Minutes = 120 });
                    break;
                case CmdWinKeyLockToggle:
                    WinKeyLockToggleRequested?.Invoke();
                    break;
                case CmdExit:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private static void AppendCheckedItem(IntPtr hMenu, uint cmdId, string label, bool isChecked)
        => AppendMenuW(hMenu, MfString | (isChecked ? MfChecked : MfUnchecked), (UIntPtr)cmdId, label);

    private static string TruncateTooltip(string text)
        => text.Length <= 127 ? text : text[..127];

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        RemoveIcon();

        if (_prevWndProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_hwnd, GwlpWndProc, _prevWndProc);
            _prevWndProc = IntPtr.Zero;
        }

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
    }
}
