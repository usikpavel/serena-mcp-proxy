using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using SerenaMcpProxy.Logging;

namespace SerenaMcpProxy;

/// <summary>
/// HTTP transport (streamable HTTP): the proxy is started once (a VS Code task) and serves every agent -
/// unlike stdio, where each client starts its own proxy copy with its own pool. A session
/// (Mcp-Session-Id) is only a namespace for request ids: the Serena instance pool is shared. There are no
/// requests to the client (roots/list) here: the default root is set by whoever starts the proxy, and a
/// concrete call specifies its root with the root argument.
/// </summary>
sealed class HttpTransport
{
    public delegate Task<JsonObject?> RouteRequest(string sessionId, string method, JsonNode? id, JsonNode? message, CancellationToken token);
    public delegate void RouteNotification(string sessionId, string method, JsonNode? message);

    readonly int _port;
    readonly string _version;
    readonly ILogger _log;
    readonly ILogger _accessLog;
    readonly Cancellations _cancellations;
    readonly RouteRequest _route;
    readonly RouteNotification _notification;

    readonly object _stateLock = new();
    readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    int _sessions;
    volatile bool _clientConnected;
    DateTimeOffset? _lastInitialize;
    string? _lastMethod;
    DateTimeOffset? _lastRequestAt;

    public HttpTransport(int port, string version, ILogger log, ILoggerFactory loggerFactory,
        Cancellations cancellations, RouteRequest route, RouteNotification notification)
    {
        _port = port;
        _version = version;
        _log = log;
        _accessLog = loggerFactory.CreateLogger(ProxyLogFactory.AccessCategory);
        _cancellations = cancellations;
        _route = route;
        _notification = notification;
    }

    /// <summary>The port listens already: the client arrival can be checked (self-nudge).</summary>
    public event Action? Listening;

    /// <summary>The client sent initialize: the start race is won, no reconnect is needed.</summary>
    public bool ClientInitialized => _clientConnected;

    public async Task RunAsync()
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{_port}/");
        listener.Prefixes.Add($"http://127.0.0.1:{_port}/");

        // The client keeps a connection without requests and pings once a minute. The system idle timeout of
        // HTTP.sys (120 s) can fire earlier than the ping after sleep or a long pause, and Comate survives such
        // a "drop" as badly as a lost start race. The maximum here is 65535 s - "infinity" is not accepted;
        // ten minutes cover the ping interval with a margin.
        listener.TimeoutManager.IdleConnection = TimeSpan.FromMinutes(10);

        try
        {
            listener.Start();
        }
        catch (HttpListenerException exception)
        {
            _log.LogWarning("port {Port} did not open ({Message}): close another window or pass --port", _port, exception.Message);
            return;
        }

        _log.LogInformation("http: listening on http://localhost:{Port}/mcp (diagnostics: http://localhost:{Port}/health)", _port, _port);
        _log.LogInformation("http: ready for agents (Comate, Continue, SourceCraft)");
        Listening?.Invoke();

