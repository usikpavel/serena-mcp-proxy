using System.Text.Json.Nodes;

namespace SerenaMcpProxy;

/// <summary>
/// Registry of running calls for cancellation: the client sends notifications/cancelled with a request id
/// and the proxy cancels the matching CancellationToken (it goes into HttpClient, so the search in Serena
/// really stops). The key includes the session: in HTTP mode request ids of different clients collide
/// (each starts from 0), and only the own call may be cancelled.
/// </summary>
sealed class Cancellations
{
    readonly object _lock = new();
    readonly Dictionary<string, CancellationTokenSource> _running = new();

    public CancellationTokenSource Start(string sessionId, JsonNode? id)
    {
        var tokenSource = new CancellationTokenSource();
        lock (_lock) { _running[Key(sessionId, id)] = tokenSource; }
        return tokenSource;
    }

    public void Finish(string sessionId, JsonNode? id)
    {
        lock (_lock) { _running.Remove(Key(sessionId, id)); }
    }

    // false - no such call any more (it finished or the id belongs to another session)
    public bool Cancel(string sessionId, JsonNode? requestId)
    {
        CancellationTokenSource? tokenSource;
        lock (_lock) { _running.TryGetValue(Key(sessionId, requestId), out tokenSource); }
        if (tokenSource is null) { return false; }

        tokenSource.Cancel();
        return true;
    }

    static string Key(string sessionId, JsonNode? id) => $"{sessionId}|{id?.ToJsonString()}";
}
