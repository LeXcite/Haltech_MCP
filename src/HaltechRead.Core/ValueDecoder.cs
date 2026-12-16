namespace HaltechRead.Core;

/// <summary>Big-endian integer decoder replicating A.N.A(...) (re\nsp-src\A\N.cs:51-77)
/// with NSP's IsBigEndian = true default (Framework.cs:68). Only 1/2/4-byte widths
/// exist in the format; there are no floats.</summary>
public static class ValueDecoder
{
    /// <param name="bigEndian">true for Elite (verified on HW in session S3).</param>
    public static long Decode(ReadOnlySpan<byte> data, int offset, CatalogType type, bool bigEndian = true)
    {
        if (offset + type.Bytes > data.Length)
            throw new ArgumentOutOfRangeException(nameof(offset),
                $"need {type.Bytes} bytes at {offset}, buffer is {data.Length}");
        return type.Bytes switch
        {
            1 => type.Signed ? (sbyte)data[offset] : data[offset],
            2 => Combine(data, offset, 2, bigEndian, type.Signed),
            4 => Combine(data, offset, 4, bigEndian, type.Signed),
            _ => throw new ArgumentOutOfRangeException(nameof(type), $"unsupported width {type.Bytes}"),
        };
    }

    private static long Combine(ReadOnlySpan<byte> d, int o, int len, bool be, bool signed)
    {
        long raw = 0;
        for (var i = 0; i < len; i++)
        {
            var b = d[o + (be ? i : len - 1 - i)];
            raw = (raw << 8) | b;
        }
        if (signed && (raw & (1L << (len * 8 - 1))) != 0)
            raw -= 1L << (len * 8); // two's complement (matches (short)/(int) casts in A\N.cs)
        return raw;
    }
}
