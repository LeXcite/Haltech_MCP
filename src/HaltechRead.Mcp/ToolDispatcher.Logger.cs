using System.Text.Json.Nodes;
using HaltechRead.Core;
using static HaltechRead.Mcp.ToolJson;

namespace HaltechRead.Mcp;

/// <summary>The logger tool: start/stop/status/stats/events over <see cref="ChannelLogger"/>.
/// Partial file of <see cref="ToolDispatcher"/> — the logger section with its own lock.</summary>
public sealed partial class ToolDispatcher
{
    private readonly object _loggerGate = new();
    private ChannelLogger? _logger;

    private JsonNode Logger(JsonObject args)
    {
        var action = (GetString(args, "action") ?? "status").ToLowerInvariant();
        lock (_loggerGate)
            switch (action)
            {
                case "start":
                    return LoggerStart(args);
                case "stop":
                    _logger?.Stop();
                    return LoggerStatusJson(_logger);
                case "status":
                    return LoggerStatusJson(_logger);
                case "stats":
                    return _logger is null
                        ? Json([("running", false), ("note", "logger not started")])
                        : Json([("stats", _logger.Stats())]);
                case "events":
                    var limit = Math.Clamp(GetInt(args, "limit") ?? 200, 1, 5000);
                    return _logger is null
                        ? Json([("running", false), ("events", new JsonArray())])
                        : Json([("events", _logger.Events(limit))]);
                default:
                    throw new ArgumentException($"unknown action: {action}");
            }
    }

    private JsonNode LoggerStart(JsonObject args)
    {
        if (_logger is { IsRunning: true })
            throw new InvalidOperationException("logger already running — stop it first");

        var periodMs = Math.Clamp(GetInt(args, "periodMs") ?? 1000, 100, 60_000);
        var settings = new List<CatalogSetting>();
        foreach (var id in GetIntList(args, "ids"))
            settings.Add(ResolveSetting(id, null));
        foreach (var name in GetStringList(args, "names"))
            settings.Add(ResolveSetting(null, name));

        var rules = new List<EventRule>();
        if (args.TryGetPropertyValue("rules", out var rulesNode) && rulesNode is JsonArray ruleArray)
            foreach (var ruleNode in ruleArray)
            {
                if (ruleNode is not JsonObject ruleObj) continue;
                var kind = ParseRuleKind(GetString(ruleObj, "kind")
                    ?? throw new ArgumentException("rule needs kind: below|above|rising"));
                var ruleChannel = GetString(ruleObj, "name") is { } rn
                    ? ResolveSetting(null, rn)
                    : ResolveSetting(GetInt(ruleObj, "channel"), null);
                if (ruleChannel.Id is null)
                    throw new ArgumentException($"rule channel {ruleChannel.Label} has no id");
                if (settings.All(s => s.Id != ruleChannel.Id)) settings.Add(ruleChannel);
                rules.Add(new EventRule
                {
                    ChannelId = ruleChannel.Id.Value,
                    ChannelLabel = ruleChannel.Label,
                    Kind = kind,
                    Threshold = GetDouble(ruleObj, "threshold") ?? 0,
                    MinDurationMs = GetDouble(ruleObj, "minDurationMs") ?? 0,
                    Hysteresis = GetDouble(ruleObj, "hysteresis") ?? 0,
                });
            }

        var csvPath = ResolveCsvPath(args);
        _logger?.Dispose();
        _logger = ChannelLogger.Start(_client, settings.DistinctBy(s => s.Id).ToList(), rules, periodMs, csvPath);
        return LoggerStatusJson(_logger);
    }

    private string? ResolveCsvPath(JsonObject args)
    {
        object? csv = null;
        if (args.TryGetPropertyValue("csv", out var csvNode) && csvNode is not null)
        {
            try { csv = csvNode.GetValue<bool>() ? "auto" : ""; }
            catch (InvalidOperationException) { csv = csvNode.GetValue<string>(); }
        }
        return csv switch
        {
            null => "auto", // recording without a CSV would lose data on exit — default on
            "auto" => Path.Combine(_client.LogDirectory ?? "logs",
                $"record-{DateTime.Now:yyyyMMdd-HHmmss}.csv"),
            string explicitPath when explicitPath.Length > 0 => explicitPath,
            _ => null,
        };
    }

    private static RuleKind ParseRuleKind(string kind) => kind.ToLowerInvariant() switch
    {
        "below" => RuleKind.Below,
        "above" => RuleKind.Above,
        "rising" => RuleKind.Rising,
        _ => throw new ArgumentException($"rule kind must be below|above|rising, got '{kind}'"),
    };

    private JsonObject LoggerStatusJson(ChannelLogger? logger)
    {
        if (logger is null)
            return Json([("running", false), ("note", "logger not started — start it with ids/names")]);
        var (running, samples, errors) = logger.Status();
        return Json([
            ("running", running),
            ("periodMs", logger.PeriodMs),
            ("startedAtUtc", logger.StartedAtUtc),
            ("stoppedAtUtc", logger.StoppedAtUtc),
            ("elapsedSeconds", logger.StartedAtUtc is { } from
                ? Math.Round(((logger.StoppedAtUtc ?? DateTime.UtcNow) - from).TotalSeconds, 1) : (double?)null),
            ("samples", samples),
            ("errors", errors),
            ("lastError", logger.LastError),
            ("csvPath", logger.CsvPath),
            ("rules", logger.RuleDescriptions),
        ]);
    }
}
