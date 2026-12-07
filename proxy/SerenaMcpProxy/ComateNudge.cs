using System.Net.NetworkInformation;
using System.Text;
using Microsoft.Extensions.Logging;

namespace SerenaMcpProxy;

/// <summary>
/// Reconnecting the Comate client to the proxy after a lost start race: the client connects once when the
/// window starts, while the proxy starts later, and the client does not retry. Verified on client 4.14.1:
/// a reconnect is caused only by a change in the parsed content of the server entry - switching `url`
/// between `localhost` and `127.0.0.1`; touching the file or editing elsewhere does not work. So the url
/// is toggled and back: the file ends up byte-for-byte identical. Two entry points: the `nudge` command
/// (waits for the port, a manual tool) and self-nudge from the HTTP transport.
/// </summary>
static class ComateNudge
{
    const int WaitTimeoutMs = 90_000;
    const int PollIntervalMs = 300;
    const int SettleAfterListenMs = 1_000;
    const int RestoreDelayMs = 3_000;

    static readonly object PendingGate = new();
    static (string Path, string Text, bool HasBom)? _pending;

    static ComateNudge()
    {
        // The proxy can be killed inside the three-second window: restore the file, otherwise the config
        // keeps 127.0.0.1
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RestorePending();
    }

    /// <summary>`nudge` command: wait for the proxy port, then toggle the client config.</summary>
    public static int Run(string? configPath, int port, ILogger log)
    {
        var path = Path.GetFullPath(configPath
            ?? Path.Combine(Environment.CurrentDirectory, ".comate", "mcp.json"));

        if (!WaitListening(port))
        {
            log.LogWarning("nudge: port {Port} did not open within {Seconds} s - config not touched", port, WaitTimeoutMs / 1000);
            Console.WriteLine($"WARN nudge: port {port} did not open within {WaitTimeoutMs / 1000} s");
            return 1;
        }

        // The port is open: the client has already made its only attempt and gave up
        Thread.Sleep(SettleAfterListenMs);

        return ToggleOnce(path, port, log, console: true) == Outcome.NoFile ? 1 : 0;
    }

    /// <summary>Self-nudge: the port listens already, the config comes from the window root (`--root`).</summary>
    public static void RunSelf(string root, int port, ILogger log) =>
        ToggleOnce(Path.Combine(root, ".comate", "mcp.json"), port, log, console: false);

    /// <summary>Toggles `url` in the config, waits for the client reconnect and restores the file.</summary>
    static Outcome ToggleOnce(string path, int port, ILogger log, bool console)
    {
        if (!File.Exists(path))
        {
            log.LogInformation("nudge: file {Path} not found - skipped", path);
            if (console) { Console.WriteLine($"WARN nudge: file {path} not found"); }
            return Outcome.NoFile;
        }

        var (text, hasBom) = Read(path);
        var changed = Toggle(text, port);
        if (changed is null)
        {
            log.LogInformation("nudge: {Path} has neither localhost:{Port} nor 127.0.0.1:{Port} - skipped", path, port, port);
            if (console) { Console.WriteLine($"OK nudge: nothing to change in {path}"); }
            return Outcome.Nothing;
        }

        lock (PendingGate) { _pending = (path, text, hasBom); }
        try
        {
            Write(path, changed, hasBom);
            log.LogInformation("nudge: {Path} changed - waiting for the Comate reconnect", path);

            // Restore the file: the second connect goes to the live proxy
            Thread.Sleep(RestoreDelayMs);
        }
        finally { RestorePending(); }

        log.LogInformation("nudge: {Path} restored", path);
        if (console) { Console.WriteLine($"OK nudge: {path} - url was changed for {RestoreDelayMs / 1000} s, the client reconnects"); }
        return Outcome.Toggled;
    }

    static void RestorePending()
    {
        (string Path, string Text, bool HasBom)? pending;
        lock (PendingGate) { pending = _pending; _pending = null; }
        if (pending is null) { return; }

        try { Write(pending.Value.Path, pending.Value.Text, pending.Value.HasBom); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) { /* restored next time */ }
    }

    // The proxy starts in parallel with this command: wait for its port instead of sleeping a fixed time
    static bool WaitListening(int port)
    {
        var deadline = Environment.TickCount64 + WaitTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (Listens(port)) { return true; }
            Thread.Sleep(PollIntervalMs);
        }

        return Listens(port);
    }

    static bool Listens(int port) =>
        IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners()
            .Any(endpoint => endpoint.Port == port);

    /// <summary>Toggles the known `url` fragment; no variant found - nothing to change (null).</summary>
    static string? Toggle(string text, int port)
    {
        var localhost = $"localhost:{port}";
        var loopback = $"127.0.0.1:{port}";

        if (text.Contains(localhost, StringComparison.Ordinal)) { return text.Replace(localhost, loopback, StringComparison.Ordinal); }
        if (text.Contains(loopback, StringComparison.Ordinal)) { return text.Replace(loopback, localhost, StringComparison.Ordinal); }

        return null;
    }

    // The file is edited as bytes: its BOM and line endings must stay the same
    static (string Text, bool HasBom) Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var hasBom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

        return (Encoding.UTF8.GetString(bytes, hasBom ? 3 : 0, bytes.Length - (hasBom ? 3 : 0)), hasBom);
    }

    static void Write(string path, string text, bool hasBom)
    {
        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);

        if (hasBom) { stream.Write([0xEF, 0xBB, 0xBF]); }
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    enum Outcome
    {
        NoFile,
        Nothing,
        Toggled,
    }
}
