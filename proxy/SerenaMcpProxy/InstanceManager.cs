using System.Diagnostics;
using System.Net.NetworkInformation;
using Microsoft.Extensions.Logging;

namespace SerenaMcpProxy;

/// <summary>A live Serena instance: port, pid, root, memory and whether the process holds its port.</summary>
readonly record struct LiveInstance(int Port, int Pid, string Root, int MemoryMB, bool Listens);

/// <summary>
/// Serena instances: process scan, free port, launch, readiness wait, process tree kill.
/// Both the MCP server and the CLI commands use this one implementation.
/// </summary>
static class InstanceManager
{
    static int firstPort = 9182;

    /// <summary>Set the first port of the instance pool with `--first-port`; otherwise 9182.</summary>
    public static void UseFirstPort(int? port)
    {
        if (port is > 0) { firstPort = port.Value; }
    }

    static string? solution;

    /// <summary>
    /// C# solution scope passed to every instance as SERENA_CSHARP_SOLUTIONS. A relative path is resolved
    /// against the instance root, so one proxy can serve several worktrees of the same repository; an
    /// absolute path is used as is; several paths are separated by ';'.
    /// </summary>
    public static void UseSolution(string? value) =>
        solution = string.IsNullOrWhiteSpace(value) ? null : value;

    const int EnsureTimeoutMs = 240_000;
    const int StopTimeoutMs = 30_000;
    const int PollIntervalMs = 150;

    /// <summary>Instance port and whether the proxy started it (rather than found it alive).</summary>
    public readonly record struct Started(int Port, bool StartedByProxy);

    /// <summary>Instance log directory: per-user state, not the package directory.</summary>
    public static string LogDir => StatePaths.Instances;

    public static IReadOnlyList<LiveInstance> Scan(ILogger log)
    {
        var listeners = ListenPorts();
        return InstanceStore.Read(log)
            .Select(record => new LiveInstance(
                record.Port, record.Pid, record.Root, MemoryMB(record.Pid), listeners.Contains(record.Port)))
            .ToList();
    }

    public static Started Ensure(string root, ILogger log, bool killOnParentExit = false)
    {
        var fullRoot = Path.GetFullPath(root);
        var instances = Scan(log);

        var live = instances.FirstOrDefault(instance => SamePath(instance.Root, fullRoot) && instance.Listens);
        if (live.Pid != 0)
        {
            log.LogInformation("reuse port={Port} pid={Pid} root={Root}", live.Port, live.Pid, fullRoot);
            return new Started(live.Port, false);
        }

        foreach (var duplicate in instances.Where(instance => SamePath(instance.Root, fullRoot) && !instance.Listens))
        {
            log.LogInformation("WARN duplicate pid={Pid} port={Port} does not hold the port", duplicate.Pid, duplicate.Port);
        }

        var port = FreePort(UsedPorts());
        var (exe, arguments, environment) = LaunchCommand(fullRoot, port);
        var (outLog, errLog) = LogPaths(port);
        Directory.CreateDirectory(LogDir);

        log.LogInformation("RUN {Exe} {Arguments}", exe, arguments);
        if (environment.TryGetValue("SERENA_CSHARP_SOLUTIONS", out var scope))
        {
            log.LogInformation("solution scope: {Scope}", scope);
        }

        // StartDetached gives the instance its own session; standard handles write the logs without a shell.
        // KillOnParentExit is set only for instances the server owns: a CLI `ensure` instance must survive the CLI.
        using var outHandle = File.OpenHandle(outLog, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        using var errHandle = File.OpenHandle(errLog, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);

        var startInfo = new ProcessStartInfo
        {
            FileName = exe,
            Arguments = arguments,
            WorkingDirectory = fullRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            StartDetached = true,
            KillOnParentExit = killOnParentExit,
            StandardOutputHandle = outHandle,
            StandardErrorHandle = errHandle,
        };
        foreach (var (key, value) in environment) { startInfo.Environment[key] = value; }

        using var process = Process.Start(startInfo) ?? throw new SerenaException($"failed to start {exe}");

        var startedAt = process.StartTime.ToUniversalTime().Ticks;
        InstanceStore.Add(new InstanceStore.Record(fullRoot, port, process.Id, startedAt), log);

        int pid;
        try
        {
            pid = WaitReady(process, exe, port, errLog);
        }
        catch
        {
            KillByPid(process.Id, log);
            throw;
        }
        log.LogInformation("start port={Port} pid={Pid} root={Root}", port, pid, fullRoot);
        return new Started(port, true);
    }

    public static void Stop(string root, ILogger log)
    {
        var fullRoot = Path.GetFullPath(root);

        foreach (var instance in Scan(log).Where(instance => SamePath(instance.Root, fullRoot)))
        {
            KillTree(instance.Pid, log);
            log.LogInformation("STOP pid={Pid} port={Port} root={Root}", instance.Pid, instance.Port, instance.Root);
        }
    }

    /// <summary>Kill an instance by pid: needed by `prune` - the root directory is gone while the process lives.</summary>
    public static void KillByPid(int pid, ILogger log)
    {
        var gone = false;
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(StopTimeoutMs);
            gone = true;
            log.LogInformation("kill pid={Pid} tree", pid);
        }
        catch (ArgumentException)
        {
            // Already gone - the goal is reached.
            gone = true;
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or NotSupportedException or InvalidOperationException)
        {
            log.LogWarning("kill pid={Pid} failed ({Message})", pid, error.Message);
        }

        if (gone) { InstanceStore.Remove(pid); }
    }

