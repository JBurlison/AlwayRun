using System.Text;
using AlwaysRun.McpBridge;

// MCP stdio requires pure UTF-8 without BOM on stdin/stdout; diagnostics go only to stderr.
var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
Console.InputEncoding = utf8NoBom;
Console.OutputEncoding = utf8NoBom;

if (args.Any(a => a is "-h" or "--help"))
{
    Console.Error.WriteLine("AlwaysRun.McpBridge — stdio-to-HTTP MCP bridge for Claude Desktop and local MCP clients");
    Console.Error.WriteLine("Usage: AlwaysRun.McpBridge.exe [http://<internal-ip>:5080/mcp]");
    Console.Error.WriteLine("Env:   ALWAYSRUN_MCP_URL (default: http://127.0.0.1:5080/mcp)");
    return 0;
}

if (!McpStdioBridge.TryResolveEndpoint(args, Environment.GetEnvironmentVariable("ALWAYSRUN_MCP_URL"), out var endpoint, out var error) ||
    endpoint is null)
{
    Console.Error.WriteLine($"[AlwaysRun.McpBridge] {error}");
    return 1;
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    cts.Cancel();
};

using var httpClient = new HttpClient
{
    Timeout = TimeSpan.FromSeconds(60)
};

var bridge = new McpStdioBridge(endpoint, httpClient, Console.In, Console.Out, Console.Error);
await bridge.RunAsync(cts.Token);
return 0;
