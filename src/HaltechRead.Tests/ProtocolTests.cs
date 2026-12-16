using HaltechRead.Core;
using HaltechRead.Protocol;
using HaltechRead.Transport;
using Xunit;

namespace HaltechRead.Tests;

public class FrameTests
{
    [Fact]
    public void Crc32_KnownVector()
    {
        // CRC-32/ISO-HDLC check value for "123456789"
        Assert.Equal(0xCBF43926u, Crc32.Compute("123456789"u8.ToArray()));
    }

    [Fact]
    public void ReadRequest_Layout()
    {
        var frame = Frame.BuildReadRequest(sequence: 0x2A, target: 0x00, absoluteAddress: 0x00021000, length: 1024);
        Assert.Equal(16, frame.Length);
        Assert.Equal(0x02, frame[0]);
        Assert.Equal(0x2A, frame[1]);
        Assert.Equal(0x00, frame[2]);
        Assert.Equal(0x00, frame[3]);
        Assert.Equal(0x00021000u, ((uint)frame[4] << 24 | (uint)frame[5] << 16 | (uint)frame[6] << 8 | frame[7]));
        Assert.Equal(1024u, (uint)frame[8] << 24 | (uint)frame[9] << 16 | (uint)frame[10] << 8 | frame[11]);
        var crc = (uint)frame[12] << 24 | (uint)frame[13] << 16 | (uint)frame[14] << 8 | frame[15];
        Assert.Equal(crc, Crc32.Compute(frame.AsSpan(0, 12)));
    }

    [Fact]
    public void ResponseRoundTrip_Validates()
    {
        var payload = new byte[] { 1, 2, 3, 4, 5 };
        var response = Frame.BuildReadResponse(0x11, 0x00, 0x00020368, payload);
        var parsed = Frame.ParseReadResponse(response, 0x11, 0x00, 0x00020368);
        Assert.True(parsed.Ok);
        Assert.Equal(payload, parsed.Payload);
    }

    [Fact]
    public void Response_BadEcho_Rejects()
    {
        var response = Frame.BuildReadResponse(0x11, 0x00, 0x00020368, [9]);
        Assert.Throws<ProtocolException>(() => Frame.ParseReadResponse(response, 0x12, 0x00, 0x00020368));
    }

    [Fact]
    public void Response_BadCrc_Rejects()
    {
        var response = Frame.BuildReadResponse(0x11, 0x00, 0x00020368, [9]);
        response[Frame.HeaderLength] ^= 0xFF; // corrupt payload, CRC now wrong
        Assert.Throws<ProtocolException>(() => Frame.ParseReadResponse(response, 0x11, 0x00, 0x00020368));
    }

    [Fact]
    public void NakRoundTrip()
    {
        var nak = Frame.BuildNak(0x05, 0x00, 0x40000000);
        Assert.Equal(16, nak.Length);
        Assert.True(Frame.IsNak(nak));
        var parsed = Frame.ParseReadResponse(nak, 0x05, 0x00, 0x40000000);
        Assert.True(parsed.Nak);
        Assert.Empty(parsed.Payload);
    }
}

public class IdentityTests
{
    [Fact]
    public void Parse_Layout()
    {
        var blob = new byte[1024];
        blob[0] = 3; blob[1] = 13; blob[2] = 4; blob[3] = 0;      // fw 3.13.4.0
        blob[8] = 8;                                               // product Elite 1500
        blob[9] = 3;                                               // variant
        blob[11] = 2;                                              // protocol rev
        // serial BCD 00 12 34 56 78 09 → "1234567809" (one BCD digit per nibble)
        blob[256] = 0x00; blob[257] = 0x12; blob[258] = 0x34;
        blob[259] = 0x56; blob[260] = 0x78; blob[261] = 0x09;
        var id = IdentityBlob.Parse(blob);
        Assert.Equal(new Version(3, 13, 4, 0), id.Firmware);
        Assert.Equal(8, id.ProductId);
        Assert.Equal("Elite 1500", id.ProductName);
        Assert.Equal("Elite1500_3.13", id.DefinitionFamily);
        Assert.Equal("1234567809", id.SerialNumber);
    }
}

