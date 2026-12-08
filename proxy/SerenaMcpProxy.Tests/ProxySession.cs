using System.Diagnostics;
using System.Text.Json.Nodes;

namespace SerenaMcpProxy.Tests;

/// <summary>A live proxy over stdio: initialization, tool calls and a log for the boundary check.</summary>
sealed class ProxySession : IAsyncDisposable
{
    readonly Process _process;
    readonly string _logPath;
    readonly string _sessionRoot;
    readonly Dictionary<int, JsonObject> _responses = [];
    int _nextId = 10;

    ProxySession(Process process, string logPath, string sessionRoot)
    {
        _process = process;
        _logPath = logPath;
        _sessionRoot = sessionRoot;
    }

    public static ProxySession Start(string? sessionRoot = null)
    {
        var executable = ProxyExecutable();
        var logPath = Path.Combine(Path.GetTempPath(), $"serena-mcp-proxy-tests-{Guid.NewGuid():N}.log");

        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.Environment["SERENA_PROXY_LOG"] = logPath;

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"failed to start the proxy: {executable}");

        _ = Task.Run(async () =>
        {
            try { await process.StandardError.ReadToEndAsync(); }
            catch (Exception) { /* stderr is not needed: the proxy writes to the log */ }
        });

        return new ProxySession(process, logPath, sessionRoot ?? RepositoryRoot());
    }

    public async Task<JsonObject> InitializeAsync()
    {
        var response = await WriteAndReadAsync(1, "initialize", new JsonObject
        {
            ["protocolVersion"] = "2025-06-18",
            ["capabilities"] = new JsonObject { ["roots"] = new JsonObject { ["listChanged"] = true } },
            ["clientInfo"] = new JsonObject { ["name"] = "serena-mcp-proxy-tests", ["version"] = "1.0" },
        });

        await WriteNotificationAsync("notifications/initialized", null);
        return response;
    }

    public Task<JsonObject> CallAsync(JsonNode? arguments) => CallToolAsync("serena_health", arguments);

    public Task<JsonObject> CallToolAsync(string name, JsonNode? arguments) =>
        WriteAndReadAsync(NewId(), "tools/call", new JsonObject { ["name"] = name, ["arguments"] = arguments });

    public Task<JsonObject> ListToolsAsync(TimeSpan? timeout = null) =>
        WriteAndReadAsync(NewId(), "tools/list", null, timeout ?? TimeSpan.FromMinutes(2));

    public int NewId() => Interlocked.Increment(ref _nextId);

    public async Task WriteRequestAsync(int id, string method, JsonNode? parameters)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null) { message["params"] = parameters; }
        await WriteLineAsync(message.ToJsonString());
    }

    public async Task WriteNotificationAsync(string method, JsonNode? parameters)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null) { message["params"] = parameters; }
        await WriteLineAsync(message.ToJsonString());
    }

    public bool HasResponse(int id) => _responses.ContainsKey(id);

    public Task<JsonObject> ReadResponseAsync(int id, TimeSpan? timeout = null) =>
        ReadAsync(id, timeout ?? TimeSpan.FromSeconds(30));

    public string LogText
    {
        get
        {
            if (!File.Exists(_logPath))
            {
                return string.Empty;
            }

            using var stream = new FileStream(_logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    async Task<JsonObject> WriteAndReadAsync(int id, string method, JsonNode? parameters, TimeSpan? timeout = null)
    {
        await WriteRequestAsync(id, method, parameters);
        return await ReadResponseAsync(id, timeout);
    }

    async Task WriteLineAsync(string line)
    {
        await _process.StandardInput.WriteLineAsync(line);
        await _process.StandardInput.FlushAsync();
    }

    async Task<JsonObject> ReadAsync(int id, TimeSpan timeout)
    {
        if (_responses.Remove(id, out var buffered)) { return buffered; }

        while (true)
        {
            var line = await _process.StandardOutput.ReadLineAsync().WaitAsync(timeout);
            if (line is null)
            {
                throw new InvalidOperationException("the proxy closed stdout before answering");
            }

            var response = JsonNode.Parse(line)!.AsObject();

            // The proxy asks the client for roots - answer like Comate and keep reading
            if (response["method"]?.GetValue<string>() == "roots/list")
            {
                await WriteLineAsync(new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = response["id"]!.DeepClone(),
                    ["result"] = new JsonObject
                    {
                        ["roots"] = new JsonArray(new JsonObject
                        {
                            ["uri"] = new Uri(_sessionRoot).AbsoluteUri,
                            ["name"] = "serena-mcp-proxy-tests",
                        }),
                    },
                }.ToJsonString());
                continue;
            }

            if (response["id"]?.GetValue<int>() is not { } responseId) { continue; } // a proxy notification
            if (responseId == id) { return response; }

            _responses[responseId] = response;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { _process.StandardInput.Close(); }
        catch (Exception) { /* the process is gone already */ }

        try { await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (Exception)
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }
        }

        _process.Dispose();

        try { File.Delete(_logPath); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>The repository root: the directory with Serena.slnx.</summary>
    public static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Serena.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException($"repository root not found above {AppContext.BaseDirectory}");
    }

    internal static string ProxyExecutable()
    {
        var output = new DirectoryInfo(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory));
        var configuration = output.Parent?.Name
            ?? throw new InvalidOperationException($"cannot determine the build configuration: {AppContext.BaseDirectory}");
        var executable = OperatingSystem.IsWindows() ? "serena-mcp-proxy.exe" : "serena-mcp-proxy";
        var path = Path.Combine(RepositoryRoot(), "proxy", "SerenaMcpProxy", "bin", configuration, "net11.0", executable);

        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"the proxy is not built: {path}");
        }

        return path;
    }
}
