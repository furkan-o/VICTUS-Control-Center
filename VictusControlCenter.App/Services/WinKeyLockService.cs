using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace VictusControlCenter.App.Services;

/// <summary>
/// Blocks Left/Right Windows key presses via WH_KEYBOARD_LL when Game Mode Win Key Lock is enabled.
/// </summary>
public sealed class WinKeyLockService : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public UIntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    private readonly LowLevelKeyboardProc _proc;
    private DispatcherQueue? _uiDispatcher;
    private IntPtr _hookHandle;
    private bool _disposed;

    public WinKeyLockService()
    {
        _proc = HookCallback;
    }

    public void Start(DispatcherQueue uiDispatcher)
    {
        _uiDispatcher = uiDispatcher;
        AppServiceLocator.Preferences.PreferencesChanged += OnPreferencesChanged;
        UpdateHookState();
    }

    private void OnPreferencesChanged()
    {
        _uiDispatcher?.TryEnqueue(UpdateHookState);
    }

    public void UpdateHookState()
    {
        if (_disposed)
        {
            return;
        }

        bool wantHook = AppServiceLocator.Preferences.WinKeyLockEnabled;
        if (wantHook && _hookHandle == IntPtr.Zero)
        {
            using Process curProcess = Process.GetCurrentProcess();
            using ProcessModule? curModule = curProcess.MainModule;
            IntPtr hMod = GetModuleHandleW(curModule?.ModuleName);
            _hookHandle = SetWindowsHookExW(WhKeyboardLl, _proc, hMod, 0);
        }
        else if (!wantHook && _hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && AppServiceLocator.Preferences.WinKeyLockEnabled)
        {
            int msg = wParam.ToInt32();
            if (msg is WmKeyDown or WmSysKeyDown)
            {
                var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                if (info.vkCode is VkLWin or VkRWin)
                {
                    return (IntPtr)1;
                }
            }
        }

        return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        AppServiceLocator.Preferences.PreferencesChanged -= OnPreferencesChanged;

        if (_hookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hookHandle);
            _hookHandle = IntPtr.Zero;
        }
    }
}
