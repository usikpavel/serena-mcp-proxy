using System.Text.Json;
using System.Text.Json.Nodes;
using System.CommandLine;
using System.CommandLine.Help;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

using SerenaMcpProxy;
using SerenaMcpProxy.Logging;

// Windows and Linux are supported. macOS is not: .NET 11 KillOnParentExit has no macOS implementation.
[assembly: System.Runtime.Versioning.SupportedOSPlatform("windows")]
[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

// MCP proxy to Serena: one entry point for every directory.
//
// Two transports:
//   stdio - the client (Comate) starts its own proxy copy; the session root comes from roots/list,
//           because stdin/stdout is a shared channel with the client;
//   http  - a VS Code task starts the proxy, and every agent connects to one process; the default root
//           is set by the launcher (--root or SERENA_PROXY_DEFAULT_ROOT), a concrete call specifies its
//           root with the root argument. Asking the client for roots (roots/list) is impossible here:
//           a POST has no back channel; that needs an SSE stream server -> client.
//
// Requests are processed in parallel (request = Task), the transport sends the answer. Only JSON-RPC
// goes to stdout; everything else goes to the log.

const string HealthToolName = "serena_health";   // a proxy tool, not a Serena one
const int ClientRequestIdBase = 900_000;   // own ids for requests to the client (roots/list)
const int RootsTimeoutMs = 3_000;          // Comate answers roots/list in milliseconds; wait a little
const int ReadyTimeoutMs = 4_000;          // how long to wait for instance readiness before saying "retry"
const int SelfNudgeWaitMs = 3_000;         // how long to wait for the client initialize after start before switching url

// --- arguments and commands (System.CommandLine): parsing, help and error messages come from the library ---
var transportOption = new Option<string>("--transport")
{
    Description = "MCP transport: stdio (default) or http.",
    DefaultValueFactory = _ => "stdio",
    Recursive = true,
};
var portOption = new Option<int>("--port")
{
    Description = "HTTP transport port (default: 9181).",
    DefaultValueFactory = _ => 9181,
    Recursive = true,
};
var firstPortOption = new Option<int?>("--first-port")
{
    Description = "First port of the Serena instance pool (default: 9182).",
    Recursive = true,
};
var rootOption = new Option<string?>("--root")
{
    Description = "Default directory (otherwise SERENA_PROXY_DEFAULT_ROOT, otherwise the current directory).",
    Recursive = true,
};
var backendOption = new Option<string?>("--backend-exe")
{
    Description = "Backend executable or DLL (default: backend/serena.dll next to the proxy, started with dotnet; for a development build, a local Serena build).",
    Recursive = true,
};
var solutionOption = new Option<string?>("--solution")
{
    Description = "C# solution scope passed to Serena as SERENA_CSHARP_SOLUTIONS; a relative path is resolved against each instance root.",
    Recursive = true,
};
var selfNudgeOption = new Option<string>("--self-nudge")
{
    Description = "Switch the url in .comate/mcp.json when the client did not arrive after start: on (default) or off.",
    DefaultValueFactory = _ => "on",
    Recursive = true,
};

var rootCommand = new RootCommand("serena-mcp-proxy - MCP proxy to Serena: an MCP server (stdio or http) or commands over instances.");
rootCommand.Options.Add(transportOption);
rootCommand.Options.Add(portOption);
rootCommand.Options.Add(firstPortOption);
rootCommand.Options.Add(rootOption);
rootCommand.Options.Add(backendOption);
rootCommand.Options.Add(solutionOption);
rootCommand.Options.Add(selfNudgeOption);
Commands.AddSubcommands(rootCommand);

// Without an action a command with subcommands requires a subcommand ("Required command was not provided"),
// while the server starts by itself: an empty action is enough - the work goes on below, in the top-level flow
rootCommand.SetAction(_ => 0);

if (OperatingSystem.IsMacOS())
{
    Console.Error.WriteLine("serena-mcp-proxy: macOS is not supported: KillOnParentExit has no macOS implementation.");
    return 1;
}

var parseResult = rootCommand.Parse(Environment.GetCommandLineArgs()[1..]);

// Recursive options apply to CLI subcommands too: set them before a subcommand action runs.
BackendLocator.Use(parseResult.GetValue(backendOption));
InstanceManager.UseSolution(parseResult.GetValue(solutionOption));
InstanceManager.UseFirstPort(parseResult.GetValue(firstPortOption));

// A subcommand, `--help`/`--version` or a parse error: the library prints it and returns the exit code.
// Help and version are actions, not parse errors: without this check the root command would silently start
// the server instead of printing the help.
if (parseResult.Errors.Count > 0
    || parseResult.CommandResult.Command is not RootCommand
    || parseResult.Action is HelpAction
    || parseResult.Action?.GetType().Name == "VersionOptionAction")
{
    return parseResult.Invoke();
}

string transport = parseResult.GetValue(transportOption) ?? "stdio";
int port = parseResult.GetValue(portOption);
bool selfNudge = !string.Equals(parseResult.GetValue(selfNudgeOption), "off", StringComparison.OrdinalIgnoreCase);
string? rootArgument = parseResult.GetValue(rootOption);

var logPath = Environment.GetEnvironmentVariable("SERENA_PROXY_LOG") ?? StatePaths.ProxyLog;
using var loggerFactory = ProxyLogFactory.Create(logPath, console: transport == "http");
var log = loggerFactory.CreateLogger("serena-mcp-proxy");

var defaultRoot = rootArgument
    ?? Environment.GetEnvironmentVariable("SERENA_PROXY_DEFAULT_ROOT")
    ?? Environment.CurrentDirectory;

log.LogInformation("=== start pid={ProcessId} transport={Transport} port={Port} cwd={Cwd} defaultRoot={DefaultRoot} log={LogPath}",
    Environment.ProcessId, transport, port, Environment.CurrentDirectory, defaultRoot, logPath);
log.LogInformation("backend: {Backend}, instance logs: {LogDir}", BackendLocator.Description, StatePaths.Instances);

var pool = new SerenaPool(log);

var writeLock = new object();                                                   // answers are written from several tasks
var cancellations = new Cancellations();                                        // running calls for notifications/cancelled
var clientRequests = new Dictionary<int, TaskCompletionSource<JsonNode?>>();     // our requests to the client: id -> wait
var incoming = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
var rootsGate = new SemaphoreSlim(1, 1);                                         // roots/list is asked once at a time
var nextClientRequestId = ClientRequestIdBase;
var toolsGate = new object();                                                   // singleton tools/list from Serena
JsonArray? toolsSnapshot = null;
string? sessionRoot = null;
var rootsStale = true;

// --- answers to the client ---

void Send(JsonObject message)
{
    lock (writeLock)
    {
        Console.Out.WriteLine(message.ToJsonString());
        Console.Out.Flush();
    }
}

static JsonObject? Ok(JsonNode? id, JsonNode? result) => id is null
    ? null
    : new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };

