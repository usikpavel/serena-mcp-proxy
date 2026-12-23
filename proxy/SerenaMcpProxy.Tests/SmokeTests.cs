using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace SerenaMcpProxy.Tests;

/// <summary>
/// Proxy self-check: fast checks without a Serena instance (initialize, required `root`, argument types,
/// `serena_health`, log) and slow ones with a live instance (`tools/list` and cache, calls, parallelism,
/// cancellation, a foreign path, cold start). Slow tests carry the Slow trait.
/// </summary>
public sealed class SmokeTests
{
    [Fact]
    public async Task RootHelp_PrintsHelpInsteadOfStartingTheServer()
    {
        var help = await ProxyCli.RunAsync("--help");

        Assert.Equal(0, help.ExitCode);
        Assert.Contains("serena-mcp-proxy", help.Output);
        Assert.Contains("status", help.Output);
    }

    [Fact]
    public async Task Initialize_ReturnsProxyInfoAndRootInstruction()
    {
        await using var proxy = ProxySession.Start();
        var response = await proxy.InitializeAsync();

        Assert.Equal("serena-mcp-proxy", response["result"]?["serverInfo"]?["name"]?.GetValue<string>());
        Assert.Contains("root", response["result"]?["instructions"]?.GetValue<string>() ?? string.Empty);
    }

    [Fact]
    public async Task CallWithoutRoot_ReturnsActionableError()
    {
        await using var proxy = ProxySession.Start();
        await proxy.InitializeAsync();

        var response = await proxy.CallToolAsync("find_symbol", new JsonObject { ["name_path_pattern"] = "SerenaClient" });

        Assert.True(IsError(response));
        Assert.Contains("root argument is required", AllText(response));
    }

    [Fact]
    public async Task CallWithoutRoot_ListsReceivedArgumentsAndSize()
    {
        await using var proxy = ProxySession.Start();
        await proxy.InitializeAsync();

        var response = await proxy.CallToolAsync("apply_edits", new JsonObject
        {
            ["edits"] = new JsonArray(new JsonObject
            {
                ["relative_path"] = "A.cs",
                ["needle"] = "a",
                ["repl"] = "b",
            }),
        });

        string text = AllText(response);
        Assert.True(IsError(response));
        Assert.Contains("root argument is required", text);
        Assert.Contains("arguments: edits", text);
        Assert.Contains("bytes", text);
    }

    [Fact]
    public async Task ArgumentsNotObject_ReturnActionableError()
    {
        await using var proxy = ProxySession.Start();
        await proxy.InitializeAsync();

        foreach (var arguments in new JsonNode[] { new JsonArray(), JsonValue.Create("x")! })
        {
            var response = await proxy.CallToolAsync("find_symbol", arguments);

            Assert.True(IsError(response));
            Assert.Contains("not a JSON object", AllText(response));
        }
    }

    [Fact]
    public async Task RootNotString_ReturnsActionableError()
    {
        await using var proxy = ProxySession.Start();
        await proxy.InitializeAsync();

        var response = await proxy.CallToolAsync("find_symbol", new JsonObject
        {
            ["name_path_pattern"] = "SerenaClient",
            ["root"] = 123,
        });

        Assert.True(IsError(response));
        Assert.Contains("root argument must be a string", AllText(response));
        Assert.Null(response["error"]);
    }

    [Fact]
    public async Task NameNotString_ReturnsActionableError()
    {
        await using var proxy = ProxySession.Start();
        await proxy.InitializeAsync();

        var id = proxy.NewId();
        await proxy.WriteRequestAsync(id, "tools/call", new JsonObject { ["name"] = 5, ["arguments"] = new JsonObject() });
        var response = await proxy.ReadResponseAsync(id);

        Assert.True(IsError(response));
        Assert.Contains("tool name", AllText(response));
    }

