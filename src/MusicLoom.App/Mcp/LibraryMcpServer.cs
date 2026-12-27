using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MusicLoom.App;

// Stateless Streamable HTTP. Never use a wildcard prefix or open the listener
// until the user has opted in and the per-user credential is available.
internal sealed class LibraryMcpServer : IDisposable
{
    public const int DefaultPort = 39731;
    private const int MaxBody = 1024 * 1024;
    private const string Modern = "2026-07-28";
    private const string Legacy = "2025-11-25";
    private static readonly string[] Versions = [Modern, Legacy, "2025-06-18", "2025-03-26", "2024-11-05"];
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _clients = new(4);
    private readonly LibraryMcpTools _tools;
    private readonly byte[] _authorization;
    private readonly Action<Exception> _failed;
    public Uri Endpoint { get; }
    public bool Running => _listener.IsListening;

    public LibraryMcpServer(string token, LibraryMcpTools tools, Action<Exception> failed, int port = DefaultPort)
    {
        if (token.Length < 32) throw new ArgumentException("Missing access token.");
        // HTTP.sys can require an administrator URL reservation for a numeric
        // IP prefix. Use the localhost namespace and still verify peer and Host.
        Endpoint = new Uri($"http://localhost:{port}/mcp/");
        _tools = tools;
        _failed = failed;
        _authorization = Encoding.UTF8.GetBytes("Bearer " + token);
        _listener.Prefixes.Add(Endpoint.AbsoluteUri);
        try { _listener.Start(); }
        catch { _listener.Close(); throw; }
        var cancellation = _stop.Token;
        _ = Task.Run(() => ListenAsync(cancellation));
    }

