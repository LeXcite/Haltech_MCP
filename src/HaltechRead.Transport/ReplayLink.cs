using System.Buffers.Binary;
using HaltechRead.Protocol;

namespace HaltechRead.Transport;

/// <summary>Offline fixture transport: answers read requests from in-memory region
/// images using the real framing (CRC, echo, NAK). Lets the whole reader be developed
/// and unit-tested without the ECU; logs/ dumps plug in here verbatim.
/// Responses queue up in a byte-level FIFO, like a real wire buffer.</summary>
public sealed class ReplayLink : IEcuLink
{
    private readonly Dictionary<EcuCommand, byte[]> _images;
    private readonly Queue<byte> _rx = new();

    /// <summary>Request addresses (absolute) that must answer with NAK instead of data.</summary>
    public ICollection<(EcuCommand Cmd, uint AbsoluteAddress)> NakAddresses { get; } =
        new List<(EcuCommand, uint)>();

    public bool IsOpen { get; private set; }

    public ReplayLink(Dictionary<EcuCommand, byte[]> images) => _images = images;

    public void Open() => IsOpen = true;

    /// <summary>Consumes one pending request frame and queues the replayed response.
    /// The NSP command arrives out-of-band (see <see cref="IEcuLink.Write"/>): region
    /// address spaces overlap (calib 5120..37887 vs live 131072..506880), so only the
    /// command may identify which image answers.</summary>
    public void Write(ReadOnlySpan<byte> data, EcuCommand? command = null)
    {
        if (!IsOpen) throw new InvalidOperationException("link not open");
        if (data.Length != Frame.ReadRequestLength || data[0] != Frame.TypeRead)
            throw new ProtocolException("ReplayLink is read-only: only 16-byte read requests are accepted");

        var seq = data[1];
        var target = data[3];
        var address = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(4, 4));
        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(data.Slice(8, 4));

        byte[] response;
        if (command is null || !_images.TryGetValue(command.Value, out var image)
            || NakAddresses.Any(r => r.Cmd == command && r.AbsoluteAddress == address))
        {
            response = Frame.BuildNak(seq, target, address);
        }
        else
        {
            var offset = address - MemoryRegion.For(command.Value).BaseAddress;
            var payload = new byte[length];
            if (offset + length <= image.Length)
                Buffer.BlockCopy(image, (int)offset, payload, 0, length);
            response = Frame.BuildReadResponse(seq, target, address, payload);
        }
        foreach (var b in response)
            _rx.Enqueue(b);
    }

    public void ReadExactly(Span<byte> buffer)
    {
        if (!IsOpen) throw new InvalidOperationException("link not open");
        if (_rx.Count < buffer.Length)
            throw new EndOfStreamException(
                $"ReplayLink: only {_rx.Count} queued bytes for a {buffer.Length}-byte read (Write() first)");
        for (var i = 0; i < buffer.Length; i++)
            buffer[i] = _rx.Dequeue();
    }

    public void Purge() => _rx.Clear();

    public void Dispose() => _rx.Clear();
}
