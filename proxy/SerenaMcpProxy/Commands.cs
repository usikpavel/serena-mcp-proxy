using System.CommandLine;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SerenaMcpProxy.Logging;

namespace SerenaMcpProxy;

/// <summary>
/// Commands over Serena instances and their registration in System.CommandLine.
/// Instance logic lives in <see cref="InstanceManager"/> (process scan, free port, launch, readiness,
/// process tree kill). On top of that: `restart` (an instance started before the tree was built holds a
/// broken project model and returns a flood of false CS0246) and `prune` (removes paths of removed
/// worktrees from `~/.serena/serena_config.yml`).
/// </summary>
static class Commands
{
    /// <summary>
    /// Registers subcommands: argument parsing, help (`--help`), errors and exit codes are handled by
    /// System.CommandLine.
    /// </summary>
    public static void AddSubcommands(RootCommand root)
    {
        var status = new Command("status", "Live instances: port, pid, memory, whether the port is held, root.");
        var statusJson = new Option<bool>("--json") { Description = "Print JSON (for tools)." };
        status.Options.Add(statusJson);
        status.SetAction(parse => RunCli(log => PrintStatus(log, parse.GetValue(statusJson))));
        root.Subcommands.Add(status);

        var ensureRoot = new Argument<string>("root") { Description = "Directory to start an instance for." };
        var ensure = new Command("ensure", "Start an instance for a root (warm-up); prints the port.");
        ensure.Arguments.Add(ensureRoot);
        ensure.SetAction(parseResult => RunCli(log => Ensure(log, parseResult.GetValue(ensureRoot)!)));
        root.Subcommands.Add(ensure);

        // `stop` has an optional root: without it, `--all` works
        var stopRoot = new Argument<string>("root")
        {
            Description = "Directory whose instance is stopped.",
            DefaultValueFactory = _ => string.Empty,
        };
        var stopAll = new Option<bool>("--all")
        {
            Description = "Stop every live instance on the machine (before restarting the IDE).",
        };
        var stop = new Command("stop", "Stop the instance of a root.");
        stop.Arguments.Add(stopRoot);
        stop.Options.Add(stopAll);
        stop.SetAction(parseResult => RunCli(log => parseResult.GetValue(stopAll)
            ? StopAll(log)
            : Stop(log, parseResult.GetValue(stopRoot)!)));
        root.Subcommands.Add(stop);

        var restartRoot = new Argument<string>("root") { Description = "Directory whose instance is restarted." };
        var restart = new Command("restart", "Stop and start again - reloads the project model.");
        restart.Arguments.Add(restartRoot);
        restart.SetAction(parseResult => RunCli(log => Restart(log, parseResult.GetValue(restartRoot)!)));
        root.Subcommands.Add(restart);

        var dryRun = new Option<bool>("--dry-run") { Description = "Only show what would be removed." };
        var pruneConfig = new Option<string?>("--config")
        {
            Description = "Serena config (default: ~/.serena/serena_config.yml).",
        };
        var prune = new Command("prune", "Remove paths that do not exist on disk from the Serena config.");
        prune.Options.Add(dryRun);
        prune.Options.Add(pruneConfig);
        prune.SetAction(parseResult => RunCli(log => Prune(
            log, parseResult.GetValue(dryRun), parseResult.GetValue(pruneConfig))));
        root.Subcommands.Add(prune);

        // `nudge` - reconnect Comate after a lost start race: the client makes one attempt before the VS Code
        // task creates the proxy process, and does not retry
        var nudgeConfig = new Option<string?>("--config")
        {
            Description = "Client MCP config (default: <current directory>\\.comate\\mcp.json).",
        };
        var nudgePort = new Option<int>("--port")
        {
            Description = "Proxy port the client must reconnect to (default: 9181).",
            DefaultValueFactory = _ => 9181,
        };
        var nudge = new Command("nudge", "Force Comate to reconnect: toggle the url in the config and back.");
        nudge.Options.Add(nudgeConfig);
        nudge.Options.Add(nudgePort);
        nudge.SetAction(parseResult => RunCli(log => ComateNudge.Run(
            parseResult.GetValue(nudgeConfig), parseResult.GetValue(nudgePort), log)));
        root.Subcommands.Add(nudge);

        // `help` - the familiar command from README; prints the same help as `--help`
        var help = new Command("help", "This help.");
        help.SetAction(_ => root.Parse(["--help"]).Invoke());
        root.Subcommands.Add(help);
    }

    /// <summary>CLI command wrapper: a separate log file in the per-user state, exit code from the action.</summary>
    static int RunCli(Func<ILogger, int> action)
    {
        ConsoleOutput.Utf8();

        using var loggerFactory = ProxyLogFactory.Create(StatePaths.CliLog, console: false);

        try
        {
            return action(loggerFactory.CreateLogger("serena-mcp-proxy-cli"));
        }
        catch (SerenaException error)
        {
            Console.Error.WriteLine($"ERROR: {error.Message}");
            return 1;
        }
    }