    public void Dispose()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        _listener.Close();
    }

    private async Task ListenAsync(CancellationToken stop)
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                HttpListenerContext context = await _listener.GetContextAsync();
                if (!_clients.Wait(0))
                {
                    context.Response.StatusCode = 503;
                    context.Response.Close();
                    continue;
                }
                _ = ServeAsync(context, stop);
            }
        }
        catch (Exception) when (stop.IsCancellationRequested) { }
        catch (Exception error)
        {
            Dispose();
            _failed(error);
        }
    }

    private async Task ServeAsync(HttpListenerContext context, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var response = context.Response;
        try
        {
            response.Headers["Cache-Control"] = "no-store";
            var (status, body) = await HandleAsync(context.Request, timeout.Token);
            response.StatusCode = status;
            if (status == 401) response.Headers["WWW-Authenticate"] = "Bearer";
            if (status == 405) response.Headers["Allow"] = "POST";
            if (body is not null)
            {
                byte[] data = Encoding.UTF8.GetBytes(body.ToJsonString());
                response.ContentType = "application/json; charset=utf-8";
                response.ContentLength64 = data.Length;
                await response.OutputStream.WriteAsync(data, timeout.Token);
            }
            response.Close();
        }
        catch (Exception)
        {
            // A closed stream cancels a call. Do not log request bodies or headers.
            try { response.Abort(); } catch (ObjectDisposedException) { }
        }
        finally { _clients.Release(); }
    }

    private async Task<(int, JsonObject?)> HandleAsync(HttpListenerRequest request, CancellationToken ct)
    {
        if (request.RemoteEndPoint is not { } remote || !IPAddress.IsLoopback(remote.Address)
            || request.Headers["Host"] != Endpoint.Authority
            || (request.Headers["Origin"] is string origin && origin != Endpoint.GetLeftPart(UriPartial.Authority)))
            return (403, null);
        if (request.RawUrl != Endpoint.AbsolutePath) return (404, null);
        if (!CryptographicOperations.FixedTimeEquals(_authorization,
                Encoding.UTF8.GetBytes(request.Headers["Authorization"] ?? ""))) return (401, null);
        if (request.HttpMethod != "POST") return (405, null);
        if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/json",
                StringComparison.OrdinalIgnoreCase)) return (415, null);

        int length = request.ContentLength64 is >= 0 and <= MaxBody ? (int)request.ContentLength64 : MaxBody;
        var buffer = new byte[length + 1];
        int used = 0;
        int read;
        while ((read = await request.InputStream.ReadAsync(buffer.AsMemory(used), ct)) > 0)
        {
            used += read;
            if (used > MaxBody) return (413, null);
        }

        JsonNode? id = null;
        try
        {
            var rpc = JsonNode.Parse(buffer.AsSpan(0, used), documentOptions: new() { MaxDepth = 20 }) as JsonObject;
            if (rpc is null || Text(rpc["jsonrpc"]) != "2.0" || Text(rpc["method"]) is not string method
                || (rpc.ContainsKey("id") && rpc["id"]?.GetValueKind() is not (JsonValueKind.String or JsonValueKind.Number)))
                return (400, Error(null, -32600, "Invalid Request"));
            id = rpc["id"]?.DeepClone();
            if (rpc.ContainsKey("params") && rpc["params"] is not JsonObject)
                return (400, Error(id, -32602, "Invalid params"));
            var args = rpc["params"] as JsonObject ?? new();
            var meta = args["_meta"] as JsonObject;
            string? header = request.Headers["MCP-Protocol-Version"];
            string? version = Text(meta?["io.modelcontextprotocol/protocolVersion"]);
            if ((version ?? header) is string proposed && !Versions.Contains(proposed))
                return (400, Error(id, -32022, "Unsupported protocol version",
                    new() { ["supported"] = Supported(), ["requested"] = proposed }));
            bool modern = version == Modern || header == Modern;
            if (modern && (header != version || request.Headers["Mcp-Method"] != method
                || (method == "tools/call" && request.Headers["Mcp-Name"] != Text(args["name"]))))
                return (400, Error(id, -32020, "Header mismatch"));
            if (modern && (meta?["io.modelcontextprotocol/clientInfo"] is not JsonObject
                || meta["io.modelcontextprotocol/clientCapabilities"] is not JsonObject))
                return (400, Error(id, -32602, "Missing client metadata"));
            if (id is null)
                return method.StartsWith("notifications/", StringComparison.Ordinal)
                    ? (202, null) : (400, Error(null, -32600, "Missing request id"));

            JsonObject result;
            switch (method)
            {
                case "server/discover":
                    result = new() { ["supportedVersions"] = Supported(), ["capabilities"] = Capabilities() };
                    break;
                case "initialize":
                    string? requested = Text(args["protocolVersion"]);
                    result = new()
                    {
                        ["protocolVersion"] = requested is not null && requested != Modern && Versions.Contains(requested)
                            ? requested : Legacy,
                        ["capabilities"] = Capabilities(), ["serverInfo"] = Info(),
                    };
                    break;
                case "ping": result = new(); break;
                case "tools/list": result = new() { ["tools"] = LibraryMcpTools.Describe() }; break;
                case "tools/call":
                    if (Text(args["name"]) is not string name || (args.ContainsKey("arguments")
                        && args["arguments"] is not JsonObject))
                        return (modern ? 400 : 200, Error(id, -32602, "Invalid tool call"));
                    result = await _tools.CallAsync(name, args["arguments"] as JsonObject ?? new(), ct);
                    break;
                default: return (modern ? 404 : 200, Error(id, -32601, "Method not found"));
            }
            if (modern || method == "server/discover")
            {
                result["resultType"] = "complete";
                result["_meta"] = new JsonObject { ["io.modelcontextprotocol/serverInfo"] = Info() };
            }
            return (200, new() { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
        }
        catch (JsonException) { return (400, Error(null, -32700, "Parse error")); }
        catch (ArgumentException) { return (400, Error(id, -32602, "Invalid parameters")); }
        catch (OperationCanceledException) { return (503, null); }
        catch (Exception) { return (500, Error(id, -32603, "Internal error")); }
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static JsonArray Supported() => new(Versions.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
    private static JsonObject Info() => new() { ["name"] = "MusicLoom", ["version"] = "1.0" };
    private static JsonObject Capabilities() => new() { ["tools"] = new JsonObject() };
    private static JsonObject Error(JsonNode? id, int code, string message, JsonObject? data = null) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id,
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message, ["data"] = data } };
}
