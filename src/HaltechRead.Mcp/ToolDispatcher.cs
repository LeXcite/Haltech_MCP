using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using HaltechRead.Core;
using static HaltechRead.Mcp.ToolJson;

namespace HaltechRead.Mcp;

/// <summary>The read-only tool surface (docs/protocol/00, Phase 1): status / channels /
/// live / maps / params / dtcs / log. There is no parameter that could ever write.
/// Tool descriptions live in <see cref="ToolSchemas"/>, JSON shaping in <see cref="ToolJson"/>,
/// the logger tool in the ToolDispatcher.Logger partial file.</summary>
public sealed partial class ToolDispatcher
{
    public static readonly JsonSerializerOptions ResultJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Informational version of the running assembly (1.0.0+&lt;git sha&gt; when
    /// built inside the repo); lets a remote client always tell which build it talks to.
    /// Shared with the MCP serverInfo so protocol-level and tool-level versions agree.</summary>
    internal static readonly string ServerVersion =
        typeof(ToolDispatcher).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "dev";

    private readonly Func<EcuClient> _clientFactory;

    public ToolDispatcher(Func<EcuClient> clientFactory) => _clientFactory = clientFactory;

    /// <summary>Resolves the current client per call so a replaced EcuClient (config
    /// change) is picked up without restarting the MCP endpoint.</summary>
    private EcuClient _client => _clientFactory();

    public JsonArray ListTools() => ToolSchemas.All();

    public JsonNode Call(string name, JsonObject args) => name switch
    {
        "status" => Status(GetBool(args, "refresh") ?? false),
        "refresh" => Refresh(),
        "channels" => Channels(args),
        "live" => Live(args),
        "maps" => Maps(args),
        "params" => Params(args),
        "dtcs" => Dtcs(GetBool(args, "fullDefinitions") ?? false),
        "log" => LogDump(args),
        "cable" => Cable(GetString(args, "action") ?? "status"),
        "logger" => Logger(args),
        _ => throw new ArgumentException($"unknown tool: {name}"),
    };

    // ---------------------------------------------------------------- tools

    private JsonNode Status(bool refresh)
    {
        var (identity, connectionError) = _client.TryIdentity();
        // the configured staleness threshold is a promise — status honours it
        var auto = _client.StaleSeconds > 0
                   && _client.SnapshotAge > TimeSpan.FromSeconds(_client.StaleSeconds);
        if (refresh || auto) _client.Refresh();
        var catalog = _client.Catalog;
        return Json([
            ("connected", identity is not null && _client.IsConnected),
            ("cableEnabled", _client.CableEnabled),
            ("connectionError", connectionError),
            ("transport", _client.TransportDescription),
            ("cableAddress", _client.LinkAddress),
            ("serverVersion", ServerVersion),
            ("refreshedNow", refresh || auto ? true : (bool?)null),
            ("firmware", identity?.Firmware.ToString()),
            ("product", identity?.ProductName),
            ("productId", identity?.ProductId),
            ("variant", identity?.Variant),
            ("protocolRevision", identity?.ProtocolRevision),
            ("serialNumber", identity?.SerialNumber),
            ("definitionFamily", identity?.DefinitionFamily),
            ("catalog", new
            {
                source = catalog.Source,
                product = catalog.Product,
                frameworkVersion = catalog.FrameworkVersion,
                settings = catalog.Settings.Count(s => !s.IsObject),
                objects = catalog.Settings.Count(s => s.IsObject),
                liveChannels = catalog.LiveChannels().Count(),
                tables = catalog.Tables().Count(),
                unitScales = catalog.Units.Count,
            }),
            ("catalogMismatch", DescribeCatalogMismatch(identity, catalog)),
            ("unitsWarning", catalog.Units.Count == 0 && catalog.Settings.Any(s => s.UnitType is not null)
                ? "catalog carries no unit scales — values decode as raw integers; regenerate with tools/extract_nsp_catalog.py"
                : null),
            ("snapshotAgeSeconds", AgeSeconds(_client)),
            ("readOnly", true),
        ]);
    }

    private JsonNode Refresh()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var snapshot = _client.Refresh();
        sw.Stop();
        return Json([
            ("refreshed", true),
            ("elapsedMs", sw.ElapsedMilliseconds),
            ("calibrationBytes", snapshot.HasCalibration ? 32768 : 0),
            ("liveBytes", snapshot.HasLive ? 375808 : 0),
        ]);
    }