    [Fact]
    public async Task SerenaHealth_ReturnsProxyState()
    {
        await using var proxy = ProxySession.Start();
        await proxy.InitializeAsync();

        var response = await proxy.CallToolAsync("serena_health", new JsonObject { ["root"] = ProxySession.RepositoryRoot() });

        Assert.False(IsError(response));
        var health = JsonNode.Parse(AllText(response))!.AsObject();
        Assert.True(health["proxy"] is not null);
        Assert.True(health["state"]?.GetValue<string>() is not null);
    }

    [Fact]
    public async Task Log_HasToolCallResultLines()
    {
        await using var proxy = ProxySession.Start();
        await proxy.InitializeAsync();

        await proxy.CallToolAsync("find_symbol", new JsonObject { ["name_path_pattern"] = "SerenaClient" });

        var log = proxy.LogText;
        Assert.Contains("tools/call", log);
        Assert.Contains("isError=", log);
    }

    /// <summary>
    /// Slow case: the instance is up, the proxy talks to Serena. The tool list comes from memory, calls
    /// work, parallel calls do not disturb each other, a cancelled call gets no answer, a foreign path
    /// gets a note.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task LiveInstance_ToolsListCallsParallelCancelAndForeignPath()
    {
        var root = ProxySession.RepositoryRoot();
        await using var proxy = ProxySession.Start(root);
        await proxy.InitializeAsync();
        await WaitLanguageReadyAsync(proxy, root);

        var firstList = await proxy.ListToolsAsync(TimeSpan.FromMinutes(3));
        var tools = firstList["result"]?["tools"]?.AsArray() ?? new JsonArray();

        Assert.True(tools.Count >= 30);
        Assert.Contains(tools, tool => tool?["name"]?.GetValue<string>() == "get_file_diagnostics");
        Assert.Contains(tools, tool => tool?["inputSchema"]?["properties"]?["root"] is not null);

        var cachedWatch = Stopwatch.StartNew();
        var secondList = await proxy.ListToolsAsync(TimeSpan.FromSeconds(30));
        cachedWatch.Stop();

        Assert.True(cachedWatch.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Equal(tools.Count, secondList["result"]?["tools"]?.AsArray().Count ?? 0);

        var overview = await proxy.CallToolAsync("get_symbols_overview", new JsonObject
        {
            ["root"] = root,
            ["relative_path"] = "proxy/SerenaMcpProxy/SerenaClient.cs",
        });
        Assert.False(IsError(overview));
        Assert.Contains("SerenaClient", AllText(overview));

        var find = await proxy.CallToolAsync("find_symbol", new JsonObject
        {
            ["root"] = root,
            ["name_path_pattern"] = "SerenaClient",
            ["relative_path"] = "proxy/SerenaMcpProxy/SerenaClient.cs",
        });
        Assert.False(IsError(find));
        Assert.Contains("SerenaClient", AllText(find));

        // Parallel calls: sent one after another, answers come in any order
        var findId = proxy.NewId();
        var overviewId = proxy.NewId();
        await proxy.WriteRequestAsync(findId, "tools/call", new JsonObject
        {
            ["name"] = "find_symbol",
            ["arguments"] = new JsonObject
            {
                ["root"] = root,
                ["name_path_pattern"] = "SerenaClient",
                ["relative_path"] = "proxy/SerenaMcpProxy/SerenaClient.cs",
            },
        });
        await proxy.WriteRequestAsync(overviewId, "tools/call", new JsonObject
        {
            ["name"] = "get_symbols_overview",
            ["arguments"] = new JsonObject
            {
                ["root"] = root,
                ["relative_path"] = "proxy/SerenaMcpProxy/SerenaClient.cs",
            },
        });

        var parallelFind = await proxy.ReadResponseAsync(findId, TimeSpan.FromMinutes(2));
        var parallelOverview = await proxy.ReadResponseAsync(overviewId, TimeSpan.FromMinutes(2));
        Assert.False(IsError(parallelFind));
        Assert.False(IsError(parallelOverview));

        // Cancellation: the call is long, notifications/cancelled follows immediately - it must get no answer
        var cancelId = proxy.NewId();
        await proxy.WriteRequestAsync(cancelId, "tools/call", new JsonObject
        {
            ["name"] = "execute_shell_command",
            ["arguments"] = new JsonObject
            {
                ["root"] = root,
                ["command"] = "Start-Sleep -Seconds 10",
                ["timeout_seconds"] = 60,
            },
        });
        await Task.Delay(300);
        await proxy.WriteNotificationAsync("notifications/cancelled", new JsonObject
        {
            ["requestId"] = cancelId,
            ["reason"] = "smoke",
        });

        var pingId = proxy.NewId();
        await proxy.WriteRequestAsync(pingId, "ping", null);
        var ping = await proxy.ReadResponseAsync(pingId, TimeSpan.FromMinutes(2));
        Assert.True(ping["result"] is not null);
        await Task.Delay(500);
        Assert.False(proxy.HasResponse(cancelId));

        // A foreign path in a path argument: the proxy appends a note to the answer
        var foreign = await proxy.CallToolAsync("read_file", new JsonObject
        {
            ["root"] = root,
            ["relative_path"] = @"D:\outside-root\AGENTS.md",
        });
        try { await ProxyCli.RunAsync("stop", root); }
        catch (Exception) { }
        Assert.Contains("another tree", AllText(foreign));
    }

    /// <summary>
    /// Cold start: there is no instance for the root. The first call must answer quickly (not hang), and if
    /// the instance is not ready yet - with a clear "still starting" error; after the start the call works.
    /// On a small solution the instance starts in ~4 s, so the error is not guaranteed. The test starts a live
    /// instance and uses about 1 GB of memory.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ColdStart_ReturnsActionableErrorThenSucceeds()
    {
        var root = ProxySession.RepositoryRoot();
        await ProxyCli.RunAsync("stop", root);

        await using var proxy = ProxySession.Start(root);
        try
        {
            await proxy.InitializeAsync();

            var call = new JsonObject
            {
                ["root"] = root,
                ["name_path_pattern"] = "SerenaClient",
                ["relative_path"] = "proxy/SerenaMcpProxy/SerenaClient.cs",
            };

            var watch = Stopwatch.StartNew();
            var first = await proxy.CallToolAsync("find_symbol", call);
            watch.Stop();

            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20));
            if (IsError(first))
            {
                Assert.Contains("still starting", AllText(first));
            }

            var succeeded = !IsError(first);
            var deadline = DateTime.UtcNow.AddMinutes(4);
            while (!succeeded && DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(10));
                var next = await proxy.CallToolAsync("find_symbol", call);
                if (!IsError(next)) { succeeded = true; break; }
            }