    /// <summary>The launch command and environment variables for an instance.</summary>
    static (string Exe, string Arguments, Dictionary<string, string> Environment) LaunchCommand(string root, int port)
    {
        var (fileName, prefix, _) = BackendLocator.Launch;
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var scope = ResolveSolution(root);
        if (scope is not null) { environment["SERENA_CSHARP_SOLUTIONS"] = scope; }

        var arguments = string.IsNullOrEmpty(prefix)
            ? $"serve --transport streamable-http --port {port} --project \"{root}\""
            : $"{prefix} serve --transport streamable-http --port {port} --project \"{root}\"";
        return (fileName, arguments, environment);
    }

    // A relative solution path belongs to the instance root: one proxy can serve several worktrees
    static string? ResolveSolution(string root)
    {
        if (solution is null) { return null; }

        var paths = solution
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => Path.GetFullPath(Path.IsPathRooted(part) ? part : Path.Combine(root, part)))
            .ToList();

        foreach (var path in paths.Where(path => !File.Exists(path)))
        {
            throw new SerenaException(
                $"solution not found: {path} (--solution resolves relative paths against the instance root)");
        }

        return string.Join(';', paths);
    }

    static int WaitReady(Process process, string exe, int port, string errLog)
    {
        var deadline = Environment.TickCount64 + EnsureTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Thread.Sleep(PollIntervalMs);

            if (process.HasExited)
            {
                var exitTail = File.Exists(errLog) ? string.Join(" | ", File.ReadLines(errLog).TakeLast(3)) : "log is empty";
                throw new SerenaException($"server {exe} exited with code {process.ExitCode}: {exitTail}");
            }

            // A light check: the listener list comes from kernel tables.
            if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(endpoint => endpoint.Port == port))
            {
                return process.Id;
            }
        }

        var tail = File.Exists(errLog) ? string.Join(" | ", File.ReadLines(errLog).TakeLast(3)) : "log is empty";
        throw new SerenaException($"server {exe} did not open port {port} within {EnsureTimeoutMs / 1000} s: {tail}");
    }

    static void KillTree(int pid, ILogger log) => KillByPid(pid, log);

    static HashSet<int> ListenPorts() => IPGlobalProperties.GetIPGlobalProperties()
        .GetActiveTcpListeners().Select(endpoint => endpoint.Port).ToHashSet();

    static HashSet<int> UsedPorts()
    {
        var used = ListenPorts();
        try
        {
            foreach (var connection in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections())
            {
                used.Add(connection.LocalEndPoint.Port);
            }
        }
        catch (NetworkInformationException)
        {
            // The listener list is enough on platforms that do not expose connections.
        }

        return used;
    }

    static int FreePort(HashSet<int> usedPorts)
    {
        var candidate = firstPort;
        while (usedPorts.Contains(candidate)) { candidate++; }
        return candidate;
    }

    static (string Out, string Err) LogPaths(int port) =>
        (Path.Combine(LogDir, $"serena-{port}.out.log"), Path.Combine(LogDir, $"serena-{port}.err.log"));

    static int MemoryMB(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return (int)Math.Round(process.WorkingSet64 / (1024.0 * 1024.0));
        }
        catch (ArgumentException)
        {
            return 0;
        }
    }

    static bool SamePath(string left, string right) => InstanceStore.SameRoot(left, right);
}
