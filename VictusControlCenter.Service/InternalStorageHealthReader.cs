using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using VictusControlCenter.Contracts;

namespace VictusControlCenter.Service;

/// <summary>
/// Queries health telemetry (temperature, health percentage, TBW) strictly for fixed internal NVMe/SATA drives.
/// Avoids LibreHardwareMonitorLib's StorageGroup/DiskInfoToolkit, which hooks WM_DEVICECHANGE and holds
/// persistent SYSTEM handles on plugged-in USB storage devices (blocking tools like Rufus and safe eject).
/// </summary>
internal static class InternalStorageHealthReader
{
    private const uint GenericRead = 0x80000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint FileShareAll = FileShareRead | FileShareWrite | FileShareDelete;
    private const uint OpenExisting = 3;

    private const uint IoctlStorageQueryProperty = 0x002D1400;
    private const int StorageDeviceProperty = 0;
    private const int StorageAdapterProtocolSpecificProperty = 49;
    private const int StorageDeviceProtocolSpecificProperty = 50;
    private const int PropertyStandardQuery = 0;
    private const int ProtocolTypeNvme = 3;
    private const int NvmeDataTypeLogPage = 2;
    private const int NvmeLogPageHealthInfo = 2;

    private const int BusTypeAta = 3;
    private const int BusTypeRaid = 8;
    private const int BusTypeSata = 11;
    private const int BusTypeNvme = 17;
    private const int ErrorAccessDenied = 5;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        byte[] lpInBuffer,
        uint nInBufferSize,
        byte[] lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    public static List<StorageHealthDto> ReadFixedInternalDrives()
    {
        List<StorageHealthDto> results = [];
        List<(string DeviceId, string FriendlyName, int BusType)> disks = EnumerateFixedInternalDisks();
        if (disks.Count == 0)
        {
            return results;
        }

        Dictionary<string, (double? TempC, double? HealthPercent)>? reliabilityCounters = null;

        foreach ((string deviceId, string friendlyName, int busType) in disks)
        {
            try
            {
                double? tempC = null;
                double? healthPct = null;
                double? writtenTb = null;

                if (busType == BusTypeNvme &&
                    int.TryParse(deviceId, out int driveNumber) &&
                    driveNumber >= 0)
                {
                    TryReadNvmeSmartHealth(driveNumber, out tempC, out healthPct, out writtenTb);
                }

                if (!tempC.HasValue || !healthPct.HasValue)
                {
                    reliabilityCounters ??= ReadStorageReliabilityCounters();
                    if (reliabilityCounters.TryGetValue(deviceId, out var counter))
                    {
                        tempC ??= counter.TempC;
                        healthPct ??= counter.HealthPercent;
                    }
                }

                if (tempC.HasValue || healthPct.HasValue || writtenTb.HasValue)
                {
                    results.Add(new StorageHealthDto(friendlyName, tempC, healthPct, writtenTb));
                }
            }
            catch
            {
                // Ignore individual drive errors so a single controller quirk never breaks telemetry.
            }
        }

        return results;
    }

    private static bool IsAllowedFixedBusType(int busType) =>
        busType is BusTypeNvme or BusTypeSata or BusTypeRaid or BusTypeAta;

    private static List<(string DeviceId, string FriendlyName, int BusType)> EnumerateFixedInternalDisks()
    {
        List<(string DeviceId, string FriendlyName, int BusType)> disks = [];
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"ROOT\Microsoft\Windows\Storage",
                "SELECT DeviceId, FriendlyName, BusType FROM MSFT_PhysicalDisk");
            using ManagementObjectCollection collection = searcher.Get();