    private JsonNode Channels(JsonObject args)
    {
        var limit = GetInt(args, "limit") ?? 100;
        var query = GetString(args, "query");
        var menu = GetString(args, "menu");
        var snapshot = _client.PeekSnapshot();

        IEnumerable<CatalogSetting> seq = _client.Catalog.LiveChannels();
        if (menu is not null)
            seq = seq.Where(s => string.Equals(s.Menu, menu, StringComparison.OrdinalIgnoreCase));
        if (query is not null)
            seq = seq.Where(s => Matches(s, query));

        var rows = new List<JsonNode>();
        var matched = 0;
        foreach (var setting in seq)
        {
            matched++;
            if (rows.Count >= limit) continue;
            var reading = snapshot?.Read(setting);
            rows.Add(ReadingJson(reading, setting));
        }
        return Json([
            ("snapshot", snapshot is null ? "not loaded — call refresh" : (object)"loaded"),
            ("matched", matched),
            ("returned", rows.Count),
            ("channels", rows),
        ]);
    }

    private JsonNode Live(JsonObject args)
    {
        var ids = GetIntList(args, "ids");
        var names = GetStringList(args, "names");
        if (ids.Count == 0 && names.Count == 0)
            throw new ArgumentException("provide ids and/or names");
        var snapshot = RequireSnapshot();

        var readings = new List<JsonNode>();
        var unknown = new List<string>();
        var noData = new List<string>();
        foreach (var id in ids)
        {
            if (_client.Catalog.FindById(id) is not { } setting) { unknown.Add($"id {id}"); continue; }
            if (snapshot.Read(setting) is { } reading) readings.Add(ReadingJson(reading, setting));
            else noData.Add($"id {id}"); // the catalog knows it, but its region image is not loaded
        }
        foreach (var name in names)
        {
            if (_client.Catalog.FindByName(name) is not { } setting) { unknown.Add($"name {name}"); continue; }
            if (snapshot.Read(setting) is { } reading) readings.Add(ReadingJson(reading, setting));
            else noData.Add($"name {name}");
        }
        return Json([
            ("snapshotAgeSeconds", AgeSeconds(_client)),
            ("values", readings),
            ("unknown", unknown.Count > 0 ? unknown : null),
            ("noSnapshotData", noData.Count > 0 ? noData : null),
        ]);
    }

