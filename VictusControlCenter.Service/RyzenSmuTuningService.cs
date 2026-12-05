using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using LibreHardwareMonitor.Hardware;
using Microsoft.Win32;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Probes and applies AMD Ryzen mobile SMU power limits (STAPM, Slow PPT, Fast PPT, Tctl)
/// and All-Core Curve Optimizer via the signed PawnIO driver + RyzenSMU module.
/// Strictly dormant (never touches PawnIO) when CpuVendor != CpuVendor.Amd.
/// </summary>
public sealed partial class RyzenSmuTuningService : IDisposable
{
    private const uint SmuStatusOk = 1;
    private const uint CmdSetStapmLimit = 0x14;
    private const uint CmdSetFastLimit = 0x15;
    private const uint CmdSetSlowLimit = 0x16;
    private const uint CmdSetTctlTemp = 0x19;
    private const uint CmdCoAllCezanne = 0x55;
    private const uint CmdCoAllPhoenix = 0x4C;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PawnIoOpenDelegate(out IntPtr handle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PawnIoLoadDelegate(IntPtr handle, byte[] blob, UIntPtr size);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PawnIoExecuteDelegate(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPStr)] string name,
        ulong[]? input,
        UIntPtr inSize,
        ulong[]? output,
        UIntPtr outSize,
        out UIntPtr returnSize);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PawnIoCloseDelegate(IntPtr handle);

    [GeneratedRegex(@"Family\s+(\d+)\s+Model\s+(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex CpuIdentifierRegex();

    private readonly object _lock = new();
    private IntPtr _pawnLib;
    private IntPtr _pawnHandle;
    private PawnIoOpenDelegate? _open;
    private PawnIoLoadDelegate? _load;
    private PawnIoExecuteDelegate? _execute;
    private PawnIoCloseDelegate? _close;

    private uint _msgAddr;
    private uint _rspAddr;
    private uint _argAddr;
    private uint _coAllCmd;
    private bool _disposed;

    public bool IsSupported { get; private set; }
    public bool SupportsCurveOptimizer { get; private set; }
    public string CodeName { get; private set; } = string.Empty;
    public string StatusSummary { get; private set; } = string.Empty;

    public void Probe(CpuVendor vendor)
    {
        lock (_lock)
        {
            ResetStateLocked();

            if (_disposed || vendor != CpuVendor.Amd)
            {
                return;
            }

            if (!ResolveCpuFamilyAndModel(out int family, out int model, out string cpuLabel))
            {
                StatusSummary = "AMD CPU family could not be determined.";
                return;
            }

            ResolveMailboxForAmdApu(family, model, out _msgAddr, out _rspAddr, out _argAddr, out _coAllCmd, out string archName);
            CodeName = string.IsNullOrEmpty(archName) ? cpuLabel : archName;
            SupportsCurveOptimizer = _coAllCmd != 0;

            if (_msgAddr == 0)
            {
                IsSupported = false;
                SupportsCurveOptimizer = false;
                StatusSummary = $"Unsupported AMD APU mailbox for family 0x{family:X} model 0x{model:X}.";
                return;
            }

            if (!EnsurePawnModuleLoadedLocked(out string loadErr))
            {
                IsSupported = false;
                SupportsCurveOptimizer = false;
                StatusSummary = loadErr;
                return;
            }

            ulong codeNameId = 0;
            ulong smuVersion = 0;
            try
            {
                ulong[] outBuf = new ulong[1];
                if (_execute!(_pawnHandle, "ioctl_get_code_name", null, UIntPtr.Zero, outBuf, (UIntPtr)1, out UIntPtr ret1) >= 0 &&
                    ret1.ToUInt64() >= 1)
                {
                    codeNameId = outBuf[0];
                }

                if (_execute(_pawnHandle, "ioctl_get_smu_version", null, UIntPtr.Zero, outBuf, (UIntPtr)1, out UIntPtr ret2) >= 0 &&
                    ret2.ToUInt64() >= 1)
                {
                    smuVersion = outBuf[0];
                }
            }
            catch
            {
                // Non-fatal; SMU register verify below checks readability directly.
            }

            if (smuVersion == 0)
            {
                // Verify mailbox response register is readable via PawnIO RyzenSMU.
                if (!TryReadSmuRegisterLocked(_rspAddr, out _))
                {
                    IsSupported = false;
                    SupportsCurveOptimizer = false;
                    StatusSummary = "PawnIO loaded, but AMD SMU mailbox did not respond on this firmware.";
                    return;
                }
            }

            IsSupported = true;
            StatusSummary = smuVersion > 0
                ? $"PawnIO RyzenSMU ready ({CodeName}, SMU {FormatSmuVersion(smuVersion)}, id={codeNameId})"
                : $"PawnIO RyzenSMU ready ({CodeName})";
        }
    }

    public (bool Success, string Status) ApplyLimits(
        int stapmWatts,
        int fastPptWatts,
        int slowPptWatts,
        int tctlTempC,
        int curveOptimizerAllCore)
    {
        lock (_lock)
        {
            if (_disposed || !IsSupported || _pawnHandle == IntPtr.Zero)
            {
                return (false, string.IsNullOrEmpty(StatusSummary) ? "AMD Ryzen SMU unavailable." : StatusSummary);
            }

            int stapm = Math.Clamp(stapmWatts, 15, 100);
            int slow = Math.Clamp(Math.Max(slowPptWatts, stapm), 15, 120);
            int fast = Math.Clamp(Math.Max(fastPptWatts, slow), 20, 140);
            int tctl = Math.Clamp(tctlTempC, 65, 100);
            int coAll = Math.Clamp(curveOptimizerAllCore, -30, 0);

            int okCount = 0;
            int attempted = 0;
            List<string> notes = [];

            void TrySend(string label, uint cmd, uint arg)
            {
                attempted++;
                if (TrySendMailboxLocked(cmd, arg, out uint rsp))
                {
                    okCount++;
                }
                else
                {
                    notes.Add($"{label}:rsp=0x{rsp:X}");
                }
            }

            TrySend("STAPM", CmdSetStapmLimit, (uint)(stapm * 1000));
            TrySend("FastPPT", CmdSetFastLimit, (uint)(fast * 1000));
            TrySend("SlowPPT", CmdSetSlowLimit, (uint)(slow * 1000));
            TrySend("Tctl", CmdSetTctlTemp, (uint)tctl);

            if (SupportsCurveOptimizer && _coAllCmd != 0)
            {
                uint coArg = coAll < 0 ? (uint)(0x100000 - Math.Abs(coAll)) : (uint)coAll;
                TrySend("CO", _coAllCmd, coArg);
            }

            if (okCount == attempted)
            {
                return (true, $"SMU applied ({stapm}W / {slow}W / {fast}W, Tctl {tctl}°C, CO {coAll})");
            }

            if (okCount > 0)
            {
                return (true, $"SMU partial ({okCount}/{attempted}; skipped: {string.Join(", ", notes)})");
            }

            return (false, $"BIOS/AGESA rejected SMU writes ({string.Join(", ", notes)})");
        }
    }

    public void ResetCurveOptimizer()
    {
        lock (_lock)
        {
            if (_disposed || !IsSupported || !SupportsCurveOptimizer || _coAllCmd == 0 || _pawnHandle == IntPtr.Zero)
            {
                return;
            }

            _ = TrySendMailboxLocked(_coAllCmd, 0u, out _);
        }
    }

    private bool TrySendMailboxLocked(uint cmd, uint arg0, out uint response)
    {
        response = 0;
        try
        {
            if (!WaitMailboxReadyLocked())
            {
                return false;
            }

            if (!TryWriteSmuRegisterLocked(_rspAddr, 0))
            {
                return false;
            }

            if (!TryWriteSmuRegisterLocked(_argAddr, arg0))
            {
                return false;
            }

            for (uint offset = 4; offset <= 20; offset += 4)
            {
                _ = TryWriteSmuRegisterLocked(_argAddr + offset, 0);
            }

            if (!TryWriteSmuRegisterLocked(_msgAddr, cmd))
            {
                return false;
            }

            for (int i = 0; i < 400; i++)
            {
                if (TryReadSmuRegisterLocked(_rspAddr, out response) && response != 0)
                {
                    return response == SmuStatusOk;
                }
                Thread.SpinWait(64);
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    private bool WaitMailboxReadyLocked()
    {
        for (int i = 0; i < 200; i++)
        {
            if (TryReadSmuRegisterLocked(_rspAddr, out uint rsp) && rsp != 0)
            {
                return true;
            }
            Thread.SpinWait(32);
        }

        // First call after boot may see RSP == 0 before any command was sent; attempt write anyway if readable.
        return TryReadSmuRegisterLocked(_rspAddr, out _);
    }

    private bool TryReadSmuRegisterLocked(uint addr, out uint value)
    {
        value = 0;
        if (_execute is null || _pawnHandle == IntPtr.Zero)
        {
            return false;
        }

        ulong[] input = [addr];
        ulong[] output = new ulong[1];
        int hr = _execute(_pawnHandle, "ioctl_read_smu_register", input, (UIntPtr)1, output, (UIntPtr)1, out UIntPtr ret);
        if (hr >= 0 && ret.ToUInt64() >= 1)
        {
            value = unchecked((uint)output[0]);
            return true;
        }

        return false;
    }

    private bool TryWriteSmuRegisterLocked(uint addr, uint value)
    {
        if (_execute is null || _pawnHandle == IntPtr.Zero)
        {
            return false;
        }

        ulong[] input = [addr, value];
        int hr = _execute(_pawnHandle, "ioctl_write_smu_register", input, (UIntPtr)2, null, UIntPtr.Zero, out _);
        return hr >= 0;
    }

    private bool EnsurePawnModuleLoadedLocked(out string error)
    {
        error = string.Empty;
        if (_pawnHandle != IntPtr.Zero)
        {
            return true;
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string[] dllCandidates =
        [
            Path.Combine(programFiles, "PawnIO", "PawnIOLib.dll"),
            Path.Combine(AppContext.BaseDirectory, "PawnIOLib.dll"),
            "PawnIOLib.dll"
        ];

        foreach (string dllPath in dllCandidates)
        {
            if (NativeLibrary.TryLoad(dllPath, out IntPtr lib))
            {
                _pawnLib = lib;
                break;
            }
        }

        if (_pawnLib == IntPtr.Zero)
        {
            error = "PawnIO driver library (PawnIOLib.dll) is not installed.";
            return false;
        }

        if (!NativeLibrary.TryGetExport(_pawnLib, "pawnio_open", out IntPtr openPtr) ||
            !NativeLibrary.TryGetExport(_pawnLib, "pawnio_load", out IntPtr loadPtr) ||
            !NativeLibrary.TryGetExport(_pawnLib, "pawnio_execute", out IntPtr execPtr) ||
            !NativeLibrary.TryGetExport(_pawnLib, "pawnio_close", out IntPtr closePtr))
        {
            error = "PawnIOLib.dll exports are incompatible.";
            ClosePawnHandlesLocked();
            return false;
        }

        _open = Marshal.GetDelegateForFunctionPointer<PawnIoOpenDelegate>(openPtr);
        _load = Marshal.GetDelegateForFunctionPointer<PawnIoLoadDelegate>(loadPtr);
        _execute = Marshal.GetDelegateForFunctionPointer<PawnIoExecuteDelegate>(execPtr);
        _close = Marshal.GetDelegateForFunctionPointer<PawnIoCloseDelegate>(closePtr);

        int hrOpen = _open(out IntPtr handle);
        if (hrOpen < 0 || handle == IntPtr.Zero)
        {
            error = $"PawnIO driver unavailable (HRESULT 0x{hrOpen:X8}).";
            ClosePawnHandlesLocked();
            return false;
        }

        byte[]? blob = LoadEmbeddedRyzenSmuBlob();
        if (blob is null || blob.Length == 0)
        {
            error = "Embedded RyzenSMU PawnIO module was not found.";
            try { _close(handle); } catch { }
            ClosePawnHandlesLocked();
            return false;
        }

        int hrLoad = _load(handle, blob, (UIntPtr)blob.Length);
        if (hrLoad < 0)
        {
            error = $"Failed to load RyzenSMU module (HRESULT 0x{hrLoad:X8}).";
            try { _close(handle); } catch { }
            ClosePawnHandlesLocked();
            return false;
        }

        _pawnHandle = handle;
        return true;
    }

    private static byte[]? LoadEmbeddedRyzenSmuBlob()
    {
        try
        {
            Assembly lhmAsm = typeof(Computer).Assembly;
            string? resName = lhmAsm.GetManifestResourceNames()
                .FirstOrDefault(n => n.EndsWith("RyzenSMU.bin", StringComparison.OrdinalIgnoreCase));
            if (resName is null)
            {
                return null;
            }

            using Stream? stream = lhmAsm.GetManifestResourceStream(resName);
            if (stream is null)
            {
                return null;
            }

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static bool ResolveCpuFamilyAndModel(out int family, out int model, out string cpuLabel)
    {
        family = 0;
        model = 0;
        cpuLabel = string.Empty;

        try
        {
            using RegistryKey? cpuKey = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (cpuKey is not null)
            {
                cpuLabel = (cpuKey.GetValue("ProcessorNameString")?.ToString() ?? string.Empty).Trim();
                string identifier = cpuKey.GetValue("Identifier")?.ToString() ?? string.Empty;
                Match match = CpuIdentifierRegex().Match(identifier);
                if (match.Success &&
                    int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out family) &&
                    int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out model))
                {
                    return true;
                }
            }
        }
        catch
        {
            // Ignore registry probe failures.
        }

        return false;
    }

    private static void ResolveMailboxForAmdApu(
        int family,
        int model,
        out uint msgAddr,
        out uint rspAddr,
        out uint argAddr,
        out uint coAllCmd,
        out string archName)
    {
        // AMD Family 17h (Raven/Picasso/Dali, Renoir/Lucienne)
        if (family == 0x17)
        {
            if (model is 0x11 or 0x18 or 0x20)
            {
                msgAddr = 0x03B10530;
                rspAddr = 0x03B1057C;
                argAddr = 0x03B109C4;
                coAllCmd = 0;
                archName = model == 0x18 ? "Picasso" : "Raven/Dali";
                return;
            }

            if (model is 0x60 or 0x68)
            {
                msgAddr = 0x03B10528;
                rspAddr = 0x03B10564;
                argAddr = 0x03B10998;
                coAllCmd = CmdCoAllCezanne;
                archName = model == 0x68 ? "Lucienne" : "Renoir";
                return;
            }
        }

        // AMD Family 19h (Cezanne/Barcelo, Rembrandt, Phoenix/HawkPoint, Mendocino)
        if (family == 0x19)
        {
            msgAddr = 0x03B10528;
            rspAddr = 0x03B10564;
            argAddr = 0x03B10998;

            if (model is 0x50)
            {
                coAllCmd = CmdCoAllCezanne;
                archName = "Cezanne/Barcelo";
                return;
            }

            if (model is 0x40 or 0x44)
            {
                coAllCmd = CmdCoAllPhoenix;
                archName = "Rembrandt";
                return;
            }

            if (model is 0x74 or 0x75 or 0x78 or 0x7C)
            {
                coAllCmd = CmdCoAllPhoenix;
                archName = "Phoenix/HawkPoint";
                return;
            }

            if (model is >= 0xA0 and <= 0xAF)
            {
                coAllCmd = CmdCoAllPhoenix;
                archName = "Mendocino";
                return;
            }

            coAllCmd = CmdCoAllPhoenix;
            archName = $"Zen3/Zen4 (0x{model:X2})";
            return;
        }

        // AMD Family 1Ah (Strix Point / Strix Halo / Krackan)
        if (family == 0x1A)
        {
            msgAddr = 0x03B10928;
            rspAddr = 0x03B10978;
            argAddr = 0x03B10998;
            coAllCmd = CmdCoAllPhoenix;
            archName = "StrixPoint";
            return;
        }

        msgAddr = 0;
        rspAddr = 0;
        argAddr = 0;
        coAllCmd = 0;
        archName = string.Empty;
    }

    private static string FormatSmuVersion(ulong raw)
    {
        uint v = unchecked((uint)raw);
        return $"{(v >> 16) & 0xFF}.{(v >> 8) & 0xFF}.{v & 0xFF}";
    }

    private void ResetStateLocked()
    {
        IsSupported = false;
        SupportsCurveOptimizer = false;
        CodeName = string.Empty;
        StatusSummary = string.Empty;
        _msgAddr = 0;
        _rspAddr = 0;
        _argAddr = 0;
        _coAllCmd = 0;
    }

    private void ClosePawnHandlesLocked()
    {
        if (_pawnHandle != IntPtr.Zero)
        {
            try { _close?.Invoke(_pawnHandle); } catch { }
            _pawnHandle = IntPtr.Zero;
        }

        if (_pawnLib != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_pawnLib); } catch { }
            _pawnLib = IntPtr.Zero;
        }

        _open = null;
        _load = null;
        _execute = null;
        _close = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ResetStateLocked();
            ClosePawnHandlesLocked();
        }
    }
}
