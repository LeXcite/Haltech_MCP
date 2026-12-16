using System.Buffers.Binary;

namespace HaltechRead.Protocol;

/// <summary>Build/parsers for the standard NSP framing (docs/protocol/01 §3).
/// ONLY read frames are produced — a write path deliberately does not exist.</summary>
public static class Frame
{
    public const byte TypeRead = 0x02;
    public const int HeaderLength = 12;
    public const int ReadRequestLength = 16; // header + CRC, no payload

    public const byte NakMask = 0xF0;
    public const byte NakMarker = 0x80;

    public static bool IsNak(ReadOnlySpan<byte> responseHeaderOrFrame) =>
        (responseHeaderOrFrame[0] & NakMask) == NakMarker;

    /// <summary>16-byte read request: type/seq/0/target/addr BE/len BE/CRC32 BE (A\E.cs:576-608).</summary>
    public static byte[] BuildReadRequest(byte sequence, byte target, uint absoluteAddress, uint length)
    {
        var frame = new byte[ReadRequestLength];
        frame[0] = TypeRead;
        frame[1] = sequence;
        frame[2] = 0;
        frame[3] = target;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), absoluteAddress);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8, 4), length);
        WriteCrc(frame, frame.Length);
        return frame;
    }

    /// <summary>Appends CRC32 (BE) of everything before it. <paramref name="totalLength"/>
    /// = frame length incl. these 4 bytes.</summary>
    public static void WriteCrc(Span<byte> frame, int totalLength)
    {
        var crc = Crc32.Compute(frame.Slice(0, totalLength - 4));
        BinaryPrimitives.WriteUInt32BigEndian(frame.Slice(totalLength - 4, 4), crc);
    }

    public readonly record struct ReadResponse(byte Sequence, byte Target, uint AbsoluteAddress, byte[] Payload, bool Nak)
    {
        public bool Ok => !Nak;
    }

    /// <summary>Validates a full response frame (header+payload+crc) against the request
    /// it answers. Throws <see cref="ProtocolException"/> on CRC/echo mismatch (a wire
    /// desync must never be silently mis-parsed). A NAK frame (16 B) yields Nak=true.</summary>
    public static ReadResponse ParseReadResponse(ReadOnlySpan<byte> frame, byte expectedSequence, byte expectedTarget, uint expectedAddress)
    {
        if (frame.Length < ReadRequestLength)
            throw new ProtocolException($"response too short: {frame.Length} bytes");
        var total = frame.Length;
        var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(total - 4, 4));
        if (Crc32.Compute(frame.Slice(0, total - 4)) != expectedCrc)
            throw new ProtocolException("CRC mismatch in ECU response");

        var nak = IsNak(frame);
        var seq = frame[1];
        var target = frame[3];
        var addr = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(4, 4));
        if (seq != expectedSequence || target != expectedTarget || addr != expectedAddress)
            throw new ProtocolException(
                $"echo mismatch: got seq={seq} target={target} addr=0x{addr:X8}, " +
                $"expected seq={expectedSequence} target={expectedTarget} addr=0x{expectedAddress:X8}");

        if (nak)
            return new ReadResponse(seq, target, addr, [], Nak: true);

        var payloadLen = BinaryPrimitives.ReadUInt32BigEndian(frame.Slice(8, 4));
        if (payloadLen != (uint)(total - HeaderLength - 4))
            throw new ProtocolException($"declared payload {payloadLen} vs frame {total - HeaderLength - 4}");
        return new ReadResponse(seq, target, addr, frame.Slice(HeaderLength, (int)payloadLen).ToArray(), Nak: false);
    }

    /// <summary>Builds a synthetic read response (replay/fixture + round-trip tests).
    /// The ECU echoes request bytes 1..7 and mirrors length in bytes 8..11.</summary>
    public static byte[] BuildReadResponse(byte sequence, byte target, uint absoluteAddress, ReadOnlySpan<byte> payload)
    {
        var frame = new byte[HeaderLength + payload.Length + 4];
        frame[0] = TypeRead;
        frame[1] = sequence;
        frame[2] = 0;
        frame[3] = target;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), absoluteAddress);
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(8, 4), (uint)payload.Length);
        payload.CopyTo(frame.AsSpan(HeaderLength));
        WriteCrc(frame, frame.Length);
        return frame;
    }

    /// <summary>Builds a NAK frame: 16 B, [0]=0x80|type-ish, echo bytes 1..7, CRC.</summary>
    public static byte[] BuildNak(byte sequence, byte target, uint absoluteAddress)
    {
        var frame = new byte[ReadRequestLength];
        frame[0] = NakMarker | TypeRead;
        frame[1] = sequence;
        frame[3] = target;
        BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(4, 4), absoluteAddress);
        WriteCrc(frame, frame.Length);
        return frame;
    }
}

public sealed class ProtocolException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>ECU explicitly rejected the frame (NAK 0x80). Retrying identically is
/// pointless, so the session surfaces this instead of retrying; it deliberately does
/// NOT derive from <see cref="ProtocolException"/> so retry filters can exclude it.</summary>
public sealed class EcuNakException(string message) : Exception(message);
