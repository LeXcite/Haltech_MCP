using System.Runtime.InteropServices;

namespace HaltechRead.Transport;

/// <summary>Minimal D2XX (FTD2XX.dll) P/Invoke surface — exactly the calls NSP's cF
/// transport uses (re\nsp-src\c\cF.cs: Open + SetBitMode + SetLatency(2) +
/// InTransferSize/SetUSBParameters(65536) + SetFlowControl(256,0,0) + SetTimeouts(50,50)
/// + Read/Write/Purge/Close).</summary>
internal static class FtdiNative
{
    public const uint FtOpenBySerialNumber = 2;
    public const ushort FtFlowNone = 0x0100; // 256 — as passed by NSP
    public const uint PurgeBoth = 3;       // PURGE_RX | PURGE_TX
    public const byte BitModeReset = 0;    // NSP Bfe = 0 for Haltech dual-port cables
    public const byte BitMode232H = 64;    // NSP Bfe = 64 for the FT232H variant

    /// <summary>FT_DEVICE_LIST_INFO_NODE — order matters: Type, ID, SerialNumber,
    /// Description, ftHandle, Flags.</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    public struct DeviceInfoData
    {
        public uint Type;
        public uint ID; // (VID << 16) | PID
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 16)]
        public string SerialNumber;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string Description;
        public IntPtr FtHandle;
        public uint Flags;
    }

    [DllImport("FTD2XX.dll", CharSet = CharSet.Ansi, EntryPoint = "FT_CreateDeviceInfoList")]
    public static extern int CreateDeviceInfoList(out uint numDevices);

    [DllImport("FTD2XX.dll", CharSet = CharSet.Ansi, EntryPoint = "FT_GetDeviceInfoList")]
    public static extern int GetDeviceInfoList(
        [Out][MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] DeviceInfoData[] deviceInfoList,
        ref uint numDevices);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_OpenEx")]
    public static extern int OpenEx(
        [MarshalAs(UnmanagedType.LPStr)] string arg1, uint arg2, out IntPtr ftHandle);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_SetTimeouts")]
    public static extern int SetTimeouts(IntPtr ftHandle, uint readTimeout, uint writeTimeout);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_SetLatencyTimer")]
    public static extern int SetLatencyTimer(IntPtr ftHandle, byte latency);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_SetBitMode")]
    public static extern int SetBitMode(IntPtr ftHandle, byte mask, byte enableBits);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_SetUSBParameters")]
    public static extern int SetUsbParameters(IntPtr ftHandle, uint inTransferSize, uint outTransferSize);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_SetFlowControl")]
    public static extern int SetFlowControl(IntPtr ftHandle, ushort flowControl, byte xon, byte xoff);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_Read")]
    public static extern int Read(IntPtr ftHandle, byte[] buffer, uint bytesToRead, out uint bytesReturned);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_Write")]
    public static extern int Write(IntPtr ftHandle, byte[] buffer, uint bytesToWrite, out uint bytesWritten);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_GetStatus")]
    public static extern int GetStatus(IntPtr ftHandle, out uint modemStatus, out uint rxQueue, out uint txQueue);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_Purge")]
    public static extern int Purge(IntPtr ftHandle, uint purgeEnable);

    [DllImport("FTD2XX.dll", EntryPoint = "FT_Close")]
    public static extern int Close(IntPtr ftHandle);

    /// <summary>VID/PID pairs the NSP cable code matches on (c\cF.cs:138-224):
    /// 0x16D00EC7 dual-port (the cable in use), 0x16D00F06, 0x04036014 FT232H.
    /// Verified against the real cable in session step S0
    /// (docs/protocol/03-hardware-session.md).</summary>
    public static readonly (uint Vid, uint Pid)[] KnownCableIds =
    [
        (0x16D0, 0x0EC7),
        (0x16D0, 0x0F06),
        (0x0403, 0x6014),
    ];

    public static string DescribeDeviceId(uint id) => $"VID_{id >> 16:X4}&PID_{id & 0xFFFF:X4}"; // Windows device-instance style
}

public sealed record FtdiDeviceInfo(string SerialNumber, string Description, uint Id)
{
    public string IdDescription => FtdiNative.DescribeDeviceId(Id);
    public bool IsKnownHaltechCable() =>
        FtdiNative.KnownCableIds.Any(k => k.Vid == Id >> 16 && k.Pid == (Id & 0xFFFF));
}