static JsonObject? Fail(JsonNode? id, int code, string message) => id is null
    ? null
    : new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

static JsonObject ToolError(string text) => new()
{
    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
    ["isError"] = true,
};

static string NotReadyText(string root) => $"serena-mcp-proxy: the instance for {root} is still starting - retry the call";

// The agent gets instructions from the proxy itself: what this is, where calls go, and how to work in another directory
string ProxyInstructions() =>
    "This is a proxy to Serena: tool names and parameters are the same, and every tool works as usual.\n\n"
    + $"The default root ({defaultRoot}) is never substituted. The root argument is required in every tools/call: "
    + "pass root=\"D:\\path\\to\\tree\" and the proxy starts or finds a Serena instance for it. "
    + "Without root the proxy returns an error and does not run the call.\n\n"
    + "Do not start Serena directly and do not put its address into configs: this proxy is the only entry point. "
    + "The first call in a new directory may answer \"the instance is still starting - retry the call\": wait "
    + "and retry; the instance starts in the background (cold start up to ~30 s).";

// --- session root (stdio only) ---

// The client is asked for its roots: the answer comes to the shared queue, and it is awaited by id
// without reading stdin directly
async Task<string?> AskRootsAsync()
{
    var id = Interlocked.Increment(ref nextClientRequestId);
    var waiting = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);

    lock (clientRequests) { clientRequests[id] = waiting; }

    Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = "roots/list", ["params"] = new JsonObject() });
    log.LogInformation("-> roots/list (id={Id})", id);

    var answered = await Task.WhenAny(waiting.Task, Task.Delay(RootsTimeoutMs));

    lock (clientRequests) { clientRequests.Remove(id); }
    if (answered != waiting.Task)
    {
        log.LogInformation("roots/list: no answer within {RootsTimeoutMs} s", RootsTimeoutMs / 1000);
        return null;
    }

    var message = await waiting.Task;
    if (message?["result"]?["roots"] is not JsonArray roots || roots.Count == 0) { return null; }

    foreach (var root in roots) { log.LogInformation("root: {Uri}", root?["uri"]); }
    if (roots.Count > 1)
    {
        log.LogInformation("roots/list has {Count} roots; the session root is the first one, the rest are available through root in a call", roots.Count);
    }

    return ToPath(roots[0]?["uri"]?.GetValue<string>());
}

