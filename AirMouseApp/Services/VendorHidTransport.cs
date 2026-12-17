using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AirMouseApp.Models;
using Microsoft.Win32.SafeHandles;

namespace AirMouseApp.Services;

public sealed record TelemetrySample(
    float Pitch,
    float Roll,
    float Yaw,
    bool ClutchHeld,
    bool MacroMode,
    bool DwellOn,
    byte ActiveDpiIdx,
    byte PhysBtnMask,
    byte FwMinor);

public sealed class VendorHidTransport : IDisposable
{
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint DigcfPresent = 0x00000002;
    private const uint DigcfDeviceInterface = 0x00000010;
    private const ushort VendorUsagePage = 0xFF00;

    private SafeFileHandle? _handle;
    private FileStream? _stream;
    private CancellationTokenSource? _readCts;
    private int _inputReportLen = 11;
    private int _outputReportLen = 65;
    private int _featureReportLen = 21;

    public bool IsOpen => _handle != null && !_handle.IsInvalid && !_handle.IsClosed;

    public event Action<TelemetrySample>? TelemetryReceived;
    public event Action<byte, byte>? OtaStatusReceived;
    public event Action<byte[], bool>? MacroConfigReceived;
    public event Action<byte>? CalStatusReceived;

    public bool TryOpen(string? macHexNoColons = null)
    {
        Close();

        HidD_GetHidGuid(out Guid hidGuid);
        IntPtr devInfo = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
        {
            return false;
        }

        try
        {
            var ifaceData = new SpDeviceInterfaceData { cbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
            uint index = 0;

            while (SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref hidGuid, index++, ref ifaceData))
            {
                uint requiredSize = 0;
                SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, IntPtr.Zero, 0, out requiredSize, IntPtr.Zero);
                if (requiredSize == 0) continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(devInfo, ref ifaceData, detailBuf, requiredSize, out _, IntPtr.Zero))
                    {
                        continue;
                    }

                    string? devicePath = Marshal.PtrToStringAuto(IntPtr.Add(detailBuf, 4));
                    if (string.IsNullOrEmpty(devicePath)) continue;

                    if (!string.IsNullOrEmpty(macHexNoColons) &&
                        !devicePath.Contains(macHexNoColons, StringComparison.OrdinalIgnoreCase) &&
                        !devicePath.Contains("vid&02ac05_pid&0a82", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var handle = CreateFile(
                        devicePath,
                        GenericRead | GenericWrite,
                        FileShareRead | FileShareWrite,
                        IntPtr.Zero,
                        OpenExisting,
                        FileFlagOverlapped,
                        IntPtr.Zero);

                    if (handle.IsInvalid)
                    {
                        handle.Dispose();
                        continue;
                    }

                    if (!HidD_GetPreparsedData(handle, out IntPtr preparsed))
                    {
                        handle.Dispose();
                        continue;
                    }

                    try
                    {
                        if (HidP_GetCaps(preparsed, out HidpCaps caps) >= 0 && caps.UsagePage == VendorUsagePage)
                        {
                            _handle = handle;
                            _inputReportLen = Math.Max((int)caps.InputReportByteLength, 11);
                            _outputReportLen = Math.Max((int)caps.OutputReportByteLength, 65);
                            _featureReportLen = Math.Max((int)caps.FeatureReportByteLength, 21);
                            _stream = new FileStream(_handle, FileAccess.ReadWrite, _inputReportLen, isAsync: true);
                            StartReadLoop();
                            return true;
                        }
                    }
                    finally
                    {
                        HidD_FreePreparsedData(preparsed);
                    }

                    handle.Dispose();
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }

        return false;
    }

    public AirMouseConfig? ReadConfig()
    {
        if (!IsOpen || _handle == null) return null;
        byte[] buf = new byte[_featureReportLen];
        buf[0] = 5; // Report ID 5
        if (!HidD_GetFeature(_handle, buf, (uint)buf.Length))
        {
            return null;
        }
        var payload = new byte[AirMouseConfig.PacketSize];
        Buffer.BlockCopy(buf, 1, payload, 0, AirMouseConfig.PacketSize);
        return AirMouseConfig.TryParse(payload, out var cfg) ? cfg : null;
    }

    public bool WriteConfig(AirMouseConfig cfg)
    {
        if (!IsOpen || _handle == null) return false;
        byte[] payload = cfg.ToBytes();
        byte[] buf = new byte[_featureReportLen];
        buf[0] = 5; // Report ID 5
        Buffer.BlockCopy(payload, 0, buf, 1, payload.Length);
        return HidD_SetFeature(_handle, buf, (uint)buf.Length);
    }

    public Task<bool> SendVendorCommandAsync(byte cmd, byte[]? data = null, CancellationToken ct = default)
    {
        if (!IsOpen || _handle == null) return Task.FromResult(false);
        byte[] buf = new byte[_outputReportLen];
        buf[0] = 6; // Report ID 6
        buf[1] = cmd;
        byte len = (byte)Math.Min(data?.Length ?? 0, _outputReportLen - 3);
        buf[2] = len;
        if (data != null && len > 0)
        {
            Buffer.BlockCopy(data, 0, buf, 3, len);
        }
        return Task.Run(() => HidD_SetOutputReport(_handle, buf, (uint)buf.Length), ct);
    }

    private void StartReadLoop()
    {
        _readCts?.Cancel();
        _readCts = new CancellationTokenSource();
        var ct = _readCts.Token;
        var stream = _stream;
        if (stream == null) return;

        _ = Task.Run(async () =>
        {
            byte[] buf = new byte[_inputReportLen];
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    int n = await stream.ReadAsync(buf, 0, buf.Length, ct);
                    if (n <= 0) break;
                    if (buf[0] != 4 || n < 11) continue;

                    byte pktType = buf[1];
                    if (pktType == 0x01)
                    {
                        float pitch = BitConverter.ToInt16(buf, 2) / 10.0f;
                        float roll  = BitConverter.ToInt16(buf, 4) / 10.0f;
                        float yaw   = BitConverter.ToInt16(buf, 6) / 10.0f;
                        byte status = buf[8];
                        byte btnMask = buf[9];
                        byte fwMinor = buf[10];
                        bool clutch = (status & 0x01) != 0;
                        bool macroMode = (status & 0x10) != 0;
                        bool dwellOn = (status & 0x20) != 0;
                        byte activeDpi = (byte)((status >> 2) & 0x03);
                        TelemetryReceived?.Invoke(new TelemetrySample(
                            pitch, roll, yaw, clutch, macroMode, dwellOn, activeDpi, btnMask, fwMinor));
                    }
                    else if (pktType == 0x02)
                    {
                        byte code = buf[2];
                        byte pct  = buf[4];
                        OtaStatusReceived?.Invoke(code, pct);
                    }
                    else if (pktType == 0x03)
                    {
                        byte[] macros = new byte[6];
                        Buffer.BlockCopy(buf, 2, macros, 0, 6);
                        bool macroMode = (buf[8] & 0x01) != 0;
                        MacroConfigReceived?.Invoke(macros, macroMode);
                    }
                    else if (pktType == 0x04)
                    {
                        byte code = buf[2];
                        CalStatusReceived?.Invoke(code);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                }
            }
        }, ct);
    }

    public void Close()
    {
        _readCts?.Cancel();
        _readCts = null;
        _stream?.Dispose();
        _stream = null;
        _handle?.Dispose();
        _handle = null;
    }

    public void Dispose() => Close();

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int cbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HidpCaps capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_SetOutputReport(SafeFileHandle hidDeviceObject, byte[] reportBuffer, uint reportBufferLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
}
