using System.Text.Json;
using System.Text.Json.Nodes;
using HaltechRead.Core;
using HaltechRead.Protocol;

namespace HaltechRead.Mcp;

/// <summary>JSON shaping for tool results: the camelCase serializer settings, the
/// object/array builders, the argument readers and the pure display helpers. Stateless —
/// the dispatcher and its logger partial reach these via `using static`.</summary>
internal static class ToolJson
{
    private static readonly JsonSerializerOptions ResultJson = ToolDispatcher.ResultJson;

    public static JsonNode JsonSerialize(object value) =>
        JsonSerializer.SerializeToNode(value, ResultJson)!;

    public static JsonObject Json(params (string Key, object? Value)[] pairs)
    {
        var o = new JsonObject();
        foreach (var (key, value) in pairs)
            o[key] = value is null ? null : JsonSerializer.SerializeToNode(value, ResultJson);
        return o;
    }

    // ------------------------------------------------------------ argument readers

    public static string? GetString(JsonObject args, string key) =>
        args.TryGetPropertyValue(key, out var v) ? v?.GetValue<string>() : null;

    public static int? GetInt(JsonObject args, string key) =>
        args.TryGetPropertyValue(key, out var v) && v is not null ? v.GetValue<int>() : null;

    public static bool? GetBool(JsonObject args, string key) =>
        args.TryGetPropertyValue(key, out var v) && v is not null ? v.GetValue<bool>() : null;

    public static double? GetDouble(JsonObject args, string key) =>
        args.TryGetPropertyValue(key, out var v) && v is not null ? v.GetValue<double>() : null;

    public static List<int> GetIntList(JsonObject args, string key) =>
        args.TryGetPropertyValue(key, out var v) && v is JsonArray a
            ? a.Select(x => x!.GetValue<int>()).ToList()
            : [];

    public static List<string> GetStringList(JsonObject args, string key) =>
        args.TryGetPropertyValue(key, out var v) && v is JsonArray a
            ? a.Select(x => x!.GetValue<string>()).ToList()
            : [];

    // ------------------------------------------------------------ result shaping

    public static bool Matches(CatalogSetting s, string query) =>
        (s.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (s.LongName?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false) ||
        (s.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    public static JsonObject ReadingJson(Reading? reading, CatalogSetting setting) => new()
    {
        ["id"] = setting.Id,
        ["name"] = setting.Name,
        ["longName"] = setting.LongName,
        ["menu"] = setting.Menu,
        ["addr"] = setting.Addr,
        ["raw"] = reading?.Raw,
        ["value"] = reading?.Value,
        ["unit"] = reading?.Unit,
        ["text"] = reading?.Text,
        ["enumLabel"] = reading?.EnumLabel,
        ["outOfRange"] = reading?.OutOfRange,
    };

    // ------------------------------------------------------------ display helpers

    /// <summary>Snapshot age in seconds for tool responses; null when nothing was pulled.</summary>
    public static double? AgeSeconds(EcuClient client) =>
        client.SnapshotAge is { } age ? Math.Round(age.TotalSeconds, 1) : null;

    /// <summary>The catalog is generated for one product/fw family; a mismatch means
    /// every decoded value is suspect. Null when they agree or either side is unknown.</summary>
    public static string? DescribeCatalogMismatch(IdentityBlob? identity, Catalog catalog)
    {
        if (identity is null) return null;
        var problems = new List<string>();
        if (catalog.Product is { } product && product != identity.ProductId)
            problems.Add($"catalog product {product} ≠ ECU product {identity.ProductId}");
        if (Version.TryParse(catalog.FrameworkVersion, out var fw)
            && (fw.Major != identity.Firmware.Major || fw.Minor != identity.Firmware.Minor))
            problems.Add($"catalog fw {fw.Major}.{fw.Minor} ≠ ECU fw {identity.Firmware.Major}.{identity.Firmware.Minor}");
        return problems.Count == 0
            ? null
            : string.Join("; ", problems) + " — addresses and unit scales may be wrong";
    }

    /// <summary>SAE J2012/ISO 15031 style rendering of a raw DTC word. The exact encoding
    /// Elite stores is [UNVERIFIED]; this is the standard display NSP uses.</summary>
    public static string DescribeObdCode(int raw)
    {
        var prefix = (raw >> 14) switch { 0 => 'P', 1 => 'C', 2 => 'B', _ => 'U' };
        return $"{prefix}{(raw >> 12) & 3}{(raw >> 8) & 0xF:X}" +
               $"{(raw >> 4) & 0xF:X}{raw & 0xF:X}";
    }
}
