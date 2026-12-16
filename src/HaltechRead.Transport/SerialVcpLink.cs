using System.IO.Ports;
using HaltechRead.Protocol;

namespace HaltechRead.Transport;

/// <summary>Fallback transport: the cable bound as a classic VCP COM port (mirrors NSP's
/// cf; NSP never sets a baud rate on this path, so the ECU/cable ignores it — keep a
/// sane 115200). Which transport the cable really needs is confirmed in session S0/S1
/// (docs/protocol/03-hardware-session.md).</summary>
public sealed class SerialVcpLink : IEcuLink
{
    private readonly string _portName;
    private SerialPort? _port;

    public SerialVcpLink(string portName, int baud = 115200, int readTimeoutMs = 2000)
    {
        _portName = portName;
        ReadTimeoutMs = readTimeoutMs;
        BaudRate = baud;
    }

    public int BaudRate { get; }
    public int ReadTimeoutMs { get; }

    public bool IsOpen => _port?.IsOpen == true;

    /// <summary>The COM port name this link occupies (reported by status).</summary>
    public string Address => _portName;

    public static IEnumerable<string> AvailablePorts => SerialPort.GetPortNames();

    public void Open()
    {
        if (IsOpen) return;
        var port = new SerialPort(_portName, BaudRate, Parity.None, 8, StopBits.One)
        {
            ReadTimeout = ReadTimeoutMs,
            WriteTimeout = 1000,
            Handshake = Handshake.None,
        };
        try { port.Open(); }
        catch
        {
            port.Dispose(); // a failed open must not leak the half-built port
            throw;
        }
        _port = port;
    }

    public void Write(ReadOnlySpan<byte> data, EcuCommand? command = null)
    {
        if (!IsOpen) throw new InvalidOperationException("link not open");
        var buffer = data.ToArray();
        _port!.Write(buffer, 0, buffer.Length);
    }

    public void ReadExactly(Span<byte> buffer)
    {
        if (!IsOpen) throw new InvalidOperationException("link not open");
        var filled = 0;
        while (filled < buffer.Length)
        {
            // SerialPort has no Span overload — read into a chunk, copy into the caller's buffer
            var chunk = new byte[buffer.Length - filled];
            var n = _port!.Read(chunk, 0, chunk.Length); // throws TimeoutException per ReadTimeout
            if (n == 0) throw new EndOfStreamException("serial port closed mid-frame");
            chunk.AsSpan(0, n).CopyTo(buffer[filled..]);
            filled += n;
        }
    }

    public void Purge()
    {
        if (IsOpen) _port!.DiscardInBuffer();
    }

    public void Dispose() => _port?.Dispose();
}
