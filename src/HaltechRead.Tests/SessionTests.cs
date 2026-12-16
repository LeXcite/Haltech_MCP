using HaltechRead.Core;
using HaltechRead.Mcp;
using HaltechRead.Protocol;
using HaltechRead.Transport;
using Xunit;

namespace HaltechRead.Tests;

public class SessionReplayTests
{
    private const uint LiveBase = 131072;

    private static (EcuSession Session, byte[] Live) BuildSession(
        Dictionary<(EcuCommand, uint), bool>? overrides = null)
    {
        var live = new byte[375808];
        var identity = new byte[1024];
        identity[0] = 3; identity[1] = 13; identity[2] = 4; identity[3] = 0;
        identity[8] = 8; identity[9] = 3;

        // RPM @ addr 872 (id 384, int32 BE) = 850 (0x352)
        live[872] = 0x00; live[873] = 0x00; live[874] = 0x03; live[875] = 0x52;
        // ECU_INT_TEMP_0 @ 220 (id 9909): 37.0 °C = (2731 + 370) deci-K → 3101
        var t = 3101;
        live[220] = (byte)(t >> 24); live[221] = (byte)(t >> 16); live[222] = (byte)(t >> 8); live[223] = (byte)t;

        var images = new Dictionary<EcuCommand, byte[]>
        {
            [EcuCommand.Identity] = identity,
            [EcuCommand.Live] = live,
        };
        var link = new ReplayLink(images);
        if (overrides is not null)
            foreach (var (key, _) in overrides)
                link.NakAddresses.Add(key);
        return (new EcuSession(link), live);
    }

    [Fact]
    public void Handshake_ReadsIdentity()
    {
        var (session, _) = BuildSession();
        session.Open();
        var id = session.ReadIdentity();
        Assert.Equal("Elite 1500", id.ProductName);
        Assert.Equal(new Version(3, 13, 4, 0), id.Firmware);
    }

    [Fact]
    public void ReadLive_Rpm()
    {
        var (session, _) = BuildSession();
        session.Open();
        var bytes = session.ReadMemory(EcuCommand.Live, 872, 4);
        Assert.Equal(850, ValueDecoder.Decode(bytes, 0, new CatalogType(4, true)));
    }

    [Fact]
    public void ReadLive_UnalignedOffset_IsWidened()
    {
        var (session, _) = BuildSession();
        session.Open();
        // 873..876 crosses the 4-byte grid: session must widen the request transparently
        var bytes = session.ReadMemory(EcuCommand.Live, 873, 4);
        Assert.Equal(new byte[] { 0x00, 0x03, 0x52, 0x00 }, bytes); // bytes 873..876 of the fixture
    }

    [Fact]
    public void ReadRegion_FullLiveImage()
    {
        var (session, live) = BuildSession();
        session.Open();
        var image = session.ReadRegion(EcuCommand.Live);
        Assert.Equal(live.Length, image.Length);
        Assert.Equal(850, ValueDecoder.Decode(image, 872, new CatalogType(4, true)));
    }

    [Fact]
    public void Nak_SurfacesAsNakException()
    {
        var (session, _) = BuildSession(new() { [(EcuCommand.Live, LiveBase)] = true });
        session.Open();
        // first address NAKs — must fail immediately with EcuNakException (no retry storm)
        Assert.Throws<EcuNakException>(() => session.ReadMemory(EcuCommand.Live, 0, 4));
    }
}

public class CatalogIntegrationTests
{
    private static readonly string? CatalogPath = AppConfig.FindCatalog();

    // The catalog JSON is a locally generated artifact (proprietary .hdef derived, not in
    // git) — the test is skipped when absent so CI without the file still passes.
    private static readonly bool HasCatalog = CatalogPath is not null;

    private static Catalog LoadCatalog() => Catalog.LoadFile(CatalogPath!);

