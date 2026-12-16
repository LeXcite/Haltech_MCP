using System.Buffers.Binary;

namespace HaltechRead.Protocol;

/// <summary>Identity blob from the 1 024 B read at raw address 0, cmd 0
/// (standard layout, <c>A\F.cs:126-243</c>, docs/protocol/01 §5.2).</summary>
public sealed record IdentityBlob(
    Version Firmware,
    uint ExtraBuild,
    byte ProductId,
    byte Variant,
    byte ProtocolRevision,
    string? SerialNumber,
    ReadOnlyMemory<uint> CapabilityFlags)
{
    public const string ProductName8 = "Elite 1500";
    public const string ProductName10 = "Elite 2500";

    public string ProductName => ProductId switch
    {
        8 => ProductName8,
        10 => ProductName10,
        _ => $"product {ProductId}",
    };

    /// <summary>HDEF catalog selection key, e.g. "Elite1500_3.13" for fw 3.13.4 → the
    /// NSP <c>&lt;product&gt;_&lt;major&gt;.&lt;minor&gt;</c> definition family.</summary>
    public string DefinitionFamily => $"{ProductName.Replace(" ", string.Empty)}_{Firmware.Major}.{Firmware.Minor}";

    public static IdentityBlob Parse(ReadOnlySpan<byte> blob)
    {
        if (blob.Length < 297)
            throw new ProtocolException($"identity blob too short: {blob.Length}");
        var fw = new Version(blob[0], blob[1], blob[2], blob[3]);
        var extra = BinaryPrimitives.ReadUInt32BigEndian(blob.Slice(4, 4));
        byte product = blob[8];
        byte variant = blob[9];
        byte proto = blob[11];

        // serial: 6 BCD bytes at 256..261 → decimal string (A\F.cs:194-215)
        string? serial = null;
        var bcd = blob.Slice(256, 6);
        if (!bcd.IsEmpty)
        {
            var chars = new char[12];
            var allZero = true;
            for (var i = 0; i < 6; i++)
            {
                chars[i * 2] = (char)('0' + (bcd[i] >> 4));
                chars[i * 2 + 1] = (char)('0' + (bcd[i] & 0x0F));
                if (bcd[i] != 0) allZero = false;
            }
            serial = allZero ? null : new string(chars).TrimStart('0');
        }

        var caps = new uint[4];
        for (var i = 0; i < 4; i++)
            caps[i] = BinaryPrimitives.ReadUInt32LittleEndian(blob.Slice(281 + i * 4, 4));

        return new IdentityBlob(fw, extra, product, variant, proto, serial, caps);
    }
}