    private JsonNode Maps(JsonObject args)
    {
        var action = GetString(args, "action") ?? "list";
        var catalog = _client.Catalog;

        if (action.Equals("list", StringComparison.OrdinalIgnoreCase))
        {
            var limit = GetInt(args, "limit") ?? 100;
            var query = GetString(args, "query");
            IEnumerable<CatalogSetting> seq = catalog.Tables();
            if (query is not null) seq = seq.Where(s => Matches(s, query));
            var rows = seq.Take(limit).Select(t => (JsonNode)new JsonObject
            {
                ["id"] = t.Id,
                ["name"] = t.Name,
                ["longName"] = t.LongName,
                ["menu"] = t.Menu,
                ["addr"] = t.Addr,
                ["dims"] = t.Dims?.ToString(),
            });
            return Json([("tables", new JsonArray(rows.ToArray())), ("limit", limit)]);
        }

        if (!action.Equals("read", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"unknown action: {action}");

        var table = ResolveSetting(GetInt(args, "id"), GetString(args, "name"));
        if (table.Dims is null) throw new ArgumentException($"setting {table.Id} is not a table");
        var snapshot = RequireSnapshot();

        var cells = snapshot.ReadCells(table);
        var slice = Math.Clamp(GetInt(args, "slice") ?? 0, 0, Math.Max(0, table.Dims.Slice - 1));
        var (rowCount, colCount) = (table.Dims.Row, table.Dims.Col);
        var perSlice = cells.Skip(slice * rowCount * colCount).Take(rowCount * colCount).ToList();
        if (perSlice.Count == 0)
            throw new ArgumentException($"table {table.Id} has no data in the current snapshot (region/image missing)");

        var result = new JsonObject
        {
            ["id"] = table.Id,
            ["name"] = table.Name,
            ["longName"] = table.LongName,
            ["dims"] = new JsonObject { ["slice"] = table.Dims.Slice, ["row"] = rowCount, ["col"] = colCount },
            ["slice"] = slice,
            ["unit"] = cells[0].Unit,
            ["note"] = "cells ordered row→col; axis linking not yet hardware-verified",
        };
        if ((GetBool(args, "grid") ?? true) && rowCount > 1 && colCount > 1)
        {
            var grid = new JsonArray();
            for (var r = 0; r < rowCount; r++)
                grid.Add(new JsonArray(perSlice.Skip(r * colCount).Take(colCount)
                    .Select(c => (JsonNode)c.Value).ToArray()));
            result["grid"] = grid;
        }
        else
        {
            result["cells"] = new JsonArray(perSlice.Select(c => (JsonNode)c.Value).ToArray());
        }
        if (perSlice.Count < rowCount * colCount)
            result["truncated"] = true; // the region image ends mid-table — cells are short
        return result;
    }

    private JsonNode Params(JsonObject args)
    {
        var limit = GetInt(args, "limit") ?? 100;
        var query = GetString(args, "query");
        var menu = GetString(args, "menu");
        var includeTables = GetBool(args, "includeTables") ?? false;
        var snapshot = _client.PeekSnapshot();

        IEnumerable<CatalogSetting> seq = _client.Catalog.Settings.Where(s => !s.IsObject && s.Addr is not null);
        if (!includeTables) seq = seq.Where(s => !s.IsTable);
        if (menu is not null) seq = seq.Where(s => string.Equals(s.Menu, menu, StringComparison.OrdinalIgnoreCase));
        if (query is not null) seq = seq.Where(s => Matches(s, query));

        var rows = new List<JsonNode>();
        var matched = 0;
        foreach (var setting in seq)
        {
            matched++;
            if (rows.Count >= limit) continue;
            var reading = snapshot?.Read(setting);
            var row = new JsonObject
            {
                ["id"] = setting.Id,
                ["name"] = setting.Name,
                ["longName"] = setting.LongName,
                ["menu"] = setting.Menu,
                ["addr"] = setting.Addr,
                ["region"] = setting.Region,
                ["bytes"] = setting.Type?.Bytes,
                ["signed"] = setting.Type?.Signed,
                ["unitType"] = setting.UnitType,
                ["min"] = setting.Min,
                ["max"] = setting.Max,
            };
            if (reading is not null)
            {
                row["value"] = reading.Value;
                row["text"] = reading.Text;
            }
            rows.Add(row);
        }
        return Json([("matched", matched), ("returned", rows.Count), ("params", rows)]);
    }

    private JsonNode Dtcs(bool fullDefinitions)
    {
        var catalog = _client.Catalog;
        var snapshot = RequireSnapshot();

        // Active codes: DTC_ERRORS is a u16 array in the live image (catalog id 2860).
        var active = new List<object>();
        if (catalog.FindByName("DTC_ERRORS") is { } errors)
        {
            foreach (var cell in snapshot.ReadCells(errors))
                if (cell.Raw != 0)
                    active.Add(new { raw = cell.Raw, code = DescribeObdCode((int)cell.Raw) });
        }

        // Per-DTC severity cells (324 u32 slots, calib space) — semantics pending S4.
        var severity = catalog.Settings
            .Where(s => s.Name == "DTC_Severity" && s.Addr is not null)
            .OrderBy(s => s.Addr)
            .ToList();
        var nonZeroSeverity = new List<object>();
        for (var i = 0; i < severity.Count; i++)
        {
            var reading = snapshot.Read(severity[i]);
            if (reading is { Raw: not 0 })
                nonZeroSeverity.Add(new { index = i, id = severity[i].Id, addr = severity[i].Addr, raw = reading.Raw });
        }

        var definitions = catalog.Settings
            .Where(s => s.IsObject && s.Name?.EndsWith("_DTC_DEF") == true)
            .OrderBy(s => int.TryParse(s.ObjectId, out var oid) ? oid : int.MaxValue)
            .ToList();

        var result = new JsonObject
        {
            ["activeCodes"] = JsonSerialize(active),
            ["activeCount"] = active.Count,
            ["severityCellsNonZero"] = JsonSerialize(nonZeroSeverity),
            ["severityCellsTotal"] = severity.Count,
            ["definitionCount"] = definitions.Count,
            ["note"] = "raw code→P0xxx mapping and severity semantics pending hardware verification; definitions are ordered by objectId",
        };
        if (fullDefinitions)
        {
            result["definitions"] = new JsonArray(definitions.Select(d => (JsonNode)new JsonObject
            {
                ["objectId"] = d.ObjectId,
                ["name"] = d.Name,
            }).ToArray());
        }
        return result;
    }

    private JsonNode LogDump(JsonObject args)
    {
        var action = GetString(args, "action") ?? "dump";
        if (!action.Equals("dump", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException($"unknown action: {action}");
        var offset = GetInt(args, "offset") ?? 0;
        if (offset < 0) throw new ArgumentException("offset must be >= 0");
        var length = Math.Clamp(GetInt(args, "length") ?? 256, 1, 65536);

        var bytes = _client.ReadLogMemory((uint)offset, (uint)length);
        return Json([
            ("region", "logMemory(cmd40)"),
            ("offset", offset),
            ("length", bytes.Length),
            ("base64", Convert.ToBase64String(bytes)),
            ("hexHead", Convert.ToHexString(bytes.AsSpan(0, Math.Min(64, bytes.Length)))),
            ("note", "logger memory layout decoding pending (offline analysis of logs/ dumps)"),
        ]);
    }

    private JsonNode Cable(string action)
    {
        switch (action.ToLowerInvariant())
        {
            case "release":
                _client.ReleaseCable();
                break;
            case "connect":
                // take the port back from NSP: re-enable first, Connect() refuses while released
                _client.CableEnabled = true;
                _client.Connect();
                break;
            case "status":
                break;
            default:
                throw new ArgumentException($"unknown action: {action}");
        }
        return Json([
            ("cableEnabled", _client.CableEnabled),
            ("cableOpen", _client.IsConnected),
            ("cableAddress", _client.LinkAddress),
            ("releaseError", _client.LastReleaseError),
            ("identity", _client.Identity is null ? null : new
            {
                firmware = _client.Identity.Firmware.ToString(),
                product = _client.Identity.ProductName,
                serial = _client.Identity.SerialNumber,
            }),
            ("snapshotAgeSeconds", AgeSeconds(_client)),
        ]);
    }

    // ------------------------------------------------------------ instance helpers

    private EcuSnapshot RequireSnapshot() =>
        _client.PeekSnapshot()
        ?? throw new InvalidOperationException("no ECU snapshot yet — call the status tool (connects) then refresh");

    private CatalogSetting ResolveSetting(int? id, string? name)
    {
        CatalogSetting? setting = id is not null ? _client.Catalog.FindById(id.Value) : null;
        setting ??= name is not null ? _client.Catalog.FindByName(name) : null;
        return setting ?? throw new ArgumentException(
            $"setting not found (id={id}, name={name}) — search it via channels/params first");
    }
}
