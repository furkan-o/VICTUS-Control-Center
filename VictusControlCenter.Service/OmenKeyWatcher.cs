using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace VictusControlCenter.Service;

/// <summary>
/// Listens for HP ACPI-WMI hotkey events (root\wmi hpqBEvnt: EventID=29/4, EventData=8613)
/// and restores or launches VICTUS Control Center in the active interactive user session.
/// </summary>
public sealed class OmenKeyWatcher : IDisposable
{
    public const string ActivateEventName = @"Global\VictusControlCenter_OmenKeyActivate";

    private const int EventBezelButtonPressed = 4;
    private const int EventHotkey = 29;
    private const int OmenKeyIdentifier = 8613; // 0x21A5
    private const long DebounceMs = 350;

    private const uint InvalidSessionId = 0xFFFFFFFF;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, [MarshalAs(UnmanagedType.Bool)] bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken,
        string? lpApplicationName,
        StringBuilder? lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string? lpCurrentDirectory,
        ref STARTUPINFOW lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    private readonly object _syncLock = new();
    private readonly Queue<string> _recentEvents = new();
    private EventWaitHandle? _activateEvent;
    private CancellationTokenSource? _cts;
    private Task? _watchTask;
    private ManagementEventWatcher? _watcher;
    private TaskCompletionSource<bool>? _watcherStoppedTcs;
    private long _lastTriggerTickMs;
    private bool _isSubscribed;
    private string? _lastError;

    public void Start()
    {
        EnsureActivateEvent();

        _cts = new CancellationTokenSource();
        _watchTask = Task.Run(() => WatchLoopAsync(_cts.Token), _cts.Token);
    }

    public void Stop()
    {
        try
        {
            _cts?.Cancel();
        }
        catch
        {
            // Ignore cancellation errors on shutdown.
        }

        StopWatcher();

        try
        {
            _watchTask?.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore wait timeout/cancellation on shutdown.
        }
    }

    public string TriggerTestActivation()
    {
        string result = ActivateOrLaunchApp("manual-test");
        RecordEvent($"TEST => {result}");
        return result;
    }

    public string GetDiagnosticsSummary()
    {
        var sb = new StringBuilder();
        lock (_syncLock)
        {
            sb.AppendLine($"OmenKeyWatcher: Subscribed={_isSubscribed}, ActivateEventReady={_activateEvent is not null}, LastError={_lastError ?? "none"}");
            sb.AppendLine($"Target WMI Event: root\\wmi hpqBEvnt (EventID={EventHotkey}/{EventBezelButtonPressed}, EventData={OmenKeyIdentifier} / 0x{OmenKeyIdentifier:X4})");
            sb.AppendLine("Recent Events:");
            if (_recentEvents.Count == 0)
            {
                sb.AppendLine("  (none)");
            }
            else
            {
                foreach (string entry in _recentEvents)
                {
                    sb.AppendLine($"  {entry}");
                }
            }
        }

        return sb.ToString().TrimEnd();
    }

    private void EnsureActivateEvent()
    {
        lock (_syncLock)
        {
            if (_activateEvent is not null)
            {
                return;
            }

            try
            {
                var security = new EventWaitHandleSecurity();
                security.AddAccessRule(new EventWaitHandleAccessRule(
                    new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                    EventWaitHandleRights.FullControl,
                    AccessControlType.Allow));
                security.AddAccessRule(new EventWaitHandleAccessRule(
                    new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                    EventWaitHandleRights.FullControl,
                    AccessControlType.Allow));
                security.AddAccessRule(new EventWaitHandleAccessRule(
                    new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
                    EventWaitHandleRights.Modify | EventWaitHandleRights.Synchronize,
                    AccessControlType.Allow));

                _activateEvent = EventWaitHandleAcl.Create(
                    initialState: false,
                    mode: EventResetMode.AutoReset,
                    name: ActivateEventName,
                    createdNew: out _,
                    eventSecurity: security);
            }
            catch (Exception ex)
            {
                _lastError = $"Create activate event failed: {ex.Message}";
            }
        }
    }

