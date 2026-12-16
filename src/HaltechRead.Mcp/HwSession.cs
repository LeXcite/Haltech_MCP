using System.Diagnostics;
using System.Text.Json;
using HaltechRead.Protocol;

namespace HaltechRead.Mcp;

/// <summary>Hardware-session utility (docs/protocol/03, steps S1–S2/S5): handshake,
/// full region dumps and timings, written into the traffic-log directory as offline
/// fixtures (dump_cmdNN.bin) that replay mode consumes verbatim. Only ReadIdentity/
/// ReadRegion are reachable here — the dump path cannot write anything by construction.</summary>
public static class HwSession
{
    private static readonly EcuCommand[] Regions =
    [
        EcuCommand.Calibration, EcuCommand.Region34, EcuCommand.Live,
        EcuCommand.Region36, EcuCommand.Region37, EcuCommand.Region38,
    ];

    public static int Run(EcuClient client, string directory, TextWriter? output = null)
    {
        var outW = output ?? Console.Out;
        var errW = output ?? Console.Error;
        Directory.CreateDirectory(directory);
        var regionErrors = new List<string>();

        // S1: handshake / identity
        var sw = Stopwatch.StartNew();
        IdentityBlob identity;
        try
        {
            identity = client.Connect();
        }
        catch (Exception ex)
        {
            errW.WriteLine($"handshake FAILED: {ex.Message}");
            File.WriteAllText(Path.Combine(directory, "handshake_error.txt"), DateTime.Now.ToString("o") + "\n" + ex);
            return 1;
        }
        sw.Stop();
        outW.WriteLine($"handshake OK in {sw.ElapsedMilliseconds} ms: fw {identity.Firmware}, " +
                          $"{identity.ProductName} (product {identity.ProductId}, variant {identity.Variant}, " +
                          $"proto {identity.ProtocolRevision}), serial {identity.SerialNumber}");
        File.WriteAllText(Path.Combine(directory, "identity.json"),
            JsonSerializer.Serialize(identity, new JsonSerializerOptions { WriteIndented = true }));

        // S2: full region dumps + S5 timings. The identity blob re-read doubles as the
        // cmd-0 fixture for replay mode and checks repeat-read stability (checklist S1).
        var session = client.Session
            ?? throw new InvalidOperationException("session not connected after handshake");
        try
        {
            var blob = session.ReadMemory(EcuCommand.Identity, 0, 1024);
            File.WriteAllBytes(Path.Combine(directory, "dump_cmd0.bin"), blob);
        }
        catch (Exception ex)
        {
            // the re-read is a stability check, not a deliverable: record it on its own
            // without counting it against the region-dump summary below
            errW.WriteLine($"identity re-read failed: {ex.Message}");
            File.WriteAllText(Path.Combine(directory, "identity_error.txt"),
                DateTime.Now.ToString("o") + "\n" + ex);
        }
        foreach (var cmd in Regions)
        {
            var regionSw = Stopwatch.StartNew();
            try
            {
                var image = session.ReadRegion(cmd);
                regionSw.Stop();
                var path = Path.Combine(directory, $"dump_cmd{(byte)cmd}.bin");
                File.WriteAllBytes(path, image);
                var rate = image.Length * 1000.0 / Math.Max(1, regionSw.ElapsedMilliseconds) / 1024;
                outW.WriteLine($"{cmd,-12} {image.Length,7} B in {regionSw.ElapsedMilliseconds,6} ms  ({rate:F1} KiB/s) -> {path}");
            }
            catch (Exception ex)
            {
                regionSw.Stop();
                // NAK/timeout on one region must not abort the visit — record and move on.
                errW.WriteLine($"{cmd,-12} FAILED after {regionSw.ElapsedMilliseconds} ms: {ex.Message}");
                regionErrors.Add($"{cmd}: {ex.Message}");
            }
        }

        if (regionErrors.Count > 0)
            File.WriteAllLines(Path.Combine(directory, "region_errors.txt"), regionErrors);

        outW.WriteLine($"dumps complete: {Regions.Length - regionErrors.Count}/{Regions.Length} regions -> {directory}");
        outW.WriteLine("next: keep NSP closed, take these files to the offline desk (docs/protocol/03 S6).");
        return regionErrors.Count == 0 ? 0 : 4;
    }
}
