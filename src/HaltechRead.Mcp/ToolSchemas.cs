using System.Text.Json.Nodes;

namespace HaltechRead.Mcp;

/// <summary>The 10 tool schemas handed to the MCP client (tools/list). Pure description
/// data — no client state is needed, so it lives outside the dispatcher itself.</summary>
internal static class ToolSchemas
{
    public static JsonArray All() =>
    [
        ToolSchema("status",
            "ECU connection identity (fw/product/serial), catalog stats and snapshot freshness. Connects on first call; auto-refreshes a snapshot older than the configured staleSeconds.",
            ("refresh", "boolean", "also pull fresh calibration+live images (takes a few seconds)", false)),
        ToolSchema("refresh",
            "Pull the calibration (cmd 33) and live (cmd 35) region images from the ECU and rebuild the local snapshot. All read tools then answer from RAM without touching the bus."),
        ToolSchema("channels",
            "List live (global) channels from the catalog, decoded from the current snapshot.",
            ("query", "string", "case-insensitive substring over name/longName/description", false),
            ("menu", "string", "filter by top-level menu, e.g. 'Trigger'", false),
            ("limit", "integer", "max rows (default 100)", false)),
        ToolSchema("live",
            "Decoded current values for specific channels by numeric data id and/or machine name.",
            ("ids", "array", "numeric setting ids, e.g. [384]", false),
            ("names", "array", "machine names, e.g. [\"RPM\"]", false)),
        ToolSchema("maps",
            "Fuel/ignition tables: action=list enumerates tables; action=read returns one table's cells (slice→row→col order). Axis linking is not yet hardware-verified.",
            ("action", "string", "list | read (default list)", false),
            ("id", "integer", "table data id (read)", false),
            ("name", "string", "table machine name (read)", false),
            ("slice", "integer", "3D table slice index, default 0", false),
            ("grid", "boolean", "return rows as 2D grid instead of flat cells (default true)", false),
            ("query", "string", "filter for list", false),
            ("limit", "integer", "max rows for list (default 100)", false)),
        ToolSchema("params",
            "Search the settings catalog (tuning parameters — read-only view, tuning is done in NSP).",
            ("query", "string", "substring over name/longName/description", false),
            ("menu", "string", "top-level menu filter", false),
            ("includeTables", "boolean", "also include table/array settings", false),
            ("limit", "integer", "max rows (default 100)", false)),
        ToolSchema("dtcs",
            "Diagnostic trouble codes from the current snapshot: active code list (DTC_ERRORS) + non-zero severity cells + the definition index. Mapping semantics pending hardware verification.",
            ("fullDefinitions", "boolean", "include all 762 DTC definitions instead of counts only", false)),
        ToolSchema("log",
            "Raw bytes from the logger/oscilloscope memory region (cmd 40, write-disabled by protocol). Format decoding is pending offline analysis.",
            ("action", "string", "dump (default)", false),
            ("offset", "integer", "byte offset into the region", false),
            ("length", "integer", "bytes to read (default 256, max 65536)", false)),
        ToolSchema("cable",
            "Hardware cable handle: status | release (free the USB port so Haltech NSP can open it while this server keeps running) | connect (take the cable back).",
            ("action", "string", "status | release | connect (default status)", false)),
        ToolSchema("logger",
            "Strip-chart recorder: pulls a fresh snapshot every period and appends decoded channel values to a CSV + in-memory ring + event rules. Actions: start | stop | status | stats | events.",
            ("action", "string", "start | stop | status | stats | events (default status)", false),
            ("ids", "array", "channel data ids to record, e.g. [384, 230] (start)", false),
            ("names", "array", "channel machine names to record (start)", false),
            ("periodMs", "integer", "poll period ms, default 1000 (start)", false),
            ("csv", "string", "true → logs/record-<timestamp>.csv, false → off, or an explicit path (start, default true)", false),
            ("rules", "array", "event rules: [{channel:<id>|name:\"X\", kind:\"below\"|\"above\"|\"rising\", threshold?, minDurationMs?, hysteresis?}] (start)", false),
            ("limit", "integer", "max events rows (default 200)", false)),
    ];

    private static JsonObject ToolSchema(string name, string description, params (string Name, string Type, string Description, bool Required)[] args)
    {
        var properties = new JsonObject();
        var required = new JsonArray();
        foreach (var (argName, type, argDescription, isRequired) in args)
        {
            properties[argName] = new JsonObject { ["type"] = type, ["description"] = argDescription };
            if (isRequired) required.Add(argName);
        }
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = properties,
                ["required"] = required,
            },
        };
    }
}
