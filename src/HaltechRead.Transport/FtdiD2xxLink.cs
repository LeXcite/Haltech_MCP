using System.Runtime.InteropServices;
using HaltechRead.Protocol;

namespace HaltechRead.Transport;

/// <summary>Haltech USB cable over FTDI D2XX (the transport NSP actually uses, class cF).
/// Open + timing tuned exactly like cF: SetBitMode(mask,mode), latency 2 ms, 64 KB USB
/// transfers, flow-none (0x0100), read/write timeouts 50 ms. Exclusive: NSP must be
/// closed while this is open.</summary>
public sealed class FtdiD2xxLink : IEcuLink
{
    private readonly string _serial;
    private readonly byte _bitMode;
    private IntPtr _handle;
    private readonly byte[] _scratch = new byte[64 * 1024];

    public bool IsOpen => _handle != IntPtr.Zero;

    /// <summary>The FTDI serial this link occupies (reported by status).</summary>
    public string Address => _serial;

    /// <summary>Wall-clock budget for one ReadExactly; resets while bytes flow.</summary>
    public int ReadTimeoutMs { get; init; } = 2000;

    /// <summary>Enumerate attached FTDI devices (for cable discovery / session step S0).</summary>
    public static IReadOnlyList<FtdiDeviceInfo> Enumerate()
    {
        var status = FtdiNative.CreateDeviceInfoList(out var count);
        if (status != 0) throw new IOException($"FT_CreateDeviceInfoList failed (status {status})");
        if (count == 0) return [];
        var nodes = new FtdiNative.DeviceInfoData[count];
        var n = count;
        status = FtdiNative.GetDeviceInfoList(nodes, ref n);
        if (status != 0) throw new IOException($"FT_GetDeviceInfoList failed (status {status})");
        var list = new List<FtdiDeviceInfo>((int)n);
        for (var i = 0; i < n; i++)
            list.Add(new FtdiDeviceInfo(nodes[i].SerialNumber ?? "", nodes[i].Description ?? "", nodes[i].ID));
        return list;
    }

    public FtdiD2xxLink(string serialNumber, byte bitMode = FtdiNative.BitModeReset)
    {
        _serial = serialNumber;
        _bitMode = bitMode;
    }

    public void Open()
    {
        if (IsOpen) return;
        var status = FtdiNative.OpenEx(_serial, FtdiNative.FtOpenBySerialNumber, out _handle);
        if (status != 0 || _handle == IntPtr.Zero)
            throw new IOException($"FT_OpenEx(serial={_serial}) failed (status {status}). Is NSP holding the cable?");
        try
        {
            Check(FtdiNative.SetTimeouts(_handle, 50, 50), "SetTimeouts");
            Check(FtdiNative.SetLatencyTimer(_handle, 2), "SetLatencyTimer");
            Check(FtdiNative.SetBitMode(_handle, byte.MaxValue, _bitMode), "SetBitMode");
            Check(FtdiNative.SetUsbParameters(_handle, 65536, 0), "SetUSBParameters");
            Check(FtdiNative.SetFlowControl(_handle, FtdiNative.FtFlowNone, 0, 0), "SetFlowControl");
            FtdiNative.Purge(_handle, FtdiNative.PurgeBoth); // best-effort, unlike the config calls above
        }
        catch
        {
            FtdiNative.Close(_handle);
            _handle = IntPtr.Zero;
            throw;
        }
    }

    public void Write(ReadOnlySpan<byte> data, EcuCommand? command = null)
    {
        EnsureOpen();
        var buffer = data.ToArray();
        var status = FtdiNative.Write(_handle, buffer, (uint)buffer.Length, out var written);
        if (status != 0 || written != (uint)buffer.Length)
            throw new IOException($"FT_Write wrote {written}/{buffer.Length} bytes (status {status})");
    }

    public void ReadExactly(Span<byte> buffer)
    {
        EnsureOpen();
        var filled = 0;
        var deadline = Environment.TickCount64 + ReadTimeoutMs;
        while (filled < buffer.Length)
        {
            var want = Math.Min(buffer.Length - filled, _scratch.Length);
            var status = FtdiNative.Read(_handle, _scratch, (uint)want, out var got);
            if (status != 0) throw new IOException($"FT_Read failed (status {status})");
            if (got == 0)
            {
                if (Environment.TickCount64 > deadline)
                    throw new TimeoutException($"FT_Read timed out after {ReadTimeoutMs} ms ({filled}/{buffer.Length} bytes)");
                Thread.Sleep(1);
                continue;
            }
            _scratch.AsSpan(0, (int)got).CopyTo(buffer[filled..]);
            filled += (int)got;
            deadline = Environment.TickCount64 + ReadTimeoutMs; // reset while bytes flow
        }
    }

    public void Purge()
    {
        // best-effort: a failed purge only leaves stale bytes for the first read to skip
        if (IsOpen) FtdiNative.Purge(_handle, FtdiNative.PurgeBoth);
    }

    public void Dispose()
    {
        if (IsOpen)
        {
            FtdiNative.Close(_handle);
            _handle = IntPtr.Zero;
        }
    }

    private void EnsureOpen()
    {
        if (!IsOpen) throw new InvalidOperationException("link not open");
    }

    private static void Check(int status, string what)
    {
        if (status != 0) throw new IOException($"FT_{what} failed (status {status})");
    }
}
