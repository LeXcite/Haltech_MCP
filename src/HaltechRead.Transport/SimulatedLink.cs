using System.Buffers.Binary;
using System.Diagnostics;
using HaltechRead.Protocol;

namespace HaltechRead.Transport;

/// <summary>Animated fake ECU for cable-free development (transport "simulate"): answers
/// the real framing (CRC, echo) from generated region images. Which channels move and how
/// is supplied by the caller as raw-value curves of elapsed seconds — the transport itself
/// knows nothing about catalogs or units. Deterministic noise, no random seeds drift.
/// Identity answers fw 3.13.4 / product 8 so catalog selection matches the real target.</summary>
public sealed class SimulatedLink : IEcuLink
{
    /// <summary>One animated scalar cell: <see cref="RawValue"/> returns the raw integer
    /// (already unit-scaled) for elapsed-seconds t; it is written big-endian at Offset.</summary>
    public sealed record AnimatedChannel(EcuCommand Region, int Offset, int Bytes, bool Signed,
        Func<double, double> RawValue);

    private readonly byte[] _identity = new byte[1024];
    private readonly byte[] _calibration = new byte[32768];
    private readonly byte[] _live = new byte[375808];
    private readonly AnimatedChannel[] _channels;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly Queue<byte> _rx = new();

    public bool IsOpen { get; private set; }

    public SimulatedLink(IReadOnlyList<AnimatedChannel> channels,
        byte fwMajor = 3, byte fwMinor = 13, byte fwPatch = 4, byte product = 8, uint serial = 148800)
    {
        _channels = channels.ToArray();
        _identity[0] = fwMajor;
        _identity[1] = fwMinor;
        _identity[2] = fwPatch;
        _identity[8] = product;
        _identity[9] = 3;  // variant — real Elite 1500 reports 3 [HW 2026-10-26]
        _identity[11] = 255; // protocol revision — real Elite 1500 reports 0xFF [HW 2026-10-26]
        WriteBcdSerial(_identity.AsSpan(256, 6), serial);
    }

    public void Open() => IsOpen = true;

    public void Write(ReadOnlySpan<byte> data, EcuCommand? command = null)
    {
        if (!IsOpen) throw new InvalidOperationException("link not open");
        if (data.Length != Frame.ReadRequestLength || data[0] != Frame.TypeRead)
            throw new ProtocolException("SimulatedLink is read-only: only 16-byte read requests are accepted");

        var seq = data[1];
        var target = data[3];
        var address = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));

        if (command is null)
        {
            foreach (var b in Frame.BuildNak(seq, target, address)) _rx.Enqueue(b);
            return;
        }

        var image = ImageFor(command.Value, regenerate: true);
        var offset = (int)(address - MemoryRegion.For(command.Value).BaseAddress);
        var payload = new byte[length];
        if (offset >= 0 && offset + length <= image.Length)
            Buffer.BlockCopy(image, offset, payload, 0, length);
        foreach (var b in Frame.BuildReadResponse(seq, target, address, payload))
            _rx.Enqueue(b);
    }

    public void ReadExactly(Span<byte> buffer)
    {
        if (!IsOpen) throw new InvalidOperationException("link not open");
        if (_rx.Count < buffer.Length)
            throw new EndOfStreamException(
                $"SimulatedLink: only {_rx.Count} queued bytes for a {buffer.Length}-byte read (Write() first)");
        for (var i = 0; i < buffer.Length; i++)
            buffer[i] = _rx.Dequeue();
    }

    public void Purge() => _rx.Clear();
    public void Dispose() => _rx.Clear();

    private byte[] ImageFor(EcuCommand cmd, bool regenerate)
    {
        if (regenerate)
            Regenerate(cmd);
        return cmd switch
        {
            EcuCommand.Identity => _identity,
            EcuCommand.Calibration => _calibration,
            EcuCommand.Live => _live,
            // other regions: plausible zeros (content is [UNVERIFIED] anyway — session S2)
            _ => new byte[MemoryRegion.For(cmd).Size],
        };
    }

    private void Regenerate(EcuCommand cmd)
    {
        var image = cmd switch
        {
            EcuCommand.Calibration => _calibration,
            EcuCommand.Live => _live,
            _ => null,
        };
        if (image is null) return;
        var t = _clock.Elapsed.TotalSeconds;
        foreach (var ch in _channels)
        {
            if (ch.Region != cmd || ch.Offset + ch.Bytes > image.Length) continue;
            WriteScalar(image, ch.Offset, ch.Bytes, ch.Signed, ch.RawValue(t));
        }
    }

    private static void WriteScalar(byte[] image, int offset, int bytes, bool signed, double raw)
    {
        var span = image.AsSpan(offset, bytes);
        switch (bytes)
        {
            case 1:
                span[0] = (byte)Clamp(raw, signed ? sbyte.MinValue : 0, signed ? sbyte.MaxValue : 255);
                break;
            case 2:
                if (signed) BinaryPrimitives.WriteInt16BigEndian(span, (short)Clamp(raw, short.MinValue, short.MaxValue));
                else BinaryPrimitives.WriteUInt16BigEndian(span, (ushort)Clamp(raw, 0, ushort.MaxValue));
                break;
            case 4:
                if (signed) BinaryPrimitives.WriteInt32BigEndian(span, (int)Clamp(raw, int.MinValue, int.MaxValue));
                else BinaryPrimitives.WriteUInt32BigEndian(span, (uint)Clamp(raw, 0, uint.MaxValue));
                break;
            default:
                throw new ArgumentException($"unsupported simulated cell width {bytes}");
        }
    }

    private static double Clamp(double v, double lo, double hi) => Math.Clamp(v, lo, hi);

    private static void WriteBcdSerial(Span<byte> sixBytes, uint serial)
    {
        sixBytes.Clear();
        for (var i = 5; i >= 0 && serial > 0; i--)
        {
            sixBytes[i] = (byte)((serial % 100 % 10) | ((serial % 100 / 10) << 4));
            serial /= 100;
        }
    }
}