static string? ToPath(string? uri)
{
    if (string.IsNullOrWhiteSpace(uri)) { return null; }

    try
    {
        var path = Uri.UnescapeDataString(new Uri(uri).LocalPath);

        // Comate sends file:///d%3A/... (the colon is encoded), and LocalPath gives "/d:/..." - drop the
        // leading slash before the drive letter, otherwise the path is not recognized as a directory
        if (OperatingSystem.IsWindows() && path.Length > 2 && path[0] == '/' && path[2] == ':') { path = path[1..]; }

        return path;
    }
    catch (UriFormatException) { return null; }
}

// Session root: first ask the client; if it gave nothing, take the fallback from the config. Asked once:
// parallel calls wait on the semaphore instead of sending their own roots/list. The instance is warmed up
// here too - while the agent thinks, Serena has time to start
async Task<string> EnsureSessionRootAsync()
{
    await rootsGate.WaitAsync();
    try
    {
        if (sessionRoot is not null && !rootsStale) { return sessionRoot; }

        var fromRoots = await AskRootsAsync();
        rootsStale = false;

        var root = fromRoots ?? sessionRoot ?? defaultRoot;
        if (fromRoots is null) { log.LogInformation("roots/list is empty - using root {Root}", root); }
        else { log.LogInformation("session root={Root}", root); }

        sessionRoot = root;
        pool.WarmUp(root);
        return root;
    }
    finally { rootsGate.Release(); }
}

// --- instances ---

// Wait for instance readiness for a limited time: a cold Serena start (process start + initialization) is
// longer than the client request timeout, so instead of hanging until cancellation answer a clear error -
// the agent retries the call and gets the already started instance. The start itself is not abandoned
async Task<SerenaClient> GetReadyAsync(string root, int timeoutMs = ReadyTimeoutMs)
{
    var started = pool.GetAsync(root);
    if (await Task.WhenAny(started, Task.Delay(timeoutMs)) != started)
    {
        log.LogInformation("instance {Root} is still starting (waited {Timeout} ms) - answering \"retry the call\"", root, timeoutMs);
        _ = started.ContinueWith(
            finished =>
            {
                if (finished.IsFaulted) { log.LogWarning("instance {Root} did not start: {Message}", root, finished.Exception?.GetBaseException().Message); }
            },
            TaskScheduler.Default);

        throw new NotReadyException(root);
    }

    return await started;
}

// The instance may have died (stopped or crashed) or have been restarted from the CLI: in both cases the
// client is dropped and the operation is tried once more on a freshly started instance. In the second case
// the instance is alive, but the session the proxy held died with the old process - Serena answers it with
// `Session not found` (see SessionLostException). Serena errors themselves (SerenaException) are not retried.
async Task<JsonNode?> WithReconnect(string root, SerenaClient client, Func<SerenaClient, Task<JsonNode?>> operation, CancellationToken token)
{
    try
    {
        return await operation(client);
    }
    catch (Exception exception) when (IsReconnectable(exception) && !token.IsCancellationRequested)
    {
        log.LogWarning(exception is SessionLostException
            ? "session of instance {Root} is lost - reconnecting"
            : "instance {Root} did not answer ({Message}) - reconnecting", root, exception.Message);
        pool.Evict(root);
        return await operation(await GetReadyAsync(root));
    }
}

static bool IsReconnectable(Exception exception) =>
    exception is HttpRequestException or IOException or TaskCanceledException or SessionLostException;

// --- tools/list ---

// One snapshot for the proxy lifetime: the list does not depend on the root and changes only with Serena.
// It is filled by the first successful Serena answer and then served from memory (author decision 01.11.2026).
JsonArray? SnapshotTools()
{
    lock (toolsGate) { return toolsSnapshot?.DeepClone() as JsonArray; }
}

void SetToolsSnapshot(JsonNode? tools)
{
    if (tools is not JsonArray array) { return; }

    lock (toolsGate) { toolsSnapshot ??= array.DeepClone() as JsonArray; }
}

// --- tools ---

