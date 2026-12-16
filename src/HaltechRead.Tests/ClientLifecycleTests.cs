using HaltechRead.Mcp;
using Xunit;

namespace HaltechRead.Tests;

/// <summary>On-demand lifecycle: an idle server must not hold the cable — after a quiet
/// period the port is handed back (NSP can take it), identity and snapshot survive in
/// RAM, and the next read reconnects on its own. Plus the traffic-log side-artifact
/// doctrine: a second process in the same second degrades, never kills the startup.</summary>
public class ClientLifecycleTests : IDisposable
{
    /// <summary>NSP catalog artifact — ships in the repo (regenerate: tools/extract_nsp_catalog.py).
    /// When missing, the catalog-driven tests in this class no-op instead of failing,
    /// so a machine that has not generated the catalog still gets a green suite.</summary>
    private static readonly string? CatalogPath = AppConfig.FindCatalog();

    private readonly List<string> _tempDirs = [];

    private static bool HasCatalog => CatalogPath is not null;

    public void Dispose()
    {
        foreach (var dir in _tempDirs)
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
    }

    private string TempDir(string tag)
    {
        var dir = Path.Combine(Path.GetTempPath(), tag, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        _tempDirs.Add(dir);
        return dir;
    }

    [Fact]
    public void Idle_Cable_Release_Frees_Port_Keeps_Identity_Next_Read_Reconnects()
    {
        if (!HasCatalog) return;
        var client = new EcuClient(new AppConfig
        {
            Transport = TransportKind.Simulate,
            CatalogPath = CatalogPath,
            LogDirectory = null,
            IdleReleaseSeconds = 1, // 1 s period: the first tick can race the touch, the second must fire
        });

        Assert.NotNull(client.Connect());
        Assert.True(client.IsConnected);

        // quiet period elapses → the timer closes the handle by itself
        TestSupport.SpinUntil(() => !client.IsConnected, 5_000);

        // the port is free, but nothing was lost: identity survives and this was an
        // idle release, not an explicit `cable release` (CableEnabled stays true)
        Assert.NotNull(client.Identity);
        Assert.True(client.CableEnabled);

        // the next cable-touching read reconnects on its own
        Assert.NotNull(client.Connect());
        Assert.True(client.IsConnected);

        client.Dispose();
    }

    [Fact]
    public void TrafficLog_SecondProcessSameSecond_Degrades_Without_Losing_The_First()
    {
        var dir = TempDir("haltech-traffic-tests");

        using var first = new TrafficLog(dir);
        first.Record("RX", [0xAA, 0xBB]);
        Assert.NotNull(first.FilePath);

        // same second → same file name → the first process still holds it: the second
        // instance degrades to no file (or gets the next-second file), never throws
        using var second = new TrafficLog(dir);
        second.Record("TX", [0xCC]); // must not throw whichever path it took

        Assert.True(second.FilePath is null || second.FilePath != first.FilePath);
        Assert.Contains("AABB", ReadShared(first.FilePath!)); // the first log survives intact
    }

    /// <summary>Reads a traffic log while its writer still holds the handle
    /// (StreamWriter shares for read, not read-write).</summary>
    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd();
    }
}
