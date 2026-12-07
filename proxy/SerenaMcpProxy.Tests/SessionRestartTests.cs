using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace SerenaMcpProxy.Tests;

/// <summary>
/// After a CLI `restart` of an instance the proxy must reconnect instead of returning "Session not found" to
/// the client. Scenario: an HTTP proxy on a free port, `initialize` and a session, a call before `restart`,
/// `restart` of the same root, three calls after - none may bring "Session not found", at least one must
/// return a meaningful answer; the proxy log shows the reconnect.
/// </summary>
public sealed class SessionRestartTests
{
    [Fact]
    [Trait("Category", "Slow")]
    public async Task ProxyReconnectsAfterCliRestart()
    {
        var root = ProxySession.RepositoryRoot();
        var port = FreePort();
        var logPath = Path.Combine(Path.GetTempPath(), $"serena-mcp-proxy-session-{Guid.NewGuid():N}.log");
        var proxy = StartProxy(port, root, logPath);
        using var http = new HttpClient
        {
            BaseAddress = new Uri($"http://127.0.0.1:{port}/"),
            Timeout = TimeSpan.FromSeconds(120),
        };

        try
        {
            await WaitListeningAsync(http);

            var (initResponse, initBody) = await PostAsync(http, null, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "initialize",
                ["params"] = new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "serena-mcp-proxy-tests", ["version"] = "1.0" },
                },
            });

            Assert.True(initResponse.IsSuccessStatusCode);
            Assert.Equal("serena-mcp-proxy", initBody["result"]?["serverInfo"]?["name"]?.GetValue<string>());

            var session = initResponse.Headers.TryGetValues("Mcp-Session-Id", out var values)
                ? values.FirstOrDefault()
                : null;
            Assert.NotNull(session);

            using (var notification = await PostRawAsync(http, session, new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["method"] = "notifications/initialized",
            }))
            {
                Assert.Equal(202, (int)notification.StatusCode);
            }

            var before = await CallOverviewAsync(http, session!, root, id: 2);
            Assert.False(before.IsError);
            Assert.DoesNotContain("Session not found", before.Text, StringComparison.OrdinalIgnoreCase);

            var restart = await ProxyCli.RunAsync("restart", root);
            Assert.Equal(0, restart.ExitCode);

            // The first call after restart may hit a starting instance: "Session not found" is not allowed in
            // any of the three answers, a meaningful answer is required in at least one
            var succeeded = false;
            for (var index = 0; index < 3; index++)
            {
                var after = await CallOverviewAsync(http, session!, root, id: 10 + index);
                Assert.DoesNotContain("Session not found", after.Text, StringComparison.OrdinalIgnoreCase);
                Assert.Null(after.RpcError);
                succeeded |= !after.IsError && after.Text.Length > 0;

                if (!succeeded) { await Task.Delay(1000); }
            }

            Assert.True(succeeded);

            var log = ReadLog(logPath);
            Assert.Contains("reconnecting", log);
        }
        finally
        {
            StopProxy(proxy);

            // The CLI restarted the instance: after the check stop it, so it does not hold memory
            try { await ProxyCli.RunAsync("stop", root); }
            catch (Exception) { /* the proxy is gone - the next stop stops the instance anyway */ }

            try { File.Delete(logPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    // The proxy keeps the log open: read with FileShare.ReadWrite, like ProxySession.LogText
    static string ReadLog(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    static async Task<CallResult> CallOverviewAsync(HttpClient http, string session, string root, int id)
    {
        var (response, body) = await PostAsync(http, session, new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "get_symbols_overview",
                ["arguments"] = new JsonObject
                {
                    ["root"] = root,
                    ["relative_path"] = "proxy/SerenaMcpProxy/SerenaClient.cs",
                },
            },
        });

        Assert.True(response.IsSuccessStatusCode);

        var result = body["result"];
        var text = result?["content"]?.AsArray().FirstOrDefault()?["text"]?.GetValue<string>() ?? string.Empty;

        return new CallResult(result?["isError"]?.GetValue<bool>() ?? true, text, body["error"]);
    }

    static async Task<(HttpResponseMessage Response, JsonObject Body)> PostAsync(
        HttpClient http, string? session, JsonObject message)
    {
        var response = await PostRawAsync(http, session, message);
        var text = await response.Content.ReadAsStringAsync();
        var body = JsonNode.Parse(text)?.AsObject() ?? new JsonObject();
        return (response, body);
    }

    static async Task<HttpResponseMessage> PostRawAsync(HttpClient http, string? session, JsonObject message)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "mcp")
        {
            Content = new StringContent(message.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        if (session is not null) { request.Headers.Add("Mcp-Session-Id", session); }

        return await http.SendAsync(request);
    }

    static async Task WaitListeningAsync(HttpClient http)
    {
        var deadline = DateTime.UtcNow.AddSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var response = await http.GetAsync("health");
                if (response.IsSuccessStatusCode)
                {
                    var body = JsonNode.Parse(await response.Content.ReadAsStringAsync());
                    if (body?["status"]?.GetValue<string>() == "ok") { return; }
                }
            }
            catch (HttpRequestException) { /* the port is not open yet */ }

            await Task.Delay(250);
        }

        throw new TimeoutException("the proxy did not open /health within 60 s");
    }

    static Process StartProxy(int port, string root, string logPath)
    {
        var executable = ProxySession.ProxyExecutable();
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in new[] { "--transport", "http", "--port", port.ToString(), "--root", root, "--self-nudge", "off" })
        {
            startInfo.ArgumentList.Add(argument);
        }
        startInfo.Environment["SERENA_PROXY_LOG"] = logPath;

        var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"failed to start the proxy: {executable}");

        // HTTP mode duplicates the log to the console: without reading the streams the proxy blocks on a full buffer
        _ = Task.Run(async () => { try { await process.StandardOutput.ReadToEndAsync(); } catch (Exception) { } });
        _ = Task.Run(async () => { try { await process.StandardError.ReadToEndAsync(); } catch (Exception) { } });

        return process;
    }

    static void StopProxy(Process process)
    {
        try
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); }
            process.WaitForExit(10_000);
        }
        catch (Exception) { /* the process is gone already */ }
        finally { process.Dispose(); }
    }

    static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    readonly record struct CallResult(bool IsError, string Text, JsonNode? RpcError);
}
