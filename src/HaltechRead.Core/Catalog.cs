using System.Text.Json;
using System.Text.Json.Serialization;

namespace HaltechRead.Core;

public sealed record CatalogType(int Bytes, bool Signed);

public sealed record CatalogDimensions(int Slice, int Row, int Col)
{
    public int CellCount => Slice * Row * Col;
    public override string ToString() => $"{{{Slice},{Row},{Col}}}";
}

public sealed class CatalogSetting
{
    public int? Id { get; set; }
    public string? Name { get; set; }
    public string? Kind { get; set; }
    public string? LongName { get; set; }
    public string? ShortName { get; set; }
    public string? Description { get; set; }
    public string? Menu { get; set; }
    public List<string>? Path { get; set; }
    /// <summary>"calib" (cmd-33 window, incl. live outputs) / "live" (cmd-35 window) / null.
    /// [HW 2026-10-26] split by addr magnitude — hdef itself carries no region attribute.</summary>
    public string? Region { get; set; }
    public int? Addr { get; set; }
    public CatalogType? Type { get; set; }
    public CatalogDimensions? Dims { get; set; }
    public bool IsTable { get; set; }
    public bool Global { get; set; }
    public string? ObjectId { get; set; }
    public int? UnitType { get; set; }
    public double? Min { get; set; }
    public double? Max { get; set; }
    public Dictionary<string, string?>? Enum { get; set; }
    public Dictionary<string, string?>? Attrs { get; set; }

    [JsonIgnore] public bool IsObject => Kind == "object";

    /// <summary>Display label — LongName, falling back to machine name/id.</summary>
    [JsonIgnore]
    public string Label => LongName ?? Name ?? $"setting {Id}";
}

public sealed record ScalePoint(int Raw, double Scaled, string? Label);

public sealed class CatalogUnit
{
    public int UnitType { get; set; }
    public string? UnitTypeName { get; set; }
    public int Group { get; set; }
    public int IndexInGroup { get; set; }
    public string? Unit { get; set; }
    public string? LongUnit { get; set; }
    public int Decimals { get; set; }
    public int RangeHint { get; set; }
    public List<ScalePoint> Points { get; set; } = [];
}

public sealed class Catalog
{
    public string? Format { get; set; }
    public string? Source { get; set; }
    public int? Product { get; set; }
    public string? Variant { get; set; }
    public string? FrameworkVersion { get; set; }
    public string? Notes { get; set; }
    /// <summary>How the unit table load went during extraction ("ok", "skipped", or the
    /// failure note); empty units mean every value decodes as a raw integer.</summary>
    public string? UnitsStatus { get; set; }
    public List<CatalogSetting> Settings { get; set; } = [];
    public List<CatalogUnit> Units { get; set; } = [];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public static Catalog Load(string json) =>
        JsonSerializer.Deserialize<Catalog>(json, JsonOptions)
        ?? throw new InvalidDataException("catalog JSON deserialized to null");

    public static Catalog LoadFile(string path) => Load(File.ReadAllText(path));

    private Dictionary<int, CatalogSetting>? _byId;
    private Dictionary<string, CatalogSetting>? _byName;

    private void EnsureIndexes()
    {
        if (_byId is not null) return;
        // build both, publish last: a concurrent reader must never see one index
        // populated while the other is still null
        var byId = Settings.Where(s => s.Id is not null && !s.IsObject)
            .GroupBy(s => s.Id!.Value).ToDictionary(g => g.Key, g => g.First());
        var byName = Settings.Where(s => s.Name is not null && !s.IsObject)
            .GroupBy(s => s.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        _byId = byId;
        _byName = byName;
    }

    public CatalogSetting? FindById(int id)
    {
        EnsureIndexes();
        return _byId!.GetValueOrDefault(id);
    }

    public CatalogSetting? FindByName(string name)
    {
        EnsureIndexes();
        return _byName!.GetValueOrDefault(name);
    }

    public IEnumerable<CatalogSetting> LiveChannels() => Settings.Where(s => s.Global && s.Addr is not null);

    public IEnumerable<CatalogSetting> Tables() => Settings.Where(s => s.IsTable && s.Addr is not null);
}