// Every tool schema gets a required root: the call goes to the right tree by it (clients share one entry
// point, so the root comes in the call; without root the proxy refuses)
static JsonNode WithRootArgument(JsonNode? tools)
{
    if (tools is not JsonArray array) { return new JsonArray(); }

    foreach (var tool in array)
    {
        if (tool?["inputSchema"] is not JsonObject schema) { continue; }

        if (schema["properties"] is not JsonObject properties)
        {
            properties = new JsonObject();
            schema["properties"] = properties;
        }

        properties["root"] = new JsonObject
        {
            ["type"] = "string",
            ["description"] = "Directory to run the call in (project or worktree root, not a file path). "
                + "Required in every call: without root the proxy returns an error and does not run the call.",
        };
    }

    return array;
}

// A proxy tool: instance readiness for a directory. The client decides server availability by tools/list,
// so "alive, but the instance is still starting" is reported by a separate tool instead of an error of the
// base request (author decision 01.11.2026).
static JsonNode WithProxyTools(JsonNode? tools)
{
    var array = tools as JsonArray ?? new JsonArray();

    array.Add(new JsonObject
    {
        ["name"] = "serena_health",
        ["description"] = "Proxy state and Serena instance readiness for a directory: the proxy is alive, "
            + "and the instance is ready or still starting. Call it when another tool answered \"retry the call\".",
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["root"] = new JsonObject
                {
                    ["type"] = "string",
                    ["description"] = "Directory (for example, a worktree). Required: without root the proxy returns an error.",
                },
            },
        },
    });

    return array;
}

// An argument path belongs to another tree: silently working in the wrong directory is not allowed.
// Returns a note for the agent (appended to the tool answer); every foreign path is written to the log
string? WarnIfForeignPath(string toolName, JsonObject? arguments, string root)
{
    if (arguments is null) { return null; }

    var sessionKey = SerenaPool.Normalize(root);
    var foreign = new List<string>();
    foreach (var value in arguments.Where(pair => IsPathArgument(pair.Key)).SelectMany(pair => EnumerateStrings(pair.Value)))
    {
        if (!LooksLikePathValue(value) || !LooksLikeAbsolutePath(value)) { continue; }

        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (SerenaPool.Normalize(value).StartsWith(sessionKey, comparison)) { continue; }
        }
        catch (ArgumentException) { continue; }
        catch (NotSupportedException) { continue; }

        foreign.Add(value);
    }

    if (foreign.Count == 0) { return null; }

    log.LogWarning("{ToolName}: argument paths outside the call root: {Values} (root {Root})", toolName, string.Join(", ", foreign), root);
    return $"serena-mcp-proxy: an argument path belongs to another tree ({string.Join(", ", foreign)}), while the call root is {root}. "
        + "Pass root with the required directory in the call.";
}

static IEnumerable<string> EnumerateStrings(JsonNode? node)
{
    switch (node)
    {
        case JsonObject jsonObject:
            foreach (var pair in jsonObject)
            {
                foreach (var nested in EnumerateStrings(pair.Value)) { yield return nested; }
            }
            break;

        case JsonArray jsonArray:
            foreach (var item in jsonArray)
            {
                foreach (var nested in EnumerateStrings(item)) { yield return nested; }
            }
            break;

        case JsonValue jsonValue when jsonValue.TryGetValue(out string? text) && text is not null:
            yield return text;
            break;
    }
}

// Only path arguments are checked: free text (needle, repl, content) is not - a string like "/* ... */"
// starts with "/" and would be taken for a path
static bool IsPathArgument(string name) =>
    name is "relative_path" or "path" or "solution_path" or "solution_paths" or "project" or "cwd";

// The value looks like a path: one line, no wildcards, within the path length limit
static bool LooksLikePathValue(string value) =>
    value.Length is > 2 and <= 260
    && !value.Contains('\n') && !value.Contains('\r')
    && !value.Contains('*') && !value.Contains('?');

static bool LooksLikeAbsolutePath(string value) =>
    Path.IsPathFullyQualified(value)
    || (!OperatingSystem.IsWindows() && value.StartsWith('/'));

// A string value of a node, or null when the node is not a string: this checks call argument integrity
static string? AsString(JsonNode? node) =>
    node is JsonValue value && value.TryGetValue(out string? text) ? text : null;

// A node as text for an argument error message
static string NodeText(JsonNode? node) =>
    node is null ? "none" : Truncate(node.ToJsonString(), 120);

