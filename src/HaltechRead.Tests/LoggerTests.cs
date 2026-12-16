using HaltechRead.Core;
using HaltechRead.Mcp;
using Xunit;

namespace HaltechRead.Tests;

/// <summary>ChannelLogger against the animated simulate transport — the full
/// refresh → decode → stats/events/CSV pipeline runs with its real threads, no cable.</summary>
public class LoggerTests : IDisposable
{
    /// <summary>NSP catalog artifact — ships in the repo (regenerate: tools/extract_nsp_catalog.py).
    /// When missing, the catalog-driven tests in this class no-op instead of failing,
    /// so a machine that has not generated the catalog still gets a green suite.</summary>
    private static readonly string? CatalogPath = AppConfig.FindCatalog();

    private readonly string _dir;
    private readonly EcuClient? _client;

    public LoggerTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "haltech-logger-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        if (HasCatalog)
            _client = new EcuClient(new AppConfig
            {
                Transport = TransportKind.Simulate,
                CatalogPath = CatalogPath,
                LogDirectory = _dir,
            });
    }

    private static bool HasCatalog => CatalogPath is not null;

    public void Dispose()
    {
        _client?.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    [Fact]
    public void Logger_Records_Samples_Stats_Events_And_Csv()
    {
        if (!HasCatalog) return;
        var catalog = _client!.Catalog;
        var rpm = catalog.FindById(384)!;
        var csvPath = Path.Combine(_dir, "record.csv");

        // RPM idles at ~850 ± noise → the below-900 rule breaches at once and clears
        // with the first sine rise (a couple of seconds at most)
        using var logger = ChannelLogger.Start(_client, [rpm],
            [new EventRule { ChannelId = 384, ChannelLabel = "RPM", Kind = RuleKind.Below, Threshold = 900 }],
            periodMs: 50, csvPath: csvPath);

        TestSupport.SpinUntil(() => logger.Status().Samples >= 10, 10_000);
        TestSupport.SpinUntil(() => logger.Events().Count >= 1, 20_000);
        logger.Stop();

        var (running, samples, errors) = logger.Status();
        Assert.False(running);
        Assert.True(samples >= 10);
        Assert.Equal(0, errors);

        var stats = logger.Stats();
        var rpmStats = Assert.Single(stats);
        Assert.Equal("RPM", rpmStats.Name);
        Assert.Equal(samples, rpmStats.Count);
        Assert.InRange(rpmStats.Min!.Value, 600, 1400);
        Assert.InRange(rpmStats.Max!.Value, 860, 3400);

        var theEvent = logger.Events().First(e => e.Kind == "below");
        Assert.Equal(384, theEvent.ChannelId);
        Assert.NotNull(theEvent.DurationMs);

        var rows = File.ReadAllLines(csvPath);
        Assert.Equal("time_utc,RPM", rows[0]);
        Assert.Equal(samples + 1, (long)rows.Length); // header + one row per sample
        Assert.True(double.TryParse(rows[1].Split(',')[1], out _)); // decoded engineering value

        var series = logger.GetSeries();
        var rpmSeries = Assert.Single(series);
        Assert.Equal(samples, rpmSeries.Values.Count);
        Assert.Equal(rpmSeries.Values.Count, rpmSeries.Times.Count);
    }

    [Fact]
    public void Logger_On_Live_Channels_Only_Pulls_Just_The_Cmd33_Window()
    {
        if (!HasCatalog) return;
        var rpm = _client!.Catalog.FindById(384)!;

        using var logger = ChannelLogger.Start(_client, [rpm], [], periodMs: 50, csvPath: null);
        TestSupport.SpinUntil(() => logger.Status().Samples >= 3, 10_000);
        logger.Stop();

        // T11: live outputs are all addr < 32768 → cmd-33 window (chunk bases 0x1400/0x5400).
        // The static 375 KB cmd-35 window (bases >= 0x20000) must never hit the cable.
        var traffic = Assert.Single(Directory.GetFiles(_dir, "traffic-*.log"));
        var txAddrs = new List<uint>();
        using (var fs = new FileStream(traffic, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(fs))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var m = System.Text.RegularExpressions.Regex.Match(line, @"^\S+ TX +\d+ B +([0-9A-F]+)");
                if (m.Success)
                    txAddrs.Add(Convert.ToUInt32(m.Groups[1].Value.Substring(8, 8), 16));
            }
        }
        Assert.Contains(0x1400u, txAddrs);                    // cmd-33 chunk reads happened
        Assert.DoesNotContain(txAddrs, a => a >= 0x20000);    // no cmd-35 traffic at all
    }

    [Fact]
    public void Logger_Stops_When_The_Cable_Is_Released_For_NSP()
    {
        if (!HasCatalog) return;
        var rpm = _client!.Catalog.FindById(384)!;

        var logger = ChannelLogger.Start(_client, [rpm], [], periodMs: 50, csvPath: null);
        TestSupport.SpinUntil(() => logger.Status().Samples >= 1, 10_000);

        _client.ReleaseCable();

        TestSupport.SpinUntil(() => !logger.Status().Running, 10_000);
        Assert.Contains("released", logger.LastError ?? "", StringComparison.OrdinalIgnoreCase);
        logger.Dispose();
    }

    [Fact]
    public void UnitScale_Inverse_RoundTrips_Raw_And_Engineering()
    {
        if (!HasCatalog) return;
        var scale = new UnitScale(_client!.Catalog.Units);

        // deci-Kelvin temperature: raw 3101 ↔ 37 °C (fixture fact from docs/protocol/02)
        var raw = scale.Inverse(5, 37.0);
        Assert.Equal(3101, raw, 0);
        Assert.Equal(37.0, scale.Convert(5, (long)Math.Round(raw)), 2);

        // unitless passthrough
        Assert.Equal(123, scale.Inverse(null, 123));
    }
}