        while (true)
        {
            var context = await listener.GetContextAsync();
            _ = Task.Run(() => HandleAsync(context));
        }
    }

    async Task HandleAsync(HttpListenerContext context)
    {
        var request = context.Request;
        var remote = request.RemoteEndPoint?.ToString() ?? "unknown";

        try
        {
            // /health - proxy state without calling Serena: the port and the client arrival are visible
            if (request.HttpMethod == "GET" && request.Url?.AbsolutePath == "/health")
            {
                await WriteHealthAsync(context, remote);
                return;
            }

            if (request.HttpMethod == "GET")
            {
                // GET is the SSE channel server -> client; the proxy has no such messages, so no channel is offered
                await WriteTextAsync(context, remote, 405, "GET /mcp is not supported: the proxy does not send requests to the client");
                return;
            }

            if (request.HttpMethod == "DELETE")
            {
                await WriteTextAsync(context, remote, 200, "session closed");
                return;
            }

            if (request.HttpMethod != "POST" || request.Url?.AbsolutePath != "/mcp")
            {
                await WriteTextAsync(context, remote, 404, "not found");
                return;
            }

            string body;
            using (var reader = new StreamReader(request.InputStream, Encoding.UTF8)) { body = await reader.ReadToEndAsync(); }
            if (string.IsNullOrWhiteSpace(body)) { await WriteTextAsync(context, remote, 400, "empty request body"); return; }

            JsonNode? message;
            try { message = JsonNode.Parse(body); }
            catch (JsonException) { await WriteTextAsync(context, remote, 400, "not JSON"); return; }

            if (message is not JsonObject json) { await WriteTextAsync(context, remote, 400, "batch requests are not supported"); return; }

            var method = json["method"]?.GetValue<string>();
            var id = json["id"];
            var sessionId = request.Headers["Mcp-Session-Id"] ?? string.Empty;

            if (method is null)
            {
                // A client response to a server request: the proxy sends none
                _log.LogInformation("<- (client response) {Body}", body);
                await WriteTextAsync(context, remote, 202, "accepted");
                return;
            }

            // initialize issues a session id: the client sends it in the header, so request ids of
            // different clients do not mix
            var newSession = method == "initialize" && sessionId.Length == 0;
            if (newSession) { sessionId = Guid.NewGuid().ToString("N"); }

            if (method == "initialize") { MarkInitialized(); }
            if (!method.StartsWith("notifications/", StringComparison.Ordinal)) { MarkRequest(method); }

            _log.LogInformation("<- [{SessionId}] {Method} {Body}", Session(sessionId), method, body);

            if (method.StartsWith("notifications/", StringComparison.Ordinal))
            {
                _notification(sessionId, method, json);
                await WriteTextAsync(context, remote, 202, "accepted");
                return;
            }

            var tokenSource = _cancellations.Start(sessionId, id);
            try
            {
                var response = await _route(sessionId, method, id, json, tokenSource.Token);
                if (response is null) { await WriteTextAsync(context, remote, 202, "cancelled"); return; }

                await WriteJsonAsync(context, remote, response, newSession ? sessionId : null);
            }
            finally { _cancellations.Finish(sessionId, id); }
        }
        catch (Exception exception)
        {
            _log.LogWarning("http: {Message}", exception.Message);
            try { await WriteTextAsync(context, remote, 500, exception.Message); }
            catch (Exception) { /* the response may have been sent - the client is gone */ }
        }
    }

    // The client arrived: initialize was received; the session counter shows how many times the client
    // connected since the proxy start
    void MarkInitialized()
    {
        lock (_stateLock)
        {
            _sessions++;
            _clientConnected = true;
            _lastInitialize = DateTimeOffset.UtcNow;
        }
    }

    void MarkRequest(string method)
    {
        lock (_stateLock)
        {
            _lastMethod = method;
            _lastRequestAt = DateTimeOffset.UtcNow;
        }
    }

    /// <summary>Proxy state: the port is alive, the client arrived, which Serena instances are running.</summary>
    async Task WriteHealthAsync(HttpListenerContext context, string remote)
    {
        bool connected;
        int sessions;
        DateTimeOffset? lastInitialize;
        string? lastMethod;
        DateTimeOffset? lastRequestAt;

        lock (_stateLock)
        {
            connected = _clientConnected;
            sessions = _sessions;
            lastInitialize = _lastInitialize;
            lastMethod = _lastMethod;
            lastRequestAt = _lastRequestAt;
        }

        var instances = new JsonArray();
        try
        {
            foreach (var instance in InstanceManager.Scan(_log))
            {
                instances.Add(new JsonObject
                {
                    ["port"] = instance.Port,
                    ["pid"] = instance.Pid,
                    ["root"] = instance.Root,
                    ["memoryMB"] = instance.MemoryMB,
                    ["listens"] = instance.Listens,
                });
            }
        }
        catch (Exception exception)
        {
            _log.LogWarning("health: instance list not received ({Message})", exception.Message);
        }

        var payload = new JsonObject
        {
            ["status"] = "ok",
            ["pid"] = Environment.ProcessId,
            ["startedAt"] = _startedAt.ToString("O"),
            ["uptimeSeconds"] = Math.Round((DateTimeOffset.UtcNow - _startedAt).TotalSeconds, 1),
            ["version"] = _version,
            ["client"] = new JsonObject
            {
                ["connected"] = connected,
                ["sessions"] = sessions,
                ["lastInitialize"] = lastInitialize?.ToString("O"),
            },
            ["lastRequest"] = lastMethod is null
                ? null
                : new JsonObject { ["method"] = lastMethod, ["at"] = lastRequestAt?.ToString("O") },
            ["instances"] = instances,
        };

        await WriteJsonAsync(context, remote, payload, null);
    }

    /// <summary>Status reason for the access line - uvicorn style.</summary>
    static string Reason(int status) => status switch
    {
        200 => "OK",
        202 => "Accepted",
        400 => "Bad Request",
        404 => "Not Found",
        405 => "Method Not Allowed",
        500 => "Internal Server Error",
        _ => string.Empty,
    };

    // Session label in the log: the same on request and result lines
    internal static string Session(string sessionId) => sessionId.Length == 0 ? "no-session" : sessionId[..8];

    async Task WriteJsonAsync(HttpListenerContext context, string remote, JsonObject payload, string? sessionId)
    {
        var bytes = Encoding.UTF8.GetBytes(payload.ToJsonString());
        var response = context.Response;
        response.StatusCode = 200;
        response.ContentType = "application/json";
        response.ContentLength64 = bytes.Length;
        if (sessionId is not null) { response.Headers["Mcp-Session-Id"] = sessionId; }

        await response.OutputStream.WriteAsync(bytes);
        response.Close();

        _accessLog.LogInformation("{Remote} - \"{Method} {Path} HTTP/1.1\" {Status} {Reason}",
            remote, context.Request.HttpMethod, context.Request.Url?.AbsolutePath ?? "/", 200, Reason(200));
    }

    async Task WriteTextAsync(HttpListenerContext context, string remote, int statusCode, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var response = context.Response;
        response.StatusCode = statusCode;
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength64 = bytes.Length;

        await response.OutputStream.WriteAsync(bytes);
        response.Close();

        _accessLog.LogInformation("{Remote} - \"{Method} {Path} HTTP/1.1\" {Status} {Reason}",
            remote, context.Request.HttpMethod, context.Request.Url?.AbsolutePath ?? "/", statusCode, Reason(statusCode));
    }
}