    [Fact]
    public void Known_Records()
    {
        if (!HasCatalog) return;
        var catalog = LoadCatalog();
        Assert.Equal(8, catalog.Product);
        Assert.StartsWith("3.13", catalog.FrameworkVersion);

        var rpm = catalog.FindByName("RPM");
        Assert.NotNull(rpm);
        Assert.Equal(384, rpm!.Id);
        Assert.Equal(872, rpm.Addr);
        Assert.Equal(new CatalogType(4, true), rpm.Type);
        Assert.True(rpm.Global);
        Assert.Equal(1, rpm.UnitType); // EngineSpeed

        var table = catalog.FindById(2677);
        Assert.NotNull(table);
        Assert.Equal(115296, table!.Addr);
        Assert.Equal(new CatalogType(2, false), table.Type);
        Assert.Equal(new CatalogDimensions(8, 32, 32), table.Dims);
        Assert.True(table.IsTable);

        Assert.Equal(3181, catalog.LiveChannels().Count());
        Assert.Equal(228, catalog.Units.Count);
        // every used UnitType resolves to a scale entry
        var used = catalog.Settings.Where(s => s.UnitType is not null).Select(s => s.UnitType!.Value).Distinct();
        Assert.DoesNotContain(used, t => catalog.Units.All(u => u.UnitType != t));
    }

    [Fact]
    public void Snapshot_Decodes_Rpm_And_Temperature()
    {
        if (!HasCatalog) return;
        var catalog = LoadCatalog();
        // [HW 2026-10-26] live outputs (RPM@872, ECU_INT_TEMP_0@220) live in the cmd-33
        // (Calibration) window despite the Global flag — addr magnitude selects the image.
        var calib = new byte[32768];
        calib[872] = 0x00; calib[873] = 0x00; calib[874] = 0x03; calib[875] = 0x52; // 850 RPM
        var t = 3101;                                                                // 37.0 °C (deci-K)
        calib[220] = (byte)(t >> 24); calib[221] = (byte)(t >> 16); calib[222] = (byte)(t >> 8); calib[223] = (byte)t;

        var snap = new EcuSnapshot(catalog, calibrationImage: calib, liveImage: null);
        var rpm = snap.Read("RPM");
        Assert.NotNull(rpm);
        Assert.Equal(850, rpm!.Raw);
        Assert.Equal("850 RPM", rpm.Text);
        Assert.False(rpm.OutOfRange);

        var temp = snap.Read(9909);
        Assert.NotNull(temp);
        Assert.Equal(37.0, temp!.Value, 3);
        Assert.Contains("°C", temp.Text);
        // raw 3101 sits inside the RAW bounds [2331;3931] (deci-K) — valid despite the
        // scaled 37 °C lying below the raw min (thresholds are raw, hdef MIN_RAW_VALUE)
        Assert.False(temp.OutOfRange);
    }

    [Fact]
    public void Snapshot_Selects_Image_By_Addr_Magnitude_Not_Global_Flag()
    {
        if (!HasCatalog) return;
        var catalog = LoadCatalog();
        // A Global channel with addr < 32768 (RPM, addr 872) must read from calib, and
        // one with addr >= 32768 must read from live. The old Global→live rule broke both.
        var calib = new byte[32768];
        var live = new byte[375808];
        calib[874] = 0x03; calib[875] = 0x52; // RPM = 850, only in calib
        var rpm = new EcuSnapshot(catalog, calib, live).Read("RPM");
        Assert.Equal(850, rpm!.Raw);

        // A live-region setting (addr >= 32768) reads only from the live image.
        var liveSetting = catalog.Settings.FirstOrDefault(s => s.Addr is >= 32768 && s.Type?.Bytes == 4);
        if (liveSetting is null) return;
        var addr = liveSetting.Addr!.Value;
        live[addr] = 0x00;
        live[addr + 1] = 0x00;
        live[addr + 2] = 0x01;
        live[addr + 3] = 0x00; // = 256 BE
        var snap = new EcuSnapshot(catalog, new byte[32768], live);
        var reading = snap.Read(liveSetting);
        Assert.Equal(256, reading!.Raw);
    }
}