public class DecoderTests
{
    [Fact]
    public void BigEndian_Signed32()
    {
        var data = new byte[] { 0x00, 0x00, 0x20, 0xC8, 0xFF, 0xFF, 0xFF, 0xFF };
        Assert.Equal(8392, ValueDecoder.Decode(data, 0, new CatalogType(4, true)));
        Assert.Equal(-1, ValueDecoder.Decode(data, 4, new CatalogType(4, true)));
    }

    [Fact]
    public void BigEndian_Unsigned16()
    {
        var data = new byte[] { 0x12, 0x34 };
        Assert.Equal(0x1234, ValueDecoder.Decode(data, 0, new CatalogType(2, false)));
    }

    [Fact]
    public void Signed8()
    {
        Assert.Equal(-128, ValueDecoder.Decode(new byte[] { 0x80 }, 0, new CatalogType(1, true)));
        Assert.Equal(255, ValueDecoder.Decode(new byte[] { 0xFF }, 0, new CatalogType(1, false)));
    }
}

public class UnitScaleTests
{
    private static UnitScale Scales(params CatalogUnit[] units) => new(units);

    [Fact]
    public void Temperature_DeciKelvin_ToCelsius()
    {
        // from nspx units: raw 2731 → 0 °C, 3731 → 100 °C
        var scale = Scales(new CatalogUnit
        {
            UnitType = 5,
            UnitTypeName = "Temperature",
            LongUnit = "°C",
            Decimals = 0,
            Points = [new(2731, 0, "°C"), new(3731, 100, "°C")],
        });
        Assert.Equal(0, scale.Convert(5, 2731), 3);
        Assert.Equal(100, scale.Convert(5, 3731), 3);
        Assert.Equal(37.0, scale.Convert(5, 3101), 3);
        Assert.Equal("37 °C", scale.Format(5, 3101));
    }

    [Fact]
    public void TimeUs_ToSeconds()
    {
        var scale = Scales(new CatalogUnit
        {
            UnitType = 11,
            UnitTypeName = "Time_us",
            LongUnit = "s",
            Decimals = 3,
            Points = [new(0, 0, "s"), new(1_000_000, 1, "s")],
        });
        Assert.Equal(0.5, scale.Convert(11, 500_000), 6);
        Assert.Equal("0.500 s", scale.Format(11, 500_000));
    }

    [Fact]
    public void IdentityScale_PassThrough_And_UnknownType()
    {
        var scale = Scales(new CatalogUnit
        {
            UnitType = 1,
            UnitTypeName = "EngineSpeed",
            LongUnit = "RPM",
            Points = [new(0, 0, "RPM"), new(100, 100, "RPM")],
        });
        Assert.Equal(850, scale.Convert(1, 850), 6);
        Assert.Equal("850 RPM", scale.Format(1, 850));
        Assert.Equal(123, scale.Convert(999, 123)); // unknown type
    }

    [Fact]
    public void DescendingScalePoints_AreSortedBeforeInterpolation()
    {
        // some hdef units list their scale points descending — without the
        // constructor's normalization Convert would bracket the wrong segment
        // and extrapolate with the wrong slope
        var scale = Scales(new CatalogUnit
        {
            UnitType = 5,
            UnitTypeName = "Pressure",
            LongUnit = "kPa",
            Decimals = 1,
            Points = [new(300, 30, "kPa"), new(100, 8, "kPa"), new(0, 0, "kPa")], // descending
        });
        Assert.Equal(19.0, scale.Convert(5, 200), 3);
        Assert.Equal(30.0, scale.Convert(5, 300), 3);
    }
}