            foreach (ManagementObject obj in collection)
            {
                using (obj)
                {
                    if (obj["BusType"] is null)
                    {
                        continue;
                    }

                    int busType = Convert.ToInt32(obj["BusType"]);
                    if (!IsAllowedFixedBusType(busType))
                    {
                        continue;
                    }

                    string deviceId = (obj["DeviceId"]?.ToString() ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(deviceId))
                    {
                        continue;
                    }

                    string friendlyName = (obj["FriendlyName"]?.ToString() ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(friendlyName))
                    {
                        friendlyName = busType == BusTypeNvme ? "NVMe Drive" : "Internal Drive";
                    }

                    disks.Add((deviceId, friendlyName, busType));
                }
            }
        }
        catch
        {
            // Ignore WMI storage namespace failures.
        }

        return disks;
    }

    private static Dictionary<string, (double? TempC, double? HealthPercent)> ReadStorageReliabilityCounters()
    {
        Dictionary<string, (double? TempC, double? HealthPercent)> counters = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(
                @"ROOT\Microsoft\Windows\Storage",
                "SELECT DeviceId, Temperature, Wear FROM MSFT_StorageReliabilityCounter");
            using ManagementObjectCollection collection = searcher.Get();

            foreach (ManagementObject obj in collection)
            {
                using (obj)
                {
                    string deviceId = (obj["DeviceId"]?.ToString() ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(deviceId))
                    {
                        continue;
                    }

                    double? tempC = null;
                    if (obj["Temperature"] is not null)
                    {
                        double rawTemp = Convert.ToDouble(obj["Temperature"]);
                        if (rawTemp is >= 5 and <= 110)
                        {
                            tempC = Math.Round(rawTemp, 1);
                        }
                    }

                    double? healthPct = null;
                    if (obj["Wear"] is not null)
                    {
                        double wear = Convert.ToDouble(obj["Wear"]);
                        if (wear is >= 0 and <= 100)
                        {
                            healthPct = Math.Round(Math.Clamp(100.0 - wear, 0.0, 100.0), 0);
                        }
                    }

                    if (tempC.HasValue || healthPct.HasValue)
                    {
                        counters[deviceId] = (tempC, healthPct);
                    }
                }
            }
        }
        catch
        {
            // Ignore reliability counter query failures.
        }

        return counters;
    }

    private static bool TryReadNvmeSmartHealth(
        int driveNumber,
        out double? tempC,
        out double? healthPct,
        out double? writtenTb)
    {
        tempC = null;
        healthPct = null;
        writtenTb = null;

        string path = $@"\\.\PhysicalDrive{driveNumber}";
        using (SafeFileHandle handle = CreateFileW(
            path,
            0,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero))
        {
            if (handle.IsInvalid || !VerifyFixedNvmeDevice(handle))
            {
                return false;
            }

            if (TryQueryNvmeHealthLogPage(handle, out tempC, out healthPct, out writtenTb, out int lastError))
            {
                return true;
            }

            if (lastError != ErrorAccessDenied)
            {
                return false;
            }
        }

        // Some stornvme.sys configurations require GENERIC_READ for ProtocolSpecificProperty IOCTLs.
        using SafeFileHandle readHandle = CreateFileW(
            path,
            GenericRead,
            FileShareAll,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);

        if (readHandle.IsInvalid || !VerifyFixedNvmeDevice(readHandle))
        {
            return false;
        }

        return TryQueryNvmeHealthLogPage(readHandle, out tempC, out healthPct, out writtenTb, out _);
    }

    private static bool VerifyFixedNvmeDevice(SafeFileHandle handle)
    {
        byte[] inBuf = new byte[12];
        byte[] outBuf = new byte[1024];
        BitConverter.TryWriteBytes(inBuf.AsSpan(0, 4), StorageDeviceProperty);
        BitConverter.TryWriteBytes(inBuf.AsSpan(4, 4), PropertyStandardQuery);

        if (!DeviceIoControl(
            handle,
            IoctlStorageQueryProperty,
            inBuf,
            (uint)inBuf.Length,
            outBuf,
            (uint)outBuf.Length,
            out uint bytesReturned,
            IntPtr.Zero))
        {
            return false;
        }

        if (bytesReturned < 36)
        {
            return false;
        }

        bool removableMedia = outBuf[10] != 0;
        int busType = BitConverter.ToInt32(outBuf, 28);
        return !removableMedia && busType == BusTypeNvme;
    }

    private static bool TryQueryNvmeHealthLogPage(
        SafeFileHandle handle,
        out double? tempC,
        out double? healthPct,
        out double? writtenTb,
        out int lastError)
    {
        tempC = null;
        healthPct = null;
        writtenTb = null;
        lastError = 0;

        int[] propertyIds = [StorageAdapterProtocolSpecificProperty, StorageDeviceProtocolSpecificProperty];
        foreach (int propertyId in propertyIds)
        {
            if (TryQueryNvmeHealthLogPageWithProperty(handle, propertyId, out tempC, out healthPct, out writtenTb, out lastError))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryQueryNvmeHealthLogPageWithProperty(
        SafeFileHandle handle,
        int propertyId,
        out double? tempC,
        out double? healthPct,
        out double? writtenTb,
        out int lastError)
    {
        tempC = null;
        healthPct = null;
        writtenTb = null;
        lastError = 0;

        const int queryHeaderSize = 8;
        const int protocolDataSize = 40;
        const int nvmeHealthLogSize = 512;

        byte[] inBuf = new byte[queryHeaderSize + protocolDataSize + nvmeHealthLogSize];
        byte[] outBuf = new byte[queryHeaderSize + protocolDataSize + nvmeHealthLogSize];

        // STORAGE_PROPERTY_QUERY (PropertyId, QueryType) followed by STORAGE_PROTOCOL_SPECIFIC_DATA at offset 8.
        BitConverter.TryWriteBytes(inBuf.AsSpan(0, 4), propertyId);
        BitConverter.TryWriteBytes(inBuf.AsSpan(4, 4), PropertyStandardQuery);
        BitConverter.TryWriteBytes(inBuf.AsSpan(8, 4), ProtocolTypeNvme);
        BitConverter.TryWriteBytes(inBuf.AsSpan(12, 4), NvmeDataTypeLogPage);
        BitConverter.TryWriteBytes(inBuf.AsSpan(16, 4), NvmeLogPageHealthInfo);
        BitConverter.TryWriteBytes(inBuf.AsSpan(20, 4), 0);
        BitConverter.TryWriteBytes(inBuf.AsSpan(24, 4), protocolDataSize);
        BitConverter.TryWriteBytes(inBuf.AsSpan(28, 4), nvmeHealthLogSize);

        if (!DeviceIoControl(
            handle,
            IoctlStorageQueryProperty,
            inBuf,
            (uint)inBuf.Length,
            outBuf,
            (uint)outBuf.Length,
            out uint bytesReturned,
            IntPtr.Zero))
        {
            lastError = Marshal.GetLastWin32Error();
            return false;
        }

        if (bytesReturned < queryHeaderSize + protocolDataSize + 64)
        {
            return false;
        }

        // STORAGE_PROTOCOL_DATA_DESCRIPTOR header is 8 bytes (Version, Size), followed by STORAGE_PROTOCOL_SPECIFIC_DATA.
        int dataOffset = BitConverter.ToInt32(outBuf, 24);
        int dataLen = BitConverter.ToInt32(outBuf, 28);
        int payload = queryHeaderSize + dataOffset;

        if (dataOffset < protocolDataSize || dataLen < 64 || payload < 48 || payload + 64 > outBuf.Length)
        {
            return false;
        }

        ushort tempK = BitConverter.ToUInt16(outBuf, payload + 1);
        if (tempK is >= 278 and <= 388)
        {
            tempC = Math.Round(tempK - 273.15, 1);
        }

        byte pctUsed = outBuf[payload + 5];
        healthPct = Math.Round(Math.Clamp(100.0 - pctUsed, 0.0, 100.0), 0);

        ulong duw = BitConverter.ToUInt64(outBuf, payload + 48);
        if (duw > 0)
        {
            writtenTb = Math.Round(duw * 512_000.0 / 1_000_000_000_000.0, 2);
        }

        return tempC.HasValue || healthPct.HasValue || writtenTb.HasValue;
    }
}
