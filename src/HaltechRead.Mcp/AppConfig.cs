using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HaltechRead.Mcp;

/// <summary>How to reach the ECU (or a fixture). Mirrors docs/protocol/03: D2XX is the
/// transport NSP itself uses; VCP is the fallback; replay is offline from logs/ dumps.</summary>
public enum TransportKind
{
    D2xx,
    Vcp,
    Replay,
    /// <summary>Animated fake ECU (catalog-driven) - develops/tests the logger with no cable.</summary>
    Simulate,
}

public sealed class AppConfig
{
    public TransportKind Transport { get; set; } = TransportKind.D2xx;
    /// <summary>FTDI serial number for D2XX (from --list / session step S0). Optional:
    /// unpinned, the first hardware call matches the known Haltech VID/PID table and
    /// caches the winner for the process.</summary>
    public string? Serial { get; set; }
    /// <summary>COM port name for VCP, e.g. "COM6". Optional: unpinned, the first
    /// hardware call probes the attached COM ports for a Haltech identity and caches
    /// the winner — every PC enumerates a different port, --list shows the environment.</summary>
    public string? ComPort { get; set; }
    /// <summary>Frame target byte (frame[3]); hypothesis 0x00 until session S1.</summary>
    public byte Target { get; set; } = 0x00;
    /// <summary>Path to the catalog JSON produced by tools/extract_nsp_catalog.py.</summary>
    public string? CatalogPath { get; set; }
    /// <summary>Raw traffic log directory (gitignored). Null disables file logging.</summary>
    public string? LogDirectory { get; set; } = "logs";
    /// <summary>Fixture directory for replay transport: dump_cmd33.bin / dump_cmd35.bin …</summary>
    public string? ReplayDirectory { get; set; }
    /// <summary>Snapshot auto-refresh when older than this (status tool).</summary>
    public int StaleSeconds { get; set; } = 300;
    /// <summary>Close the cable handle after this many seconds without a cable-touching
    /// call so NSP (or any second owner) can take the port; the next read reconnects
    /// transparently and the snapshot survives in RAM. 0 disables. Default 60.</summary>
    public int IdleReleaseSeconds { get; set; } = 60;

    public static readonly JsonSerializerOptions FileJson = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Precedence: built-in defaults &lt; config.json &lt; CLI flags.</summary>
    public static AppConfig Load(string[] args)
    {
        var config = new AppConfig();
        var configPath = FindFlag(args, "--config")
            ?? (File.Exists("haltech.config.json") ? "haltech.config.json" : null);
        if (configPath is not null)
        {
            if (!File.Exists(configPath))
                throw new FileNotFoundException($"config file not found: {configPath}");
            config = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(configPath), FileJson)
                     ?? throw new InvalidDataException($"invalid config JSON: {configPath}");
        }

        if (FindFlag(args, "--transport") is { } t)
            config.Transport = Enum.TryParse<TransportKind>(t, ignoreCase: true, out var transport)
                ? transport
                : throw new ArgumentException(
                    $"transport must be one of: {string.Join(", ", Enum.GetNames<TransportKind>().Select(n => n.ToLowerInvariant()))} — got '{t}'");
        config.Serial = FindFlag(args, "--serial") ?? config.Serial;
        config.ComPort = FindFlag(args, "--com") ?? config.ComPort;
        if (FindFlag(args, "--target") is { } targetText)
            try
            {
                config.Target = Convert.ToByte(targetText.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                    ? Convert.ToInt32(targetText, 16) : byte.Parse(targetText));
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                throw new ArgumentException($"--target must be a byte (0-255 or 0xNN) — got '{targetText}'", ex);
            }
        config.CatalogPath = FindFlag(args, "--catalog") ?? config.CatalogPath;
        config.LogDirectory = FindFlag(args, "--logs") ?? config.LogDirectory;
        config.ReplayDirectory = FindFlag(args, "--replay-dir") ?? config.ReplayDirectory;
        if (FindFlag(args, "--stale") is { } stale)
            config.StaleSeconds = int.Parse(stale);
        if (FindFlag(args, "--idle-release") is { } idle)
            config.IdleReleaseSeconds = int.Parse(idle);

        config.CatalogPath ??= FindCatalog();
        return config;
    }

    /// <summary>CLI flags that inspect the environment without owning the cable.</summary>
    public static bool HasFlag(string[] args, string name) => args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    internal static string? FindFlag(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)
                && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                return args[i + 1]; // a following "--flag" is not a value (e.g. --serial --com)
        return null;
    }

    /// <summary>Locates the catalog JSON (shipped in the repo under re/cache —
    /// regenerate with tools/extract_nsp_catalog.py when the definition changes).
    /// Searches relative to the cwd and the exe directory, then walks up from
    /// the exe directory (bin/&lt;config&gt;/&lt;tfm&gt;/… → repo root), so one build works
    /// from a dev checkout, a published kit folder, or dotnet test — no hardcoded
    /// dev-machine path. Null when absent; EcuClient turns that into the re-extract hint.</summary>
    public static string? FindCatalog()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = start;
            for (var depth = 0; depth < 8 && dir is not null; depth++)
            {
                var candidate = Path.Combine(dir, "re", "cache", "elite1500_3_13_4.json");
                if (File.Exists(candidate)) return candidate;
                var parent = Directory.GetParent(dir)?.FullName;
                if (string.Equals(parent, dir, StringComparison.OrdinalIgnoreCase)) break;
                dir = parent;
            }
        }
        return null;
    }
}

/// <summary>Appends every wire frame (TX/RX, hex) to logs/traffic-&lt;date&gt;.log so each
/// ECU visit produces the offline fixtures the checklist asks for (docs/protocol/03).</summary>
public sealed class TrafficLog : IDisposable
{
    private readonly object _gate = new();
    private readonly StreamWriter? _writer;
    private bool _writeFailed;

    /// <summary>The file this instance writes to; null when file output is off
    /// (no directory configured, or the file was held by a second process).</summary>
    public string? FilePath { get; }

    public TrafficLog(string? directory)
    {
        if (directory is null) return;
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"traffic-{DateTime.Now:yyyyMMdd-HHmmss}.log");
            _writer = new StreamWriter(path, append: true, Encoding.UTF8) { AutoFlush = true };
            FilePath = path; // published only when the writer is really open
        }
        catch (IOException ex)
        {
            // A second server process in the same second (two open directories) can hold
            // the file — a side artifact must not kill the startup. Same doctrine as Record:
            // note it once, then keep reading the ECU.
            Console.Error.WriteLine($"traffic log open failed ({ex.Message}) — file logging off");
        }
    }

    public void Record(string direction, byte[] frame)
    {
        if (_writer is null) return;
        try
        {
            lock (_gate)
                _writer.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {direction,2} {frame.Length,5} B  {Convert.ToHexString(frame)}");
        }
        catch (IOException ex)
        {
            // The traffic log is a side artifact: a full disk or a deleted log directory
            // must not break the ECU read it shadows. Note it once, then keep reading.
            if (!_writeFailed)
            {
                _writeFailed = true;
                Console.Error.WriteLine($"traffic log write failed ({ex.Message}) — file logging off");
            }
        }
    }

    public void Dispose()
    {
        if (_writer is null) return;
        try { _writer.Dispose(); }
        catch (IOException) { /* nothing left to recover at shutdown */ }
    }
}
