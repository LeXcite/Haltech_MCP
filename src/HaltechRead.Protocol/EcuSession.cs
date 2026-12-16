using System.Buffers.Binary;

namespace HaltechRead.Protocol;

/// <summary>Read-only NSP session engine: framing, chunking, retries, one-frame-in-flight.
/// This class has NO write capability by construction (docs/protocol/00: the write path
/// was never built). Behaviour mirrors the proven paths of A.e (A\E.cs:576-842).</summary>
public sealed class EcuSession
{
    private readonly IEcuLink _link;
    private readonly object _gate = new();
    private byte _sequence;
    private byte _target;

    /// <summary>Raw traffic observer for logs/ (never contains writes — there are none).</summary>
    public Action<string, byte[]>? RawTrafficLog { get; init; }

    /// <summary>Retries per chunk after a failed exchange (NSP uses 2-3).</summary>
    public int Retries { get; init; } = 2;

    public EcuSession(IEcuLink link, byte target = 0x00)
    {
        _link = link;
        _target = target;
    }

    public void Open() => _link.Open();

    /// <summary>Handshake (01 §5.1): read 1 024 B identity at raw addr 0.</summary>
    public IdentityBlob ReadIdentity()
    {
        var blob = ReadMemory(EcuCommand.Identity, 0, 1024);
        return IdentityBlob.Parse(blob);
    }

    /// <summary>Read <paramref name="length"/> bytes from a region. Offsets/lengths that
    /// are not 4-byte aligned (required for Elite cmd 33/35 reads, A\F.cs:358/370) are
    /// widened automatically. Returns exactly the requested slice.</summary>
    public byte[] ReadMemory(EcuCommand cmd, uint offset, uint length)
    {
        var region = MemoryRegion.For(cmd);
        if (offset + (ulong)length > region.Size)
            throw new ArgumentOutOfRangeException(nameof(length),
                $"{cmd}: range {offset}..{offset + length} outside region size {region.Size}");

        var (head, aligned) = AlignDown(cmd, offset);
        // widen the tail too: ECU read lengths must be multiples of 4 for 33/35
        var needsAlign = cmd is EcuCommand.Calibration or EcuCommand.Live;
        var rawLength = (ulong)head + length;
        var align = (ulong)MemoryRegion.EliteReadAlignment;
        var alignedLength = needsAlign ? (rawLength + align - 1) & ~(align - 1) : rawLength;
        var result = new byte[alignedLength];
        ReadChecked(cmd, aligned, result);
        if (head == 0 && alignedLength == length) return result;
        var trimmed = new byte[length];
        Buffer.BlockCopy(result, head, trimmed, 0, (int)length);
        return trimmed;
    }

    /// <summary>Read a whole region (e.g. full cmd 35 image) into a buffer.</summary>
    public byte[] ReadRegion(EcuCommand cmd)
    {
        var region = MemoryRegion.For(cmd);
        var buffer = new byte[region.Size];
        ReadChecked(cmd, 0, buffer);
        return buffer;
    }

    private static (int Head, uint AlignedOffset) AlignDown(EcuCommand cmd, uint offset)
    {
        // Elite 33/35 require 4-byte aligned reads (Bg=BH=4); widen any offset.
        var head = cmd is EcuCommand.Calibration or EcuCommand.Live
            ? (int)(offset % MemoryRegion.EliteReadAlignment) : 0;
        return (head, offset - (uint)head);
    }

    private void ReadChecked(EcuCommand cmd, uint alignedOffset, byte[] destination)
    {
        var region = MemoryRegion.For(cmd);
        var absoluteBase = cmd == EcuCommand.Identity ? 0u : region.BaseAddress;
        var maxChunk = region.MaxReadChunk & ~(MemoryRegion.EliteReadAlignment - 1);
        if (maxChunk == 0) maxChunk = region.MaxReadChunk;

        var position = 0;
        while (position < destination.Length)
        {
            var chunk = (uint)Math.Min(maxChunk, (uint)(destination.Length - position));
            var absAddr = absoluteBase + alignedOffset + (uint)position;
            var payload = ReadChunkWithRetry(cmd, absAddr, chunk);
            Buffer.BlockCopy(payload, 0, destination, position, payload.Length);
            if (payload.Length != chunk)
                throw new ProtocolException(
                    $"{cmd}: ECU returned {payload.Length} of {chunk} requested bytes at 0x{absAddr:X8}");
            position += payload.Length;
        }
    }

    private byte[] ReadChunkWithRetry(EcuCommand cmd, uint absoluteAddress, uint length)
    {
        lock (_gate)
        {
            Exception? last = null;
            // NAK is deterministic and not in the catch filter below, so it never gets
            // here; a negative Retries still means one attempt.
            var attempts = Math.Max(1, Retries + 1);
            for (var attempt = 0; attempt < attempts; attempt++)
            {
                if (attempt > 0) _link.Purge();
                var seq = ++_sequence;
                var request = Frame.BuildReadRequest(seq, _target, absoluteAddress, length);
                Log("TX", request);
                try
                {
                    _link.Write(request, cmd);
                    var response = ReadResponseFrame();
                    Log("RX", response);
                    var parsed = Frame.ParseReadResponse(response, seq, _target, absoluteAddress);
                    if (parsed.Nak)
                    {
                        // NAK is deterministic — retrying identically just spams the bus.
                        throw new EcuNakException(
                            $"ECU NAK'ed read of {cmd} @ 0x{absoluteAddress:X8} len {length}");
                    }
                    return parsed.Payload;
                }
                catch (Exception ex) when (ex is TimeoutException or EndOfStreamException or ProtocolException)
                {
                    last = ex;
                }
            }
            throw new ProtocolException(
                $"read of {cmd} @ 0x{absoluteAddress:X8} failed after {attempts} attempts: {last?.Message}", last!);
        }
    }

    /// <summary>12-byte header first (it carries the length), then payload+CRC; a NAK
    /// header collapses the frame to 16 bytes (A\E.cs:631-635).</summary>
    private byte[] ReadResponseFrame()
    {
        var header = new byte[Frame.HeaderLength];
        _link.ReadExactly(header);
        var total = Frame.IsNak(header)
            ? Frame.ReadRequestLength
            : Frame.HeaderLength + BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(8, 4)) + 4;
        var frame = new byte[total];
        header.CopyTo(frame, 0);
        _link.ReadExactly(frame.AsSpan(Frame.HeaderLength));
        return frame;
    }

    private void Log(string direction, byte[] frame) => RawTrafficLog?.Invoke(direction, frame);
}
