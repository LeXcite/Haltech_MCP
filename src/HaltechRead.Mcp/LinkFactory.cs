using System.Text.RegularExpressions;
using HaltechRead.Core;
using HaltechRead.Protocol;
using HaltechRead.Transport;

namespace HaltechRead.Mcp;

/// <summary>Builds the configured <see cref="IEcuLink"/>. For replay it loads region dump
/// fixtures from logs/ (docs/protocol/03 step S2); for simulate it derives animated
/// channels from the catalog. <paramref name="catalog"/> is required by simulate, unused otherwise.</summary>
public static class LinkFactory
{
    public static IEcuLink Create(AppConfig config, Catalog? catalog = null) => config.Transport switch
    {
        TransportKind.D2xx => config.Serial is { Length: > 0 } serial
            ? new FtdiD2xxLink(serial)
            : throw new InvalidOperationException(
                "need an FTDI serial (the serial field in haltech.config.json) — the Haltech cable " +
                "usually has none; use transport vcp with comPort, or CLI --serial <serial> / --list"),
        TransportKind.Vcp => config.ComPort is { Length: > 0 } port
            ? new SerialVcpLink(port)
            : throw new InvalidOperationException(
                "need a COM port (the comPort field in haltech.config.json); or CLI --com <COMn>"),
        TransportKind.Replay => new ReplayLink(LoadRegionDumps(config.ReplayDirectory
            ?? throw new InvalidOperationException(
                "transport=replay needs a dump folder: config replayDirectory, or CLI --replay-dir <dir>"))),
        TransportKind.Simulate => new SimulatedLink(BuildSimulationChannels(
            catalog ?? throw new InvalidOperationException("transport=simulate needs the catalog")),
            serial: SimulationSerial),
        _ => throw new ArgumentOutOfRangeException(nameof(config), config.Transport, null),
    };

    /// <summary>Identity serial used by the simulated ECU — obviously fake in every listing.</summary>
    public const uint SimulationSerial = 900001;

    /// <summary>The production open path (EcuClient.Connect): resolve the cable address,
    /// open, handshake. Address resolution is on-demand — a pinned comPort/serial wins;
    /// unpinned, <see cref="EcuDiscovery"/> finds the Haltech once and caches the winner
    /// into <paramref name="config"/> for the process lifetime (the NSP %APPDATA%-port
    /// habit, scoped to this process). A pinned address rejected at open time (port
    /// renumbered, cable moved to another USB slot) triggers one rediscovery; an ECU
    /// that is merely silent on a live port is NOT rediscovered — the address is right,
    /// the ignition is the problem. Seam parameters (ports/linker/d2xx) keep discovery
    /// testable without hardware.</summary>
    public static (IEcuLink Link, EcuSession Session, IdentityBlob Identity) OpenWithDiscovery(
        AppConfig config, Catalog? catalog = null, Action<string, byte[]>? traffic = null,
        IEnumerable<string>? vcpPorts = null, Func<string, IEcuLink>? linker = null,
        Func<IReadOnlyList<FtdiDeviceInfo>>? d2xx = null)
    {
        string? address = config.Transport switch
        {
            TransportKind.Vcp => config.ComPort,
            TransportKind.D2xx => config.Serial,
            _ => null, // replay/simulate: fixture links, nothing to discover
        };
        bool freshlyDiscovered = false;
        if (address is null or { Length: 0 } && config.Transport is TransportKind.Vcp or TransportKind.D2xx)
        {
            address = config.Transport == TransportKind.Vcp
                ? EcuDiscovery.FindVcpPort(vcpPorts, linker)
                : EcuDiscovery.FindD2xxSerial(d2xx);
            SetAddress(config, address); // cached: later connects (after idle release) skip probing
            freshlyDiscovered = true;
        }

        var link = linker is not null && address is not null
            ? linker(address)
            : Create(config, catalog); // the resolved address is cached in config, so Create builds the right link
        EcuSession session;
        IdentityBlob identity;
        try
        {
            (session, identity) = Handshake(link, config, traffic);
        }
        catch (Exception ex)
        {
            try { link.Dispose(); } catch { /* the half-open handle is best effort */ }
            if (!WorthRediscovery(config.Transport, ex)) throw; // ECU silent on a live port — a new address will not help
            var found = Rediscover(config, address!, vcpPorts, linker, d2xx);
            if (found is null) throw;
            Console.Error.WriteLine(
                $"haltech discovery: {address} was rejected ({ex.Message.Split('.')[0]}) — " +
                $"the ECU answers on {found} instead; cached for this process");
            SetAddress(config, found);
            var retryLink = linker is not null ? linker(found) : Create(config, catalog);
            try { (session, identity) = Handshake(retryLink, config, traffic); } // a second failure propagates
            catch
            {
                try { retryLink.Dispose(); } catch { /* best effort */ }
                throw;
            }
            link = retryLink;
        }

        if (freshlyDiscovered)
            Console.Error.WriteLine(
                $"haltech discovery: no {(config.Transport == TransportKind.Vcp ? "comPort" : "serial")} pinned — " +
                $"the ECU answers on {address}; cached for this process " +
                $"(set {(config.Transport == TransportKind.Vcp ? "comPort" : "serial")} in haltech.config.json to skip probing)");

        return (link, session, identity);
    }