static string Truncate(string value, int max) =>
    value.Length <= max ? value : value[..max] + "...";

// The text of the first text block of a tool result (the others are service blocks)
static string? FirstText(JsonNode? result)
{
    if (result?["content"] is not JsonArray content) { return null; }

    foreach (var item in content)
    {
        if (item is JsonObject block && block["text"] is JsonValue value && value.TryGetValue(out string? text)) { return text; }
    }

    return null;
}

// The note is appended as a second text block of the answer: the agent reads the content of the tool result
static void AppendWarning(JsonNode response, string warning)
{
    if (response is not JsonObject result) { return; }

    if (result["content"] is not JsonArray content)
    {
        content = new JsonArray();
        result["content"] = content;
    }

    content.Add(new JsonObject { ["type"] = "text", ["text"] = warning });
}

// The log must show how every call ended: previously answers were not written at all, and "who refused"
// (the client or Serena) was analyzed by manually comparing logs
void LogToolCall(string sessionId, JsonNode? id, JsonNode? message, JsonObject response)
{
    var toolName = AsString(message?["params"]?["name"]) ?? "(name missing)";
    var result = response["result"];
    var isError = result?["isError"]?.GetValue<bool>() ?? false;
    var text = FirstText(result) ?? "(no text)";

    // An argument or request refusal is a broken call, visible in the task console; a data search or replace
    // refusal ("Text not found in ...") is normal and INFO is enough
    var level = isError && IsRequestError(text) ? LogLevel.Error : LogLevel.Information;
    log.Log(level, "[{SessionId}] tools/call {ToolName} id={Id} -> isError={IsError}: {Text}",
        HttpTransport.Session(sessionId), toolName, id?.ToJsonString() ?? "none", isError, Truncate(text, 200));
}

// Canonical names of known client typos: the dictionary holds only pairs seen in logs
static string? CanonicalArgumentName(string name) => name switch
{
    "pattern" => "substring_pattern",
    "file" => "relative_path",
    "context_lines_leading" => "context_lines_before",
    "context_lines_trailing" => "context_lines_after",
    _ => null,
};

// A refusal about arguments or the request: required and unknown parameters, proxy errors, a path outside
// the root. A data search or replace refusal is not here - it is a normal tool answer
static bool IsRequestError(string text) =>
    text.StartsWith("serena-mcp-proxy:", StringComparison.Ordinal)
    || text.Contains("Required parameter '", StringComparison.Ordinal)
    || text.Contains("unknown parameter", StringComparison.OrdinalIgnoreCase)
    || text.Contains("Invalid argument", StringComparison.OrdinalIgnoreCase)
    || text.Contains("must be >=", StringComparison.Ordinal)
    || text.Contains("resolves outside the project root", StringComparison.Ordinal);

// --- request handling ---

// tools/list - the base request by which the client decides the server is alive. The list is taken only from
// Serena: the proxy has no timeout of its own - the first request waits for the instance start as long as the
// client waits, then answers are served from memory (author decision 01.11.2026).
async Task<JsonObject?> HandleListToolsAsync(JsonNode? id, Func<Task<string>> sessionRoot, CancellationToken token)
{
    var snapshot = SnapshotTools();
    if (snapshot is not null)
    {
        return Ok(id, new JsonObject { ["tools"] = WithProxyTools(WithRootArgument(snapshot)) });
    }

    var root = await sessionRoot();
    var client = await pool.GetAsync(root);

    var tools = await WithReconnect(root, client, c => c.ListToolsAsync(token), token);

    SetToolsSnapshot(tools);
    log.LogInformation("tools/list: received from Serena ({Count} tools)", (tools as JsonArray)?.Count ?? 0);

    return Ok(id, new JsonObject { ["tools"] = WithProxyTools(WithRootArgument(tools?.DeepClone())) });
}

// The serena_health answer: JSON in one text block - the agent reads the state without parsing logs
JsonObject HealthResult(string root)
{
    var readiness = pool.GetReadiness(root);
    var instance = InstanceManager.Scan(log).FirstOrDefault(candidate =>
        string.Equals(SerenaPool.Normalize(candidate.Root), SerenaPool.Normalize(root),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));

    var proxyInfo = new JsonObject
    {
        ["pid"] = Environment.ProcessId,
        ["version"] = ProxyInfo.Version,
        ["transport"] = transport,
    };
    if (transport == "http") { proxyInfo["port"] = port; }

    var payload = new JsonObject
    {
        ["proxy"] = proxyInfo,
        ["root"] = root,
        ["state"] = readiness switch
        {
            SerenaPool.Readiness.Ready => "ready",
            SerenaPool.Readiness.Starting => "starting",
            _ => "absent",
        },
        ["instance"] = instance.Pid == 0
            ? null
            : new JsonObject
            {
                ["port"] = instance.Port,
                ["pid"] = instance.Pid,
                ["memoryMB"] = instance.MemoryMB,
                ["listens"] = instance.Listens,
            },
    };

    return new JsonObject
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = payload.ToJsonString() }),
    };
}

