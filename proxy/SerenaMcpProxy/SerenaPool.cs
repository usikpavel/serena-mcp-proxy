using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace SerenaMcpProxy;

/// <summary>
/// Pool of Serena instances: the key is a normalized path, the value is a client to an already started
/// (or starting) server. Path to instance, not "session to path": one instance is reused by every call
/// and every client (in HTTP mode there is one entry point), and different trees do not interfere.
/// The pool remembers which instances it started itself, so that only its own are stopped on exit.
/// </summary>
sealed class SerenaPool
{
    readonly object _lock = new();
    readonly Dictionary<string, SerenaClient> _clients = new();
    readonly Dictionary<string, Task<SerenaClient>> _pending = new();
    readonly Dictionary<string, string> _roots = new();     // key -> source path (for stop on exit)
    readonly HashSet<string> _started = new();              // keys of instances started by the proxy
    readonly ILogger _log;

    public SerenaPool(ILogger log) => _log = log;

    public static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).ToLowerInvariant();

    /// <summary>Instance readiness for a root: already in the pool, still starting, or never requested.</summary>
    public enum Readiness
    {
        Absent,
        Starting,
        Ready,
    }

    public Readiness GetReadiness(string root)
    {
        var key = Normalize(root);

        lock (_lock)
        {
            if (_clients.ContainsKey(key)) { return Readiness.Ready; }
            if (_pending.ContainsKey(key)) { return Readiness.Starting; }
            return Readiness.Absent;
        }
    }

    public Task<SerenaClient> GetAsync(string root)
    {
        var key = Normalize(root);

        lock (_lock)
        {
            if (_clients.TryGetValue(key, out var existing)) { return Task.FromResult(existing); }
            if (_pending.TryGetValue(key, out var pending)) { return pending; }

            _roots[key] = root;
            var started = CreateAsync(root, key);
            _pending[key] = started;
            return started;
        }
    }

    // Warm-up: the instance is started in advance so that the first call does not wait for a cold index
    public void WarmUp(string root)
    {
        _ = GetAsync(root).ContinueWith(
            finished =>
            {
                if (finished.IsFaulted)
                {
                    _log.LogWarning("warm-up {Root}: failed - {Message}", root, finished.Exception?.GetBaseException().Message);
                }
                else
                {
                    _log.LogInformation("warm-up {Root}: ready", root);
                }
            },
            TaskScheduler.Default);
    }

    // The instance does not answer (stopped, crashed) - the client is evicted and the next call starts it again
    public void Evict(string root)
    {
        var key = Normalize(root);
        SerenaClient? evicted = null;

        lock (_lock)
        {
            if (_clients.Remove(key, out var client)) { evicted = client; }
        }

        evicted?.Dispose();
    }

    /// <summary>
    /// Stops the instances the proxy started itself (instances found alive are left alone: someone else
    /// started them). Called on graceful exit; on a hard kill the job object does the work.
    /// </summary>
    public void StopOwnInstances()
    {
        List<string> roots;
        lock (_lock)
        {
            roots = _started.Where(key => _roots.ContainsKey(key)).Select(key => _roots[key]).ToList();
            _started.Clear();
        }

        if (roots.Count == 0) { return; }

        _log.LogInformation("stopping own instances ({Count}): {Roots}", roots.Count, string.Join("; ", roots));
        foreach (var root in roots)
        {
            try { InstanceManager.Stop(root, _log); }
            catch (Exception exception) { _log.LogWarning("stop {Root}: {Message}", root, exception.Message); }
        }
    }

    async Task<SerenaClient> CreateAsync(string root, string key)
    {
        try
        {
            var stopwatch = Stopwatch.StartNew();

            // Starting an instance is a blocking call (it launches the server and waits for readiness up to
            // four minutes), so it is moved off the calling thread: otherwise the first call hangs inside
            // GetAsync and never reaches the readiness timeout, which looks like "the proxy is stuck" on a cold start
            var instance = await Task.Run(() => InstanceManager.Ensure(root, _log, killOnParentExit: true));

            var client = new SerenaClient(instance.Port, _log);
            await client.InitializeAsync();

            lock (_lock)
            {
                _clients[key] = client;
                _pending.Remove(key);
                if (instance.StartedByProxy) { _started.Add(key); }
            }

            _log.LogInformation("instance {Root}: port={Port}, in {ElapsedMilliseconds} ms",
                root, instance.Port, stopwatch.ElapsedMilliseconds);
            return client;
        }
        catch
        {
            lock (_lock) { _pending.Remove(key); }
            throw;
        }
    }
}