    private static (EcuSession Session, IdentityBlob Identity) Handshake(
        IEcuLink link, AppConfig config, Action<string, byte[]>? traffic)
    {
        var session = new EcuSession(link, config.Target) { RawTrafficLog = traffic };
        session.Open();
        return (session, session.ReadIdentity());
    }

    /// <summary>Only open-phase rejections mean "wrong address": a missing/renumbered
    /// port, or the cable held by NSP. Identity-phase failures (timeout, protocol, EOS)
    /// mean the port is alive and the ECU is not answering — that is the ignition, not
    /// the address.</summary>
    private static bool WorthRediscovery(TransportKind transport, Exception ex) =>
        transport is TransportKind.Vcp or TransportKind.D2xx
        && ex is IOException or UnauthorizedAccessException or ArgumentException;

    private static string? Rediscover(AppConfig config, string failed,
        IEnumerable<string>? vcpPorts, Func<string, IEcuLink>? linker,
        Func<IReadOnlyList<FtdiDeviceInfo>>? d2xx)
    {
        try
        {
            return config.Transport switch
            {
                TransportKind.Vcp => EcuDiscovery.FindVcpPort(
                    (vcpPorts ?? SerialVcpLink.AvailablePorts)
                        .Where(p => !string.Equals(p, failed, StringComparison.OrdinalIgnoreCase)),
                    linker),
                TransportKind.D2xx => DifferentSerial(failed, d2xx),
                _ => null,
            };
        }
        catch (InvalidOperationException) { return null; /* nothing better — the original error speaks */ }
    }

    private static string? DifferentSerial(string failed, Func<IReadOnlyList<FtdiDeviceInfo>>? d2xx)
    {
        var serial = EcuDiscovery.FindD2xxSerial(d2xx);
        return string.Equals(serial, failed, StringComparison.OrdinalIgnoreCase) ? null : serial;
    }

    private static void SetAddress(AppConfig config, string address)
    {
        if (config.Transport == TransportKind.Vcp) config.ComPort = address;
        else if (config.Transport == TransportKind.D2xx) config.Serial = address;
    }