async Task<JsonObject?> HandleCallToolAsync(string sessionId, JsonNode? id, JsonNode? message, CancellationToken token)
{
    var parameters = message?["params"];

    // name, arguments and root come from the client: a wrong type is a clear proxy error, not "Required
    // parameter is missing" from Serena or -32603 with an exception text
    if (AsString(parameters?["name"]) is not { Length: > 0 } toolName)
    {
        return Ok(id, ToolError($"serena-mcp-proxy: the tools/call request has no tool name (name={NodeText(parameters?["name"])})"));
    }

    var argumentsNode = parameters?["arguments"];
    if (argumentsNode is not null && argumentsNode is not JsonObject)
    {
        return Ok(id, ToolError(
            $"serena-mcp-proxy: arguments of the {toolName} call came as {NodeText(argumentsNode)}, not a JSON object - the call was not sent. "
            + "arguments must be a JSON object: escape a quote inside a string with a backslash, "
            + "and the backslash itself with two; otherwise the client rejects the call before the proxy."));
    }

    var arguments = argumentsNode?.DeepClone() as JsonObject;

    var rootNode = arguments?["root"];
    if (rootNode is not null && AsString(rootNode) is null)
    {
        return Ok(id, ToolError($"serena-mcp-proxy: the root argument must be a string, got {NodeText(rootNode)}"));
    }

    var requestedRoot = AsString(rootNode);
    arguments?.Remove("root");

    // Foreign dictionary names: the model takes them from other tools, while Serena answers "Required
    // parameter ... is missing" or silently loses the argument. They are renamed, and the agent is told
    var renames = new List<string>();
    foreach (var alias in arguments?.Select(pair => pair.Key).ToList() ?? [])
    {
        if (arguments is null || CanonicalArgumentName(alias) is not { } canonical) { continue; }

        var value = arguments[alias];
        arguments.Remove(alias);

        if (arguments.ContainsKey(canonical))
        {
            renames.Add($"{alias} dropped: {canonical} is already set");
            continue;
        }

        arguments[canonical] = value;
        renames.Add($"{alias} -> {canonical}");
    }

    string? renameWarning = null;
    if (renames.Count > 0)
    {
        string renamesText = string.Join("; ", renames);
        log.LogWarning("[{SessionId}] tools/call {ToolName} id={Id}: arguments renamed: {Renames}",
            HttpTransport.Session(sessionId), toolName, id?.ToJsonString() ?? "none", renamesText);
        renameWarning = $"serena-mcp-proxy: call arguments were renamed ({renamesText}). Pass canonical names.";
    }

    if (string.IsNullOrWhiteSpace(requestedRoot))
    {
        log.LogWarning("[{SessionId}] tools/call {ToolName} id={Id}: root not passed - call rejected",
            HttpTransport.Session(sessionId), toolName, id?.ToJsonString() ?? "none");

        return Ok(id, ToolError(
            "serena-mcp-proxy: the root argument is required but was not passed. "
            + "Pass root=\"D:\\path\\to\\directory\" (a project or worktree root, not a file path) "
            + "in every tool call. Without root the proxy does not run calls; "
            + $"the default root ({defaultRoot}) is not substituted."));
    }

    var root = requestedRoot;
    var warning = WarnIfForeignPath(toolName, arguments, root);

    // The root is always logged: without root the call is rejected already, and with root the log shows where it went
    log.LogInformation("[{SessionId}] tools/call {ToolName} id={Id}: root {Root}",
        HttpTransport.Session(sessionId), toolName, id?.ToJsonString() ?? "none", root);

    // serena_health is a proxy tool: it answers always, even while the instance is still starting
    if (toolName == HealthToolName) { return Ok(id, HealthResult(root)); }

    var client = await GetReadyAsync(root);
    var result = await WithReconnect(root, client, c => c.CallToolAsync(toolName, arguments, token), token);

    if (result is null)
    {
        return Ok(id, ToolError($"serena-mcp-proxy: tool {toolName} returned an empty result"));
    }

    var response = result.DeepClone();
    if (warning is not null) { AppendWarning(response, warning); }
    if (renameWarning is not null) { AppendWarning(response, renameWarning); }

    return Ok(id, response);
}

