using System.Text.Json;
using System.Text.Json.Nodes;
using HaltechRead.Mcp;

// haltech-read MCP server — READ-ONLY window onto a Haltech Elite ECU.
//   haltech-read.mcp [flags]
//     --transport d2xx|vcp|replay|simulate   (default d2xx; simulate = animated fake ECU)
//     --serial <FTDI serial>        D2XX device (see --list)
//     --com <COMn>                  VCP port
//     --replay-dir <dir>            offline fixtures (logs/dump_cmdNN.bin)
//     --target <byte>               frame target byte (default 0x00) [HW S1]
//     --catalog <path.json>         settings catalog (tools/extract_nsp_catalog.py)
//     --logs <dir>                  raw traffic log directory (default ./logs)
//     --config <path.json>          file form of all of the above
//     --list                        attached FTDI devices / COM ports and exit
//     --print-tools                 tool schemas and exit
//     --selftest                    exercise the tool dispatcher without an ECU
//     --dump <dir?>                 hardware session at the car: handshake + full region
//                                   dumps + timings (default dir: <logs>/hw-<timestamp>)

AppConfig config;
try
{
    config = AppConfig.Load(args);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"config error: {ex.Message}");
    return 2;
}

if (AppConfig.HasFlag(args, "--list"))
{
    Console.WriteLine(LinkFactory.DescribeEnvironment());
    return 0;
}

EcuClient client;
if (AppConfig.HasFlag(args, "--dump"))
    config.IdleReleaseSeconds = 0; // the hardware session owns the cable end-to-end; no release mid-dump
if (AppConfig.HasFlag(args, "--print-tools") || AppConfig.HasFlag(args, "--selftest"))
    config.LogDirectory = null; // catalog-only modes never touch the cable — leave no empty traffic log
try
{
    client = new EcuClient(config);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"startup error: {ex.Message}");
    return 3;
}

using (client)
{
    if (AppConfig.HasFlag(args, "--print-tools"))
    {
        var dispatcher = new ToolDispatcher(() => client);
        Console.WriteLine(dispatcher.ListTools().ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
        }));
        return 0;
    }

    if (AppConfig.HasFlag(args, "--selftest"))
    {
        var dispatcher = new ToolDispatcher(() => client);
        var result = dispatcher.Call("params",
            JsonNode.Parse("""{"query":"RPM","limit":3}""")!.AsObject());
        Console.WriteLine("selftest params ok: " + result.ToJsonString());
        return 0;
    }

    if (AppConfig.HasFlag(args, "--dump"))
    {
        // Hardware-session utility (docs/protocol/03 S1–S2): handshake + full region
        // dumps as offline fixtures. Read region calls only. --dump takes an optional
        // parent dir; without one the dumps land in <logs>/hw-<timestamp>.
        var dumpDir = AppConfig.FindFlag(args, "--dump")
            ?? Path.Combine(config.LogDirectory ?? "logs", $"hw-{DateTime.Now:yyyyMMdd-HHmmss}");
        return HwSession.Run(client, dumpDir);
    }

    Console.Error.WriteLine("haltech-read MCP server: read-only, no write path exists. Ctrl+C to stop.");
    using var server = new McpServer(client);
    try
    {
        server.Run();
    }
    catch (IOException)
    {
        // stdin closed — the MCP host went away, shut down quietly.
    }
}

return 0;