    /// <summary>Catalog-driven curves for the "simulate" transport: an idling 4G63T with a
    /// load pull roughly every minute (RPM/TPS up, AFR dips lean, knock counter ticks),
    /// heat soak on coolants, wandering battery — everything needed to develop the logger
    /// without the car. Engineering curves are converted to raw through the catalog
    /// units, so decoded values look right in reads.</summary>
    private static List<SimulatedLink.AnimatedChannel> BuildSimulationChannels(Catalog catalog)
    {
        var scale = new UnitScale(catalog.Units);
        uint seed = 24719;
        double Noise()
        {
            seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5;
            return (seed & 0xFFFFFF) / (double)(0xFFFFFF / 2) - 1.0;
        }
        double RevPull(double t, double power) => Math.Pow(Math.Max(0, Math.Sin(t * 0.105)), power);
        double Rpm(double t) => 850 + 120 * Math.Sin(t * 0.4) + 2400 * RevPull(t, 8);

        var specs = new (int Id, Func<double, double> Engineering)[]
        {
            (384, t => Rpm(t) + 15 * Noise()),                                       // RPM
            (229, t => 20 + 78 * (1 - Math.Exp(-t / 90)) + 0.3 * Noise()),           // Coolant Temperature
            (228, t => 34 + 1.5 * Math.Sin(t / 23) + 0.2 * Noise()),                 // Intake Air Temperature
            (9909, t => 37 + 18 * (1 - Math.Exp(-t / 120)) + 0.002 * Rpm(t) + 0.1 * Noise()), // ECU int temp
            (230, t => 14.7 + 0.35 * Math.Sin(0.9 * t) - 3.2 * RevPull(t, 30) + 0.03 * Noise()), // Wideband O2 1
            (132, t => 14.7 + 0.04 * Math.Sin(t / 7)),                               // Target Lambda
            (225, t => 1.2 + 0.5 * Math.Sin(1.3 * t) + 70 * RevPull(t, 6) + 0.1 * Noise()), // Throttle Position
            (696, t => Math.Floor(60 * RevPull(t, 14))),                             // Knock Sensor 1 Count
            (391, t => 2 + 45 * RevPull(t, 26) * (1 + 0.2 * Noise())),               // Knock Sensor 1 Level
            (5918, t => 13.9 + 0.08 * Math.Sin(t / 3) + 0.02 * Noise()),             // Battery Voltage
            (129, t => 4 + 26 / (1 + Math.Exp(-(Rpm(t) - 2200) / 500)) + 0.2 * Noise()), // Base Ignition Angle
            (2729, t => 128 + 1.5 * Math.Sin(t / 11) + 0.05 * Noise()),              // Fuel Density
        };

        var channels = new List<SimulatedLink.AnimatedChannel>();
        foreach (var (id, engineering) in specs)
        {
            var setting = catalog.FindById(id);
            if (setting?.Addr is null || setting.Type is null)
            {
                Console.Error.WriteLine($"warning: simulate channel id {id} not in catalog — skipped");
                continue;
            }
            // Region split mirrors EcuSnapshot.PickImage ([HW 2026-10-26]): the address
            // magnitude alone selects the window; Global live outputs live in the
            // cmd-33 (Calibration) window.
            var region = setting.Addr.Value >= 32768 ? EcuCommand.Live : EcuCommand.Calibration;
            var unitType = setting.UnitType;
            channels.Add(new SimulatedLink.AnimatedChannel(region, setting.Addr.Value,
                setting.Type.Bytes, setting.Type.Signed,
                t => Math.Round(scale.Inverse(unitType, engineering(t)))));
        }
        return channels;
    }

    /// <summary>Environment summary for the --list flag (cable discovery, session S0).</summary>
    public static string DescribeEnvironment()
    {
        var text = new StringWriter();
        text.WriteLine("FTDI devices (D2XX):");
        try
        {
            var devices = FtdiD2xxLink.Enumerate();
            if (devices.Count == 0) text.WriteLine("  (none attached)");
            foreach (var d in devices)
                text.WriteLine($"  serial={d.SerialNumber,-16} {d.IdDescription}  knownHaltechCable={d.IsKnownHaltechCable()}  {d.Description}");
        }
        catch (Exception ex)
        {
            text.WriteLine($"  unavailable: {ex.Message} (FTD2XX.dll missing?)");
        }
        text.WriteLine("COM ports (VCP):");
        var ports = SerialVcpLink.AvailablePorts.ToArray();
        if (ports.Length == 0) text.WriteLine("  (none)");
        foreach (var p in ports) text.WriteLine($"  {p}");
        if (ports.Length > 0)
            text.WriteLine("  (with no comPort pinned, the first hardware call probes these for a Haltech identity)");
        return text.ToString();
    }

    private static Dictionary<EcuCommand, byte[]> LoadRegionDumps(string directory)
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"replay directory not found: {directory}");
        var images = new Dictionary<EcuCommand, byte[]>();
        foreach (var file in Directory.GetFiles(directory, "dump_cmd*.bin"))
        {
            var match = Regex.Match(Path.GetFileName(file), @"dump_cmd(\d+)\.bin", RegexOptions.IgnoreCase);
            if (!match.Success || !byte.TryParse(match.Groups[1].Value, out var cmdByte)
                || !Enum.IsDefined((EcuCommand)cmdByte))
            {
                Console.Error.WriteLine($"warning: ignoring unrecognized fixture {file}");
                continue;
            }
            var cmd = (EcuCommand)cmdByte;
            var expected = MemoryRegion.For(cmd);
            var bytes = File.ReadAllBytes(file);
            if (bytes.Length != expected.Size)
                Console.Error.WriteLine($"warning: {Path.GetFileName(file)} is {bytes.Length} B, region expects {expected.Size} B");
            images[cmd] = bytes;
        }
        if (images.Count == 0)
            throw new InvalidOperationException($"no dump_cmdNN.bin fixtures in {directory}");
        // dump_cmd0.bin holds the 1 KB identity blob (read at raw address 0); every other
        // dump is the bare region payload — catalog setting addresses are offsets into it.
        return images;
    }
}