    private async Task WatchLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TaskCompletionSource<bool> stoppedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_syncLock)
            {
                _watcherStoppedTcs = stoppedTcs;
            }

            try
            {
                StartWatcher(ct);
                await stoppedTcs.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                lock (_syncLock)
                {
                    _isSubscribed = false;
                    _lastError = ex.Message;
                }
            }

            StopWatcher();

            if (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(3000, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }
    }

    private void StartWatcher(CancellationToken ct)
    {
        StopWatcher();
        if (ct.IsCancellationRequested)
        {
            return;
        }

        var scope = new ManagementScope(@"\\.\root\wmi");
        scope.Connect();

        var query = new WqlEventQuery("SELECT * FROM hpqBEvnt");
        var watcher = new ManagementEventWatcher(scope, query);
        watcher.EventArrived += OnHpqBiosEventArrived;
        watcher.Stopped += OnWatcherStopped;
        watcher.Start();

        bool aborted = false;
        lock (_syncLock)
        {
            if (ct.IsCancellationRequested || _cts is null || _cts.IsCancellationRequested)
            {
                aborted = true;
            }
            else
            {
                _watcher = watcher;
                _isSubscribed = true;
                _lastError = null;
            }
        }

        if (aborted)
        {
            try
            {
                watcher.EventArrived -= OnHpqBiosEventArrived;
                watcher.Stopped -= OnWatcherStopped;
                watcher.Stop();
            }
            catch { }
            try { watcher.Dispose(); } catch { }
        }
    }

    private void StopWatcher()
    {
        ManagementEventWatcher? watcher;
        lock (_syncLock)
        {
            watcher = _watcher;
            _watcher = null;
            _isSubscribed = false;
        }

        if (watcher is null)
        {
            return;
        }

        try
        {
            watcher.EventArrived -= OnHpqBiosEventArrived;
            watcher.Stopped -= OnWatcherStopped;
            watcher.Stop();
        }
        catch
        {
            // Ignore WMI stop failures during teardown or service restart.
        }

        try
        {
            watcher.Dispose();
        }
        catch
        {
            // Ignore dispose failures.
        }
    }

    private void OnWatcherStopped(object sender, StoppedEventArgs e)
    {
        TaskCompletionSource<bool>? tcs;
        lock (_syncLock)
        {
            _isSubscribed = false;
            if (e.Status != ManagementStatus.NoError)
            {
                _lastError = $"Watcher stopped: {e.Status}";
            }
            tcs = _watcherStoppedTcs;
        }
        tcs?.TrySetResult(true);
    }

    private void OnHpqBiosEventArrived(object sender, EventArrivedEventArgs e)
    {
        try
        {
            using ManagementBaseObject? evt = e.NewEvent;
            if (evt is null)
            {
                return;
            }

            int eventId = TryGetInt32(evt, "EventID");
            int eventData = TryGetInt32(evt, "EventData");

            bool isOmenKey = eventData == OmenKeyIdentifier &&
                             eventId is EventHotkey or EventBezelButtonPressed;
            if (!isOmenKey)
            {
                RecordEvent($"hpqBEvnt EventID={eventId} EventData={eventData} (0x{eventData:X}) => ignored");
                return;
            }

            long now = Environment.TickCount64;
            lock (_syncLock)
            {
                if (now - _lastTriggerTickMs < DebounceMs)
                {
                    RecordEvent($"hpqBEvnt EventID={eventId} EventData={eventData} => debounced");
                    return;
                }
                _lastTriggerTickMs = now;
            }

            string outcome = ActivateOrLaunchApp($"hpqBEvnt({eventId},{eventData})");
            RecordEvent($"hpqBEvnt EventID={eventId} EventData={eventData} (OMEN Key) => {outcome}");
        }
        catch (Exception ex)
        {
            RecordEvent($"hpqBEvnt handler error: {ex.Message}");
        }
    }

    private string ActivateOrLaunchApp(string source)
    {
        EnsureActivateEvent();

        bool appRunning = IsAppRunningInActiveSession();
        if (appRunning)
        {
            EventWaitHandle? evt;
            lock (_syncLock)
            {
                evt = _activateEvent;
            }
            if (evt is not null)
            {
                try
                {
                    evt.Set();
                    return $"Signaled running app ({source})";
                }
                catch (Exception ex)
                {
                    lock (_syncLock)
                    {
                        _lastError = ex.Message;
                    }
                }
            }
        }

        return LaunchProtocolInActiveUserSession("victuscontrolcenter:", source);
    }

    private static bool IsAppRunningInActiveSession()
    {
        uint activeSession = WTSGetActiveConsoleSessionId();
        if (activeSession == InvalidSessionId)
        {
            return false;
        }

        Process[] procs;
        try
        {
            procs = Process.GetProcessesByName("VictusControlCenter.App");
        }
        catch
        {
            return false;
        }

        try
        {
            foreach (Process p in procs)
            {
                try
                {
                    if ((uint)p.SessionId == activeSession)
                    {
                        return true;
                    }
                }
                catch
                {
                    // Process exited or access denied during enumeration.
                }
            }
            return false;
        }
        finally
        {
            foreach (Process p in procs)
            {
                p.Dispose();
            }
        }
    }

    private string LaunchProtocolInActiveUserSession(string protocolUri, string source)
    {
        uint sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == InvalidSessionId)
        {
            return $"Failed ({source}): no active console session";
        }

        IntPtr userToken = IntPtr.Zero;
        IntPtr envBlock = IntPtr.Zero;
        try
        {
            if (!WTSQueryUserToken(sessionId, out userToken))
            {
                int err = Marshal.GetLastWin32Error();
                _lastError = $"WTSQueryUserToken failed ({err})";
                return $"Failed ({source}): WTSQueryUserToken={err}";
            }

            if (!CreateEnvironmentBlock(out envBlock, userToken, false))
            {
                envBlock = IntPtr.Zero;
            }

            string explorerPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            var cmdLine = new StringBuilder($"\"{explorerPath}\" {protocolUri}");
            var si = new STARTUPINFOW
            {
                cb = Marshal.SizeOf<STARTUPINFOW>(),
                lpDesktop = @"winsta0\default"
            };

            uint flags = CreateNoWindow | (envBlock != IntPtr.Zero ? CreateUnicodeEnvironment : 0);
            if (!CreateProcessAsUserW(
                    userToken,
                    explorerPath,
                    cmdLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    flags,
                    envBlock,
                    null,
                    ref si,
                    out PROCESS_INFORMATION pi))
            {
                int err = Marshal.GetLastWin32Error();
                _lastError = $"CreateProcessAsUserW failed ({err})";
                return $"Failed ({source}): CreateProcessAsUserW={err}";
            }

            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            return $"Launched {protocolUri} in session {sessionId} ({source})";
        }
        catch (Exception ex)
        {
            _lastError = ex.Message;
            return $"Failed ({source}): {ex.Message}";
        }
        finally
        {
            if (envBlock != IntPtr.Zero)
            {
                DestroyEnvironmentBlock(envBlock);
            }

            if (userToken != IntPtr.Zero)
            {
                CloseHandle(userToken);
            }
        }
    }

    private static int TryGetInt32(ManagementBaseObject obj, string propertyName)
    {
        try
        {
            object? value = obj[propertyName];
            return value is null ? -1 : Convert.ToInt32(value);
        }
        catch
        {
            return -1;
        }
    }

    private void RecordEvent(string message)
    {
        lock (_syncLock)
        {
            _recentEvents.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {message}");
            while (_recentEvents.Count > 40)
            {
                _recentEvents.Dequeue();
            }
        }
    }

    public void Dispose()
    {
        Stop();
        _cts?.Dispose();
        lock (_syncLock)
        {
            _activateEvent?.Dispose();
            _activateEvent = null;
        }
    }
}
