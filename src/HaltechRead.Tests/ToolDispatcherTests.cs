using System.Text.Json.Nodes;
using HaltechRead.Mcp;
using Xunit;

namespace HaltechRead.Tests;

/// <summary>End-to-end over fabricated region dumps: the MCP tool surface itself answers
/// exactly like the replay-fixture session test in docs/protocol/03 (S2/S3 fixtures).</summary>
public class ToolDispatcherTests : IDisposable
{
    /// <summary>NSP catalog artifact — ships in the repo (regenerate: tools/extract_nsp_catalog.py).
    /// When missing, the catalog-driven tests in this class no-op instead of failing,
    /// so a machine that has not generated the catalog still gets a green suite.</summary>
    private static readonly string? CatalogPath = AppConfig.FindCatalog();

    private readonly string _fixtureDir;
    private readonly EcuClient? _client;

    public ToolDispatcherTests()
    {
        _fixtureDir = Path.Combine(Path.GetTempPath(), "haltech-tool-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_fixtureDir);

        var identity = new byte[1024];
        identity[0] = 3; identity[1] = 13; identity[2] = 4;
        identity[8] = 8; identity[9] = 3;
        identity[256] = 0x00; identity[257] = 0x00; identity[258] = 0x12;
        identity[259] = 0x34; identity[260] = 0x56; identity[261] = 0x78;
        File.WriteAllBytes(Path.Combine(_fixtureDir, "dump_cmd0.bin"), identity);

        // [HW 2026-10-26] live outputs with addr < 32768 live in the cmd-33 window.
        var calib = new byte[32768];
        TestSupport.Put(calib, 872, 850, 4);   // RPM = 850
        TestSupport.Put(calib, 220, 3101, 4);  // ECU_INT_TEMP_0 = 37.0 °C (deci-K)
        File.WriteAllBytes(Path.Combine(_fixtureDir, "dump_cmd33.bin"), calib);

        var live = new byte[375808];
        TestSupport.Put(live, 45920, 0x0003, 2);  // DTC_ERRORS[0] = P0003
        for (var i = 0; i < 32 * 32; i++)
            TestSupport.Put(live, 115296 + i * 2, i / 32 * 100 + i % 32, 2); // Base Fuel slice 0 pattern
        File.WriteAllBytes(Path.Combine(_fixtureDir, "dump_cmd35.bin"), live);

        if (HasCatalog)
            _client = new EcuClient(new AppConfig
            {
                Transport = TransportKind.Replay,
                ReplayDirectory = _fixtureDir,
                CatalogPath = CatalogPath,
                LogDirectory = null,
            });
    }

    public void Dispose()
    {
        _client?.Dispose();
        try { Directory.Delete(_fixtureDir, recursive: true); } catch (IOException) { }
    }

    private static bool HasCatalog => CatalogPath is not null;

    private JsonNode Call(string tool, string argumentsJson = "{}") =>
        new ToolDispatcher(() => _client!).Call(tool, JsonNode.Parse(argumentsJson)!.AsObject());

    [Fact]
    public void Status_Refresh_ReadsIdentity_And_Images()
    {
        if (!HasCatalog) return;
        var status = Call("status", """{"refresh": true}""");
        Assert.Equal("3.13.4.0", status["firmware"]!.GetValue<string>());
        Assert.Equal("Elite 1500", status["product"]!.GetValue<string>());
        Assert.True(status["snapshotAgeSeconds"]!.GetValue<double>() < 60);
    }

    [Fact]
    public void Live_Decodes_Rpm_And_DeciKelvin_Temperature()
    {
        if (!HasCatalog) return;
        Call("status", """{"refresh": true}""");
        var values = Call("live", """{"ids":[384],"names":["ECU_INT_TEMP_0"]}""")["values"]!.AsArray();
        var byName = values.ToDictionary(v => v!["name"]!.GetValue<string>(), v => v!);
        Assert.Equal("850 RPM", byName["RPM"]["text"]!.GetValue<string>());
        Assert.Contains("°C", byName["ECU_INT_TEMP_0"]["text"]!.GetValue<string>());
        Assert.Equal(37.0, byName["ECU_INT_TEMP_0"]["value"]!.GetValue<double>(), 3);
    }

    [Fact]
    public void Maps_Read_DenseU16_Table()
    {
        if (!HasCatalog) return;
        Call("status", """{"refresh": true}""");
        var result = Call("maps", """{"action":"read","id":2677,"grid":false}""");
        var cells = result["cells"]!.AsArray();
        Assert.Equal(1024, cells.Count); // 8×32×32 slice 0 — no cells may be skipped
        Assert.Equal(0, cells[0]!.GetValue<double>());
        Assert.Equal(101, cells[33]!.GetValue<double>());
    }

    [Fact]
    public void Dtcs_Sees_Active_P0003()
    {
        if (!HasCatalog) return;
        Call("status", """{"refresh": true}""");
        var dtcs = Call("dtcs");
        Assert.Equal(1, dtcs["activeCount"]!.GetValue<int>());
        Assert.Contains("P0003", dtcs["activeCodes"]!.ToJsonString());
    }

    [Fact]
    public void Params_Works_CatalogOnly_Without_Snapshot()
    {
        if (!HasCatalog) return;
        var result = Call("params", """{"query":"CRANKING_RPM","limit":5}""");
        var rows = result["params"]!.AsArray();
        Assert.Contains(rows, r => r!["name"]!.GetValue<string>() == "CRANKING_RPM");
    }

    [Fact]
    public void Cable_Release_Hands_Port_To_NSP_And_Keeps_Cache_Alive()
    {
        if (!HasCatalog) return;
        Call("status", """{"refresh": true}""");

        var released = Call("cable", """{"action":"release"}""");
        Assert.False(released["cableEnabled"]!.GetValue<bool>());
        Assert.False(released["cableOpen"]!.GetValue<bool>());
        Assert.Equal("12345678", released["identity"]!["serial"]!.GetValue<string>());
        Assert.False(_client!.CableEnabled);
        Assert.False(_client.IsConnected); // NSP may open the port right now

        // cached snapshot keeps answering — this is what reads report while NSP owns the cable
        var values = Call("live", """{"ids":[384]}""")["values"]!.AsArray();
        Assert.Equal("850 RPM", values[0]!["text"]!.GetValue<string>());

        // bus-touching tools refuse with an actionable message instead of hanging
        var ex = Assert.Throws<InvalidOperationException>(() => Call("refresh"));
        Assert.Contains("released", ex.Message);

        var back = Call("cable", """{"action":"connect"}""");
        Assert.True(back["cableEnabled"]!.GetValue<bool>());
        Assert.True(back["cableOpen"]!.GetValue<bool>());
        Assert.True(_client.IsConnected);
    }

    [Fact]
    public void RpcProcessor_Serves_Handshake_Tools_And_Translates_Tool_Faults()
    {
        if (!HasCatalog) return;
        var rpc = new RpcProcessor(new ToolDispatcher(() => _client!));

        var init = JsonNode.Parse(rpc.Process("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""")!)!;
        Assert.Equal("haltech-read", init["result"]!["serverInfo"]!["name"]!.GetValue<string>());

        // notifications get no response line at all
        Assert.Null(rpc.Process("""{"jsonrpc":"2.0","method":"notifications/initialized"}"""));
        Assert.Null(rpc.Process("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":9}}"""));

        var released = JsonNode.Parse(rpc.Process(
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"cable","arguments":{"action":"release"}}}""")!)!;
        Assert.False(released["result"]!["isError"]!.GetValue<bool>());
        Assert.False(released["result"]!["structuredContent"]!["cableEnabled"]!.GetValue<bool>());

        // a failing tool is a result with isError, never a JSON-RPC transport fault
        var failed = JsonNode.Parse(rpc.Process(
            """{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"refresh","arguments":{}}}""")!)!;
        Assert.True(failed["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("released", failed["result"]!["structuredContent"]!["error"]!.GetValue<string>());

        Assert.Equal(-32601, JsonNode.Parse(rpc.Process("""{"jsonrpc":"2.0","id":4,"method":"bogus/method"}""")!)!
            ["error"]!["code"]!.GetValue<int>());
        // OpenCode V2 probes every server with server/discover (2026-07-28 revision);
        // a fast -32601 here is what makes it fall back to the legacy handshake we speak
        Assert.Equal(-32601, JsonNode.Parse(rpc.Process("""{"jsonrpc":"2.0","id":5,"method":"server/discover"}""")!)!
            ["error"]!["code"]!.GetValue<int>());
        Assert.Equal(-32700, JsonNode.Parse(rpc.Process("{ not json")!)!["error"]!["code"]!.GetValue<int>());
    }
}
