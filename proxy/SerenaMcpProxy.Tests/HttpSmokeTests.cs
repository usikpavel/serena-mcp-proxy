using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace SerenaMcpProxy.Tests;

/// <summary>
/// HTTP mode: fast checks of `initialize`/sessions/notifications and argument errors without an instance;
/// a slow one - `tools/list` and cache, `tools/call`, cancellation through `notifications/cancelled` with a
/// 202 answer and no result. Slow tests carry the Slow trait.
/// </summary>
public sealed class HttpSmokeTests
{
    [Fact]
    public async Task Initialize_ReturnsSessionAndInstructions()
    {
        await using var proxy = await HttpProxySession.StartAsync(ProxySession.RepositoryRoot());
        var response = await proxy.InitializeAsync();

        Assert.NotNull(proxy.Session);
        Assert.Equal("serena-mcp-proxy", response["result"]?["serverInfo"]?["name"]?.GetValue<string>());
        Assert.Contains("root", response["result"]?["instructions"]?.GetValue<string>() ?? string.Empty);
    }

    [Fact]
    public async Task Notification_ReturnsAccepted()
    {
        await using var proxy = await HttpProxySession.StartAsync(ProxySession.RepositoryRoot());
        await proxy.InitializeAsync();

        using var response = await proxy.PostRawAsync(proxy.Session, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = "notifications/initialized",
        });

        Assert.Equal(202, (int)response.StatusCode);
    }

    [Fact]
    public async Task CallWithoutRoot_ReturnsActionableError()
    {
        await using var proxy = await HttpProxySession.StartAsync(ProxySession.RepositoryRoot());
        await proxy.InitializeAsync();

        var response = await proxy.CallToolAsync("find_symbol", new JsonObject { ["name_path_pattern"] = "SerenaClient" });

        Assert.True(IsError(response));
        Assert.Contains("root argument is required", AllText(response));
    }

    [Fact]
    public async Task ArgumentsNotObject_ReturnsActionableError()
    {
        await using var proxy = await HttpProxySession.StartAsync(ProxySession.RepositoryRoot());
        await proxy.InitializeAsync();

        var response = await proxy.CallToolAsync("find_symbol", new JsonArray());

        Assert.True(IsError(response));
        Assert.Contains("not a JSON object", AllText(response));
    }

    [Fact]
    public async Task RootNotString_ReturnsActionableError()
    {
        await using var proxy = await HttpProxySession.StartAsync(ProxySession.RepositoryRoot());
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

    /// <summary>
    /// Slow case: the instance is up, HTTP mode talks to Serena. The tool list comes with `root` in the
    /// schemas and the second time from memory; `tools/call` works; a cancelled call answers 202 without a
    /// result.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task LiveInstance_ToolsListToolCallAndCancellation()
    {
        var root = ProxySession.RepositoryRoot();
        await using var proxy = await HttpProxySession.StartAsync(root);
        try
        {
            await proxy.InitializeAsync();

            var first = await proxy.ListToolsAsync(TimeSpan.FromMinutes(3));
            var tools = first["result"]?["tools"]?.AsArray() ?? new JsonArray();
            Assert.True(tools.Count >= 30);
            Assert.Contains(tools, tool => tool?["name"]?.GetValue<string>() == "get_file_diagnostics");
            Assert.Contains(tools, tool => tool?["inputSchema"]?["properties"]?["root"] is not null);

            var cachedWatch = Stopwatch.StartNew();
            var second = await proxy.ListToolsAsync(TimeSpan.FromSeconds(30));
            cachedWatch.Stop();
            Assert.True(cachedWatch.Elapsed < TimeSpan.FromSeconds(10));
            Assert.Equal(tools.Count, second["result"]?["tools"]?.AsArray().Count ?? 0);

            var read = await proxy.CallToolAsync("read_file", new JsonObject
            {
                ["root"] = root,
                ["relative_path"] = "proxy/SerenaMcpProxy/SerenaClient.cs",
            });
            Assert.False(IsError(read));
            Assert.Contains("SerenaClient", AllText(read));

            // Cancellation: the long call goes in a separate POST without waiting for the answer; the log is
            // polled until the proxy accepted the request, and only then notifications/cancelled is sent
            var cancelId = HttpProxySession.NewId();
            var longCall = proxy.PostRawAsync(proxy.Session, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = cancelId,
                ["method"] = "tools/call",
                ["params"] = new JsonObject
                {
                    ["name"] = "execute_shell_command",
                    ["arguments"] = new JsonObject
                    {
                        ["root"] = root,
                        ["command"] = "Start-Sleep -Seconds 10",
                        ["timeout_seconds"] = 60,
                    },
                },
            });

            var marker = $"\"id\":{cancelId}";
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (DateTime.UtcNow < deadline && !proxy.LogText.Contains(marker))
            {
                await Task.Delay(50);
            }
            Assert.Contains(marker, proxy.LogText);
            await Task.Delay(150);

            using (var cancel = await proxy.PostRawAsync(proxy.Session, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/cancelled",
                ["params"] = new JsonObject { ["requestId"] = cancelId, ["reason"] = "http-smoke" },
            }))
            {
                Assert.Equal(202, (int)cancel.StatusCode);
            }

            using var cancelled = await longCall;
            var cancelledText = await cancelled.Content.ReadAsStringAsync();
            Assert.Equal(202, (int)cancelled.StatusCode);
            Assert.Contains("cancelled", cancelledText);
        }
        finally
        {
            try { await ProxyCli.RunAsync("stop", root); }
            catch (Exception) { /* the proxy is gone - the next stop stops the instance anyway */ }
        }
    }

    [Fact]
    public async Task SecondStartOnBusyPort_ReportsPortBusyWithoutStackTrace()
    {
        await using var proxy = await HttpProxySession.StartAsync(ProxySession.RepositoryRoot());

        var executable = ProxySession.ProxyExecutable();
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[]
        {
            "--transport", "http", "--port", proxy.Port.ToString(), "--root", ProxySession.RepositoryRoot(), "--self-nudge", "off",
        })
        {
            startInfo.ArgumentList.Add(argument);
        }
        startInfo.Environment["SERENA_PROXY_LOG"] = proxy.LogPath;

        using var second = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"failed to start the proxy: {executable}");
        var stdout = second.StandardOutput.ReadToEndAsync();
        var stderr = second.StandardError.ReadToEndAsync();

        await second.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));

        var output = await stdout + "\n" + await stderr;
        Assert.Equal(0, second.ExitCode);
        Assert.DoesNotContain("Unhandled exception", output);
        Assert.Contains($"port {proxy.Port} did not open", output);
        Assert.Contains("close another window", output);
        Assert.Contains($"port {proxy.Port} did not open", proxy.LogText);

        using var health = await proxy.Client.GetAsync("health");
        Assert.True(health.IsSuccessStatusCode);
    }

    static bool IsError(JsonObject response) => response["result"]?["isError"]?.GetValue<bool>() ?? false;

    static string AllText(JsonObject response) => response["result"]?["content"] is JsonArray content
        ? string.Join(" | ", content.Select(block => block?["text"]?.GetValue<string>() ?? string.Empty))
        : string.Empty;
}