    /// <summary>Live instances: port, pid, memory, whether the port is held, root.</summary>
    static int PrintStatus(ILogger log, bool json)
    {
        var instances = InstanceManager.Scan(log);

        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(
                instances
                    .OrderBy(instance => instance.Port)
                    .Select(instance => new StatusInstanceDto(
                        instance.Port, instance.Pid, instance.MemoryMB, instance.Listens, instance.Root)),
                JsonOptions));
            return 0;
        }

        if (instances.Count == 0) { Console.WriteLine("no serena servers"); return 0; }

        Console.WriteLine();
        Console.WriteLine("{0,-6} {1,-6} {2,-4} {3,-7} {4,-6} {5}", "Port", "Pid", "MB", "Listen", "State", "Project");
        Console.WriteLine("{0,-6} {1,-6} {2,-4} {3,-7} {4,-6} {5}", "----", "---", "--", "------", "-----", "-------");

        foreach (var instance in instances.OrderBy(instance => instance.Port))
        {
            Console.WriteLine("{0,-6} {1,-6} {2,-4} {3,-7} {4,-6} {5}",
                instance.Port,
                instance.Pid,
                instance.MemoryMB,
                instance.Listens ? "yes" : "no",
                instance.Listens ? "ok" : "dup",
                instance.Root);
        }

        var duplicates = instances.Count(instance => !instance.Listens);
        if (duplicates > 0)
        {
            Console.WriteLine($"NOTE {duplicates} process(es) do not hold their port (state=dup): `stop \"<path>\"` cleans them up");
        }

        return 0;
    }

    static int Ensure(ILogger log, string root)
    {
        var started = InstanceManager.Ensure(RequireRoot(root, "ensure"), log, killOnParentExit: false);
        Console.WriteLine(started.StartedByProxy
            ? $"OK start port={started.Port} project={root}"
            : $"OK reuse port={started.Port} project={root}");
        return 0;
    }

    static int Stop(ILogger log, string root)
    {
        InstanceManager.Stop(RequireRoot(root, "stop"), log);
        Console.WriteLine($"OK stop project={root}");
        return 0;
    }

    /// <summary>Stop every live instance - before restarting the IDE or removing several worktrees.</summary>
    static int StopAll(ILogger log)
    {
        var instances = InstanceManager.Scan(log);
        if (instances.Count == 0) { Console.WriteLine("OK nothing to stop: no live instances"); return 0; }

        foreach (var instance in instances) { InstanceManager.Stop(instance.Root, log); }
        Console.WriteLine($"OK stop --all: stopped {instances.Count}");
        return 0;
    }

    /// <summary>
    /// Stop and start again - the instance reloads the project model. Needed after a tree build:
    /// an instance started before the build holds a broken model and returns a flood of false CS0246.
    /// </summary>
    static int Restart(ILogger log, string root)
    {
        var target = RequireRoot(root, "restart");
        InstanceManager.Stop(target, log);
        var started = InstanceManager.Ensure(target, log, killOnParentExit: false);
        Console.WriteLine($"OK restart port={started.Port} project={root}");
        return 0;
    }

    /// <summary>
    /// Remove paths that do not exist on disk from the Serena config (traces of removed worktrees) and stop
    /// their instances when they are still alive. `--config` substitutes the user file, so a test never
    /// touches the author's config. Parsing and editing are done by <see cref="SerenaConfig"/>.
    /// </summary>
    static int Prune(ILogger log, bool dryRun, string? configPath)
    {
        var path = string.IsNullOrWhiteSpace(configPath) ? SerenaConfig.DefaultPath : configPath;
        if (!File.Exists(path))
        {
            Console.WriteLine($"OK nothing to remove: {path} not found");
            return 0;
        }

        var (text, hasBom) = SerenaConfig.Read(path);
        var entries = SerenaConfig.Entries(text);
        var dead = entries.Where(entry => !Directory.Exists(entry.Root)).ToList();
        if (dead.Count == 0) { Console.WriteLine($"OK nothing to remove: every path in {path} exists on disk"); return 0; }

        var liveByRoot = InstanceManager.Scan(log)
            .GroupBy(instance => instance.Root, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        foreach (var entry in dead)
        {
            if (!liveByRoot.TryGetValue(entry.Root, out var instance))
            {
                Console.WriteLine($"{(dryRun ? "would remove" : "removing")}: {entry.Root}");
                continue;
            }

            if (dryRun)
            {
                Console.WriteLine($"would remove and stop (port={instance.Port} pid={instance.Pid}): {entry.Root}");
                continue;
            }

            InstanceManager.Stop(entry.Root, log);
            Console.WriteLine($"removing and stopping (port={instance.Port} pid={instance.Pid}): {entry.Root}");
        }

        if (dryRun) { Console.WriteLine("--dry-run: file not touched"); return 0; }

        var updated = SerenaConfig.Without(text, dead);
        SerenaConfig.AssertEntries(updated, entries.Where(entry => !dead.Contains(entry)).Select(entry => entry.Root));
        SerenaConfig.Write(path, updated, hasBom);
        Console.WriteLine($"OK prune: removed {dead.Count} entries, file {path}");
        return 0;
    }

    /// <summary>The path is passed as is: a live server's `--project` string is compared with it.</summary>
    static string RequireRoot(string? root, string command) =>
        string.IsNullOrWhiteSpace(root)
            ? throw new SerenaException($"command `{command}` requires a directory: serena-mcp-proxy {command} \"<path>\"")
            : root.Trim();

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// A `status --json` line: the field names are a contract for tooling. Changing them is a breaking change.
    /// </summary>
    sealed record StatusInstanceDto(
        [property: JsonPropertyName("port")] int Port,
        [property: JsonPropertyName("pid")] int Pid,
        [property: JsonPropertyName("memoryMb")] int MemoryMb,
        [property: JsonPropertyName("listens")] bool Listens,
        [property: JsonPropertyName("root")] string Root);
}
