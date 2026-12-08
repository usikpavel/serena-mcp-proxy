using System.Diagnostics;
using System.Management;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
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

    /// <summary>Command-line marker of the backend server: this is how live instances are found.</summary>
    const string Marker = "serve --transport streamable-http";

    static readonly Regex PortPattern = new(@"--port\s+(\d+)", RegexOptions.Compiled);
    static readonly Regex ProjectPattern = new(@"--project\s+(?:""([^""]+)""|(\S+))", RegexOptions.Compiled);

    /// <summary>Instance port and whether the proxy started it (rather than found it alive).</summary>
    public readonly record struct Started(int Port, bool StartedByProxy);

    /// <summary>Port table of the machine: who listens and which ports are in use.</summary>
    readonly record struct PortTable(Dictionary<int, HashSet<int>> ListenByPid, HashSet<int> ListenPorts, HashSet<int> UsedPorts);

    /// <summary>Instance log directory: per-user state, not the package directory.</summary>
    public static string LogDir => StatePaths.Instances;

    public static IReadOnlyList<LiveInstance> Scan(ILogger log)
    {
        var ports = ReadPortTable(log);

        var candidates = new List<(int Pid, int ParentPid, string CommandLine)>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                $"SELECT ProcessId, ParentProcessId, CommandLine FROM Win32_Process WHERE CommandLine LIKE '%{Marker}%'");

            foreach (var item in searcher.Get().Cast<ManagementBaseObject>())
            {
                var commandLine = item["CommandLine"] as string;
                if (string.IsNullOrEmpty(commandLine)) { continue; }

                candidates.Add((
                    Convert.ToInt32(item["ProcessId"]),
                    Convert.ToInt32(item["ParentProcessId"]),
                    commandLine));
            }
        }
        catch (ManagementException error)
        {
            log.LogInformation("process scan failed: {Message}", error.Message);
            return [];
        }

        // Parent processes are dropped, otherwise one server could enter the table several times
        var parentIds = candidates.Select(candidate => candidate.ParentPid).ToHashSet();

        var instances = new List<LiveInstance>();
        foreach (var (pid, _, commandLine) in candidates)
        {
            if (parentIds.Contains(pid)) { continue; }

            var portMatch = PortPattern.Match(commandLine);
            var projectMatch = ProjectPattern.Match(commandLine);
            if (!portMatch.Success || !projectMatch.Success) { continue; }

            var project = projectMatch.Groups[1].Success ? projectMatch.Groups[1].Value : projectMatch.Groups[2].Value;
            var port = int.Parse(portMatch.Groups[1].Value);
            var listens = ports.ListenByPid.TryGetValue(pid, out var own) && own.Contains(port);

            instances.Add(new LiveInstance(port, pid, project, MemoryMB(pid), listens));
        }

        return instances;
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

        var port = FreePort(ReadPortTable(log).UsedPorts);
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

        var pid = WaitReady(process, exe, port, errLog);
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
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(StopTimeoutMs);
            log.LogInformation("kill pid={Pid} tree", pid);
        }
        catch (ArgumentException)
        {
            // Already gone - the goal is reached.
        }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or NotSupportedException or InvalidOperationException)
        {
            log.LogWarning("kill pid={Pid} failed ({Message})", pid, error.Message);
        }
    }

    /// <summary>The launch command and environment variables for an instance.</summary>
    static (string Exe, string Arguments, Dictionary<string, string> Environment) LaunchCommand(string root, int port)
    {
        var exe = BackendLocator.Exe;
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var scope = ResolveSolution(root);
        if (scope is not null) { environment["SERENA_CSHARP_SOLUTIONS"] = scope; }

        return (exe, $"serve --transport streamable-http --port {port} --project \"{root}\"", environment);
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

    static PortTable ReadPortTable(ILogger? log)
    {
        var listenByPid = new Dictionary<int, HashSet<int>>();
        var listenPorts = new HashSet<int>();
        var usedPorts = new HashSet<int>();

        try
        {
            using var searcher = new ManagementObjectSearcher(
                "root\\StandardCimv2", "SELECT LocalPort, OwningProcess, State FROM MSFT_NetTCPConnection");

            foreach (var item in searcher.Get().Cast<ManagementBaseObject>())
            {
                var port = Convert.ToInt32(item["LocalPort"]);
                var owner = Convert.ToInt32(item["OwningProcess"]);
                var state = Convert.ToInt32(item["State"]);

                usedPorts.Add(port);

                // State 2 = Listen
                if (state == 2)
                {
                    listenPorts.Add(port);
                    if (!listenByPid.TryGetValue(owner, out var own)) { listenByPid[owner] = own = []; }
                    own.Add(port);
                }
            }

            return new PortTable(listenByPid, listenPorts, usedPorts);
        }
        catch (ManagementException error)
        {
            log?.LogInformation("MSFT_NetTCPConnection is unavailable ({Message}) - using the listener list without owners", error.Message);
        }

        // Fallback: the list of listening ports without process owners
        foreach (var listener in IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners())
        {
            listenPorts.Add(listener.Port);
            usedPorts.Add(listener.Port);
        }

        return new PortTable(listenByPid, listenPorts, usedPorts);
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

    static bool SamePath(string left, string right) =>
        string.Equals(Normalize(left), Normalize(right), StringComparison.OrdinalIgnoreCase);

    static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
}
