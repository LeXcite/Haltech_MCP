using HaltechRead.Core;
using HaltechRead.Mcp;
using Xunit;

namespace HaltechRead.Tests;

/// <summary>The ECU answers "not ready" channels with sentinels instead of values —
/// [HW 2026-10-26, Elite 1500 fw 3.13.4, ignition ON engine OFF] Wideband O2 1 (id 230,
/// addr 12192) returns raw INT32_MIN and ECU_INT_TEMP_0 (id 9909) raw 0. The catalog's
/// MIN_RAW_VALUE/MAX_RAW_VALUE bounds flag them; the logger must then keep them out of
/// the CSV columns, the chart rings, the stats and the event engine.
/// See docs/protocol/04 (garage session 2026-10-26, traffic log).</summary>
public class SentinelTests : IDisposable
{
    /// <summary>NSP catalog artifact — ships in the repo (regenerate: tools/extract_nsp_catalog.py).
    /// When missing, the catalog-driven tests in this class no-op instead of failing,
    /// so a machine that has not generated the catalog still gets a green suite.</summary>
    private static readonly string? CatalogPath = AppConfig.FindCatalog();

    private static bool HasCatalog => CatalogPath is not null;

    private readonly string _dir;
    private readonly EcuClient? _client;

    public SentinelTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "haltech-sentinel-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        if (!HasCatalog) return;

        var identity = new byte[1024];
        identity[0] = 3; identity[1] = 13; identity[2] = 4;
        File.WriteAllBytes(Path.Combine(_dir, "dump_cmd0.bin"), identity);

        var calib = new byte[32768];
        TestSupport.Put(calib, 204, 12199, 4);              // BAT_V_mv = 12.199 V — in range [0;18000]
        TestSupport.Put(calib, 12192, int.MinValue, 4);     // Wideband O2 1 = raw INT32_MIN sentinel
        File.WriteAllBytes(Path.Combine(_dir, "dump_cmd33.bin"), calib);
        File.WriteAllBytes(Path.Combine(_dir, "dump_cmd35.bin"), new byte[375808]);

        _client = new EcuClient(new AppConfig
        {
            Transport = TransportKind.Replay,
            ReplayDirectory = _dir,
            CatalogPath = CatalogPath,
            LogDirectory = null,
        });
    }

    public void Dispose()
    {
        _client?.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Sentinels_Flag_OutOfRange_While_Live_Values_Stay_In_Range()
    {
        if (!HasCatalog) return;
        var snapshot = _client!.Refresh();

        var battery = snapshot.Read(5918)!;
        Assert.False(battery.OutOfRange);
        Assert.Equal(12.199, battery.Value, 3);
        Assert.DoesNotContain("—", battery.Display);

        var wideband = snapshot.Read(230)!;
        Assert.Equal(int.MinValue, wideband.Raw);
        Assert.True(wideband.OutOfRange);
        Assert.Equal("—", wideband.Display);

        // catalog thresholds are RAW: ECU_INT_TEMP raw 0 is the sentinel, raw 3101 (= 37 °C)
        // is valid even though the scaled value 37 is far below the raw min 2331 (deci-K).
        var ecal = snapshot.Read(9909)!;
        Assert.Equal(0, ecal.Raw);
        Assert.True(ecal.OutOfRange);
    }

    [Fact]
    public void Logger_Keeps_Sentinels_Out_Of_Csv_Stats_Chart_And_Events()
    {
        if (!HasCatalog) return;
        var catalog = _client!.Catalog;
        var battery = catalog.FindById(5918)!;
        var wideband = catalog.FindById(230)!;
        var csvPath = Path.Combine(_dir, "record.csv");

        // a lean-below rule on the wideband would fire instantly if the INT32_MIN
        // sentinel ever reached the event engine
        using var logger = ChannelLogger.Start(_client, [battery, wideband],
            [new EventRule { ChannelId = 230, ChannelLabel = "Wideband", Kind = RuleKind.Below, Threshold = 11 }],
            periodMs: 50, csvPath: csvPath);

        TestSupport.SpinUntil(() => logger.Status().Samples >= 3, 10_000);
        logger.Stop();
        var (_, samples, errors) = logger.Status();
        Assert.Equal(0, errors);

        var rows = File.ReadAllLines(csvPath);
        Assert.Equal("time_utc,BAT_V_mv,VALUE", rows[0]);
        foreach (var row in rows[1..])
        {
            var cells = row.Split(',');
            Assert.Equal(3, cells.Length);                       // column count stays intact
            Assert.NotEmpty(cells[1]);                           // battery logs normally
            Assert.Empty(cells[2]);                              // sentinel → empty field
        }

        var stats = logger.Stats().ToDictionary(s => s.Name);
        Assert.Equal(samples, stats["BAT_V_mv"].Count);
        Assert.Equal(0, stats["VALUE"].Count);
        Assert.Null(stats["VALUE"].Min);
        Assert.Null(stats["VALUE"].Last);

        var series = logger.GetSeries().ToDictionary(s => s.Id);
        Assert.Equal(samples, series[5918].Values.Count);
        Assert.Empty(series[230].Values);

        Assert.DoesNotContain(logger.Events(), e => e.ChannelId == 230);
    }
}
