using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace SerenaMcpProxy;

/// <summary>
/// MCP client to a Serena instance over streamable HTTP: initialize, tools/list, tools/call.
/// The answer comes either as application/json or as SSE (event: message + data: {...}); SSE is read
/// line by line and stops at the message with its own id, so it does not depend on how the server closes
/// the stream. The cancellation token comes from the proxy client (notifications/cancelled) and is passed
/// into HttpClient, so a cancelled call really stops.
/// </summary>
sealed class SerenaClient : IDisposable
{
    const int MaxAttempts = 3;

    readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(30) };
    readonly ILogger _log;
    readonly string _endpoint;
    string? _sessionId;
    int _nextId;

    public SerenaClient(int port, ILogger log)
    {
        _endpoint = $"http://127.0.0.1:{port}/mcp";
        _log = log;
    }

    public void Dispose() => _http.Dispose();

    // initialize runs when the instance starts and is shared by all calls: cancellation of one call does not touch it
    public async Task InitializeAsync()
    {
        var result = await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = NextId(),
            ["method"] = "initialize",
            ["params"] = new JsonObject
            {
                ["protocolVersion"] = "2025-06-18",
                ["capabilities"] = new JsonObject(),
                ["clientInfo"] = new JsonObject { ["name"] = "serena-mcp-proxy", ["version"] = ProxyInfo.Version },
            },
        }, CancellationToken.None);

        _log.LogInformation("serena initialize ok, serverInfo={ServerInfo} session={SessionId}",
            result?["serverInfo"]?.ToJsonString(), _sessionId);

        await SendNotificationAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
    }

    public async Task<JsonNode?> ListToolsAsync(CancellationToken token)
    {
        var result = await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = NextId(),
            ["method"] = "tools/list",
            ["params"] = new JsonObject(),
        }, token);

        return result?["tools"];
    }

    // arguments are cloned: a node inserted into a request already has a parent, and a retry on the same
    // node (a reconnect in WithReconnect) fails with "The node already has a parent"
    public async Task<JsonNode?> CallToolAsync(string name, JsonNode? arguments, CancellationToken token)
    {
        return await SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = NextId(),
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = name,
                ["arguments"] = arguments?.DeepClone() ?? new JsonObject(),
            },
        }, token);
    }

    // calls run in parallel, so ids are taken atomically: a repeated id would mean "the answer goes to the wrong call"
    int NextId() => Interlocked.Increment(ref _nextId);

    // A dropped connection and a timeout are transient: they are retried, otherwise the agent sees an error
    // for no reason. There are few attempts: when the instance is dead, a reconnect (SerenaPool.Evict) is
    // faster than waiting for retries - the client has its own call timeout. A cancelled call is not retried.
    async Task<JsonNode?> SendAsync(JsonObject request, CancellationToken token)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await SendOnceAsync(request, token);
            }
            catch (Exception exception) when (attempt < MaxAttempts && !token.IsCancellationRequested && IsTransient(exception))
            {
                _log.LogWarning("attempt {Attempt} failed ({Message}), retrying", attempt, exception.Message);
                await Task.Delay(200 * attempt, token);
            }
        }
    }

    static bool IsTransient(Exception exception) =>
        exception is HttpRequestException or IOException or TaskCanceledException;

    async Task<JsonNode?> SendOnceAsync(JsonObject request, CancellationToken token)
    {
        var id = request["id"]?.GetValue<int>() ?? 0;
        using var message = CreateRequest(request.ToJsonString());

        using var response = await _http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, token);

        if (_sessionId is null && response.Headers.TryGetValues("mcp-session-id", out var values))
        {
            _sessionId = values.FirstOrDefault();
        }

        var mediaType = response.Content.Headers.ContentType?.MediaType;
        var isEventStream = mediaType?.Contains("event-stream", StringComparison.OrdinalIgnoreCase) == true;

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = isEventStream
                ? await ReadEventStreamAsync(response, id, token)
                : await response.Content.ReadAsStringAsync(token);

            // The instance was restarted (for example, by `serena-mcp-proxy restart` from the CLI): our session
            // is foreign to it. This is not a call error but a reason to reconnect - see WithReconnect in Program.cs
            if (IsSessionLost(errorBody)) { throw new SessionLostException($"Serena session not found: {Trim(errorBody)}"); }

            throw new SerenaException($"Serena returned HTTP {(int)response.StatusCode}: {Trim(errorBody)}");
        }

        var payload = isEventStream
            ? await ReadEventStreamAsync(response, id, token)
            : await response.Content.ReadAsStringAsync(token);

        if (string.IsNullOrWhiteSpace(payload)) { throw new SerenaException("Serena returned an empty response"); }

        var node = JsonNode.Parse(payload);
        if (node?["error"] is { } error)
        {
            if (IsSessionLost(error.ToJsonString())) { throw new SessionLostException($"Serena session not found: {Trim(payload)}"); }

            throw new SerenaException($"Serena returned an error: {error.ToJsonString()}");
        }

        return node?["result"];
    }

    async Task SendNotificationAsync(JsonObject notification)
    {
        using var message = CreateRequest(notification.ToJsonString());
        using var response = await _http.SendAsync(message);

        if (!response.IsSuccessStatusCode)
        {
            throw new SerenaException($"Serena returned HTTP {(int)response.StatusCode} for {notification["method"]}");
        }
    }

    HttpRequestMessage CreateRequest(string json)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, _endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        message.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (_sessionId is not null) { message.Headers.TryAddWithoutValidation("mcp-session-id", _sessionId); }

        return message;
    }

    // SSE is read until the message with the required id; if the stream closes earlier, the last data seen is returned
    async Task<string> ReadEventStreamAsync(HttpResponseMessage response, int id, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var fallback = string.Empty;
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.Ordinal)) { continue; }

            var data = line[5..].Trim();
            if (data.Length == 0) { continue; }

            fallback = data;
            if (JsonNode.Parse(data)?["id"]?.GetValue<int>() == id) { return data; }
        }

        return fallback;
    }

    static string Trim(string value) => value.Length <= 400 ? value : value[..400] + "...";

    // Serena (FastMCP) answers this way when the instance was restarted and the client holds an old Mcp-Session-Id
    static bool IsSessionLost(string body) =>
        body.Contains("Session not found", StringComparison.OrdinalIgnoreCase)
        || body.Contains("Missing session ID", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The MCP session at the instance is gone: the instance was restarted (for example, by
/// `serena-mcp-proxy restart` from the CLI). Derives from <see cref="SerenaException"/> - when a reconnect
/// fails, the error still reaches the agent.
/// </summary>
sealed class SessionLostException : SerenaException
{
    public SessionLostException(string message) : base(message) { }
}
