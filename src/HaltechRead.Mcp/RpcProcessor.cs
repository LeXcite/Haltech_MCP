using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace HaltechRead.Mcp;

/// <summary>Transport-agnostic MCP request processing (JSON-RPC 2.0 subset:
/// initialize / ping / tools.list / tools.call). One input line of JSON in,
/// one response line out (null for notifications). The stdio loop
/// (<see cref="McpServer"/>) is its only in-product caller.</summary>
public sealed class RpcProcessor
{
    public const string ProtocolVersion = "2025-03-26";

    private static readonly JsonSerializerOptions RpcJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly ToolDispatcher _tools;

    public RpcProcessor(ToolDispatcher tools) => _tools = tools;

    /// <summary>Handles one JSON-RPC message; returns the response JSON or null when the
    /// message was a notification. Throws only for faults that warrant -32603 upstream.</summary>
    public string? Process(string json)
    {
        JsonNode? request;
        try
        {
            request = JsonNode.Parse(json);
        }
        catch (JsonException ex)
        {
            return Error(null, -32700, $"parse error: {ex.Message}");
        }
        if (request is JsonArray batch)
            return ProcessBatch(batch);
        return Handle(request);
    }

    private string? ProcessBatch(JsonArray batch)
    {
        var responses = new JsonArray();
        foreach (var item in batch)
        {
            try
            {
                if (Handle(item) is { } response)
                    responses.Add(JsonNode.Parse(response));
            }
            catch (Exception ex)
            {
                // one bad item must not lose the whole batch — echo its id with the fault
                var id = item is JsonObject o ? o["id"]?.DeepClone() : null;
                responses.Add(JsonNode.Parse(Error(id, -32603, ex.Message)));
            }
        }
        return responses.Count == 0 ? null : responses.ToJsonString(RpcJson);
    }

    private string? Handle(JsonNode? request)
    {
        if (request is not JsonObject obj || obj["method"] is not JsonValue)
            return null; // a response arriving from the peer — nothing to answer

        var method = obj["method"]!.GetValue<string>();
        var id = obj["id"]?.DeepClone();
        var parameters = obj["params"] as JsonObject;

        switch (method)
        {
            case "initialize":
                return Result(id, new JsonObject
                {
                    ["protocolVersion"] = ProtocolVersion,
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "haltech-read", ["version"] = ToolDispatcher.ServerVersion },
                });

            case "notifications/initialized":
                return null;

            case "ping":
                return Result(id, new JsonObject());

            case "tools/list":
                return Result(id, new JsonObject { ["tools"] = _tools.ListTools() });

            case "tools/call":
                return HandleToolCall(id, parameters);

            default:
                return id is not null ? Error(id, -32601, $"method not found: {method}") : null;
        }
    }

    private string HandleToolCall(JsonNode? id, JsonObject? parameters)
    {
        var name = parameters?["name"]?.GetValue<string>() ?? "";
        var arguments = parameters?["arguments"] as JsonObject;
        JsonNode payload;
        bool isError;
        try
        {
            payload = _tools.Call(name, arguments ?? []);
            isError = false;
        }
        catch (Exception ex)
        {
            isError = true;
            payload = new JsonObject { ["error"] = ex.Message, ["errorType"] = ex.GetType().Name };
            if (ex.InnerException is not null)
                payload["detail"] = ex.InnerException.Message;
            Console.Error.WriteLine($"tool {name} failed: {ex}");
        }

        var text = payload.ToJsonString(ToolDispatcher.ResultJson);
        return Result(id, new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["structuredContent"] = payload,
            ["isError"] = isError,
        });
    }

    private static string Result(JsonNode? id, JsonNode result) => Serialize(new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["result"] = result,
    });

    private static string Error(JsonNode? id, int code, string message) => Serialize(new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    });

    private static string Serialize(JsonObject message) => JsonSerializer.Serialize(message, RpcJson);
}