            Assert.True(succeeded);
        }
        finally
        {
            try { await ProxyCli.RunAsync("stop", root); }
            catch (Exception) { /* the proxy is gone - the instance is stopped by the next stop anyway */ }
        }
    }

    static async Task WaitLanguageReadyAsync(ProxySession proxy, string root)
    {
        await proxy.CallToolAsync("warm_language_server", new JsonObject { ["root"] = root });

        var deadline = DateTime.UtcNow.AddMinutes(10);
        var state = string.Empty;
        while (DateTime.UtcNow < deadline)
        {
            var response = await proxy.CallToolAsync("get_language_server_status", new JsonObject { ["root"] = root });
            try
            {
                var status = JsonNode.Parse(AllText(response));
                state = status?["csharp"]?["state"]?.GetValue<string>()
                    ?? status?["state"]?.GetValue<string>()
                    ?? string.Empty;
            }
            catch (System.Text.Json.JsonException) { state = string.Empty; }

            if (state is "Ready" or "Partial") { return; }
            await Task.Delay(TimeSpan.FromSeconds(5));
        }

        throw new TimeoutException($"C# language server is not ready within 10 minutes (state={state})");
    }

    static bool IsError(JsonObject response) => response["result"]?["isError"]?.GetValue<bool>() ?? false;

    static string AllText(JsonObject response) => response["result"]?["content"] is JsonArray content
        ? string.Join(" | ", content.Select(block => block?["text"]?.GetValue<string>() ?? string.Empty))
        : string.Empty;
}