// Request routing: shared by both transports. null - no answer is sent (the call was cancelled)
async Task<JsonObject?> RouteAsync(string sessionId, string method, JsonNode? id, JsonNode? message, Func<Task<string>> sessionRoot, CancellationToken token)
{
    JsonObject? response;
    try
    {
        switch (method)
        {
            case "initialize":
                response = Ok(id, new JsonObject
                {
                    ["protocolVersion"] = message?["params"]?["protocolVersion"]?.GetValue<string>() ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "serena-mcp-proxy",
                        ["title"] = "Serena MCP (proxy)",
                        ["version"] = ProxyInfo.Version,
                    },
                    ["instructions"] = ProxyInstructions(),
                });
                break;

            case "ping":
                response = Ok(id, new JsonObject());
                break;

            case "tools/list":
                response = await HandleListToolsAsync(id, sessionRoot, token);
                break;

            case "tools/call":
                response = await HandleCallToolAsync(sessionId, id, message, token);
                break;

            default:
                log.LogInformation("unknown method: {Method}", method);
                response = Fail(id, -32601, $"method not found: {method}");
                break;
        }
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested)
    {
        // No answer to a cancelled call - Serena does the same
        log.LogInformation("[{SessionId}] {Method}: call cancelled - no answer sent", sessionId, method);
        return null;
    }
    catch (NotReadyException exception)
    {
        log.LogWarning("[{SessionId}] {Method}: {Message}", sessionId, method, exception.Message);
        response = method == "tools/call"
            ? Ok(id, ToolError(NotReadyText(exception.Root)))
            : Fail(id, -32000, NotReadyText(exception.Root));
    }
    catch (SerenaException exception)
    {
        log.LogWarning("[{SessionId}] {Method}: {Message}", sessionId, method, exception.Message);
        response = method == "tools/call"
            ? Ok(id, ToolError($"serena-mcp-proxy: {exception.Message}"))
            : Fail(id, -32000, exception.Message);
    }
    catch (Exception exception)
    {
        log.LogWarning("[{SessionId}] {Method}: {Exception}", sessionId, method, exception);
        response = Fail(id, -32603, exception.Message);
    }

    // The log shows how a tool call ended: name, id, session, isError and the beginning of the text
    if (method == "tools/call" && response is not null) { LogToolCall(sessionId, id, message, response); }

    return response;
}

void RouteNotification(string sessionId, string method, JsonNode? message)
{
    switch (method)
    {
        case "notifications/initialized":
            break;

        case "notifications/cancelled":
            var requestId = message?["params"]?["requestId"];
            if (cancellations.Cancel(sessionId, requestId)) { log.LogInformation("[{SessionId}] call cancelled id={ToJsonString}", sessionId, requestId?.ToJsonString()); }
            else { log.LogInformation("[{SessionId}] cancellation: call id={ToJsonString} is not running", sessionId, requestId?.ToJsonString()); }
            break;

        case "notifications/roots/list_changed":
            if (transport == "stdio")
            {
                // Roots were set or changed: re-read them and warm up the instance in advance
                rootsStale = true;
                log.LogInformation("roots changed - re-reading and warming up the instance");
                _ = Task.Run(async () =>
                {
                    try { await EnsureSessionRootAsync(); }
                    catch (Exception exception) { log.LogWarning("warm-up on list_changed: {Message}", exception.Message); }
                });
            }
            else
            {
                // Roots cannot be re-asked (a POST has no back channel) - the root was set at start
                log.LogInformation("roots changed, but in http mode the default root is set by the proxy launcher");
            }
            break;

        default:
            log.LogInformation("unhandled notification: {Method}", method);
            break;
    }
}

// --- stdio transport ---

void StartStdioRequest(string method, JsonNode? id, JsonNode? message)
{
    var tokenSource = cancellations.Start(string.Empty, id);

    _ = Task.Run(async () =>
    {
        try
        {
            var response = await RouteAsync(string.Empty, method, id, message, EnsureSessionRootAsync, tokenSource.Token);
            if (response is not null) { Send(response); }
        }
        finally { cancellations.Finish(string.Empty, id); }
    });
}

