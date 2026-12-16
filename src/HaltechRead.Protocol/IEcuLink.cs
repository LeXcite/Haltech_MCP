namespace HaltechRead.Protocol;

/// <summary>Raw byte-stream link to the ECU (D2XX bit-bang/VCP/… hidden behind this).
/// Frames are only ever <em>framed</em> by <see cref="EcuSession"/>; the link just moves
/// bytes. Exactly one frame may be in flight (NSP serializes via lock(U), A\E.cs).</summary>
public interface IEcuLink : IDisposable
{
    void Open();
    bool IsOpen { get; }

    /// <summary>The environment address this link occupies (VCP: COM port name; D2XX:
    /// FTDI serial). null for fixture links. status reports it, so a client can always
    /// tell which physical cable it is talking to — discovery resolves it on demand.</summary>
    string? Address => null;

    /// <summary>Write the whole buffer to the ECU. <paramref name="command"/> carries the
    /// NSP memory-command of the request out-of-band — address ranges of cmd 33/35 overlap,
    /// so region routing must never be inferred from the address alone. Real links ignore
    /// it (it is inside the frame semantics already); fixture links use it to answer.</summary>
    void Write(ReadOnlySpan<byte> data, EcuCommand? command = null);

    /// <summary>Block until the buffer is completely filled or the read timeout expires.
    /// Throws <see cref="TimeoutException"/> on timeout, <see cref="EndOfStreamException"/>
    /// when the pipe closed early.</summary>
    void ReadExactly(Span<byte> buffer);

    /// <summary>Discard anything the ECU already sent (call after an error before retrying).</summary>
    void Purge();
}
