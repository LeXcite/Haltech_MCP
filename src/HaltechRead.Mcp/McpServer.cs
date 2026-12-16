using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace HaltechRead.Mcp;

/// <summary>stdio transport for MCP: newline-delimited JSON-RPC over stdin/stdout.
/// All protocol logic lives in <see cref="RpcProcessor"/>; stderr is for logs,
/// stdout is sacred wire traffic.</summary>
public sealed class McpServer : IDisposable
{
    private static readonly JsonSerializerOptions RpcJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly StreamReader _stdin;
    private readonly StreamWriter _stdout;
    private readonly RpcProcessor _rpc;

    public McpServer(EcuClient client)
    {
        _stdin = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8);
        _stdout = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true };
        _rpc = new RpcProcessor(new ToolDispatcher(() => client));
    }

    public void Run()
    {
        while (_stdin.ReadLine() is { } line)
        {
            if (line.Trim().Length == 0) continue;
            try
            {
                if (_rpc.Process(line) is { } response)
                    _stdout.WriteLine(response);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"server fault: {ex}");
                _stdout.WriteLine(JsonSerializer.Serialize(new
                {
                    jsonrpc = "2.0",
                    id = (object?)null,
                    error = new { code = -32603, message = ex.Message },
                }, RpcJson));
            }
        }
    }

    /// <summary>Flushes the wire. The console streams themselves are owned by the host
    /// and must not be disposed here.</summary>
    public void Dispose() => _stdout.Flush();
}