async Task RunStdioAsync()
{
    var reader = Task.Run(async () =>
    {
        try
        {
            // The client may send a UTF-8 stream with a BOM (PS 5.1 with [Console]::OutputEncoding = UTF8):
            // for JSON this is garbage at the start of the line - strip it, otherwise the line becomes
            // "<- (not JSON)" and the call is lost
            while (await Console.In.ReadLineAsync() is { } line) { incoming.Writer.TryWrite(line.TrimStart('\uFEFF')); }
        }
        catch (Exception exception) { log.LogWarning("reading stdin: {Message}", exception.Message); }
        finally { incoming.Writer.TryComplete(); }
    });

    await foreach (var line in incoming.Reader.ReadAllAsync())
    {
        if (string.IsNullOrWhiteSpace(line)) { continue; }

        JsonNode? message;
        try { message = JsonNode.Parse(line); }
        catch (JsonException) { log.LogInformation("<- (not JSON) {Line}", line); continue; }

        var method = message?["method"]?.GetValue<string>();
        var id = message?["id"];

        if (method is null)
        {
            // The client answer to our request (roots/list): give it to whoever waits for it
            var responseId = id is JsonValue value && value.TryGetValue(out int parsed) ? parsed : (int?)null;
            if (responseId is null) { log.LogInformation("<- (answer) {Line}", line); continue; }

            TaskCompletionSource<JsonNode?>? waiting;
            lock (clientRequests) { clientRequests.TryGetValue(responseId.Value, out waiting); }

            if (waiting is null) { log.LogInformation("<- (answer without a waiter) {Line}", line); continue; }

            log.LogInformation("<- roots/list (id={ResponseId})", responseId);
            waiting.TrySetResult(message);
            continue;
        }

        log.LogInformation("<- {Method} {Line}", method, line);

        if (method.StartsWith("notifications/", StringComparison.Ordinal))
        {
            RouteNotification(string.Empty, method, message);
            continue;
        }

        StartStdioRequest(method, id, message);
    }

    log.LogInformation("=== stop pid={ProcessId}", Environment.ProcessId);
}

// --- start ---

if (transport == "http")
{
    // A graceful exit (Ctrl+C in the task panel) stops own instances. A hard kill is covered by
    // KillOnParentExit on every instance the server starts.
    Console.CancelKeyPress += (_, args) =>
    {
        args.Cancel = true;
        log.LogInformation("Ctrl+C received - stopping");
        pool.StopOwnInstances();
        Environment.Exit(0);
    };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => pool.StopOwnInstances();

    // Warm-up: the proxy started together with the window, so the root instance can be started in advance
    pool.WarmUp(defaultRoot);

    var http = new HttpTransport(
        port,
        ProxyInfo.Version,
        log,
        loggerFactory,
        cancellations,
        (sessionId, method, id, message, token) => RouteAsync(sessionId, method, id, message, () => Task.FromResult(defaultRoot), token),
        RouteNotification);

    http.Listening += StartSelfNudge;
    await http.RunAsync();

    // Self-nudge: the Comate client connects once at window start and does not retry after a failure. If no
    // initialize came within SelfNudgeWaitMs, switch the url in the window config and restore it after 3 s:
    // the client reconnects to the already live proxy. No separate VS Code task is needed.
    void StartSelfNudge()
    {
        if (!selfNudge)
        {
            log.LogInformation("self-nudge: disabled by --self-nudge off");
            return;
        }

        _ = Task.Run(async () =>
        {
            var deadline = Environment.TickCount64 + SelfNudgeWaitMs;
            while (Environment.TickCount64 < deadline && !http.ClientInitialized)
            {
                await Task.Delay(100);
            }

            if (http.ClientInitialized)
            {
                log.LogInformation("self-nudge: the client arrived in {ElapsedMs} ms - config not touched",
                    SelfNudgeWaitMs - (int)(deadline - Environment.TickCount64));
                return;
            }

            log.LogInformation("self-nudge: no initialize within {WaitMs} ms - switching the url in the window config", SelfNudgeWaitMs);
            ComateNudge.RunSelf(defaultRoot, port, log);
        });
    }
}
else
{
    await RunStdioAsync();
}

return 0;

/// <summary>
/// The Serena instance did not become ready in time: answer "retry the call" instead of holding the
/// client until its timeout.
/// </summary>
sealed class NotReadyException : Exception
{
    public NotReadyException(string root) : base($"instance {root} is still starting") => Root = root;

    public string Root { get; }
}
