using System.Text.Json.Nodes;
using Xunit;

namespace SerenaMcpProxy.Tests;

/// <summary>
/// The client/proxy boundary: valid JSON with sequences that the Comate client stumbled on must reach the
/// proxy; arguments that are not an object must get a clear comment.
/// </summary>
public sealed class ArgumentsBoundaryTests
{
    [Fact]
    public async Task ValidJsonWithTrickySequences_ReachesProxy()
    {
        await using var proxy = ProxySession.Start();
        await proxy.InitializeAsync();

        var quote = ((char)34).ToString();
        var backslash = ((char)92).ToString();
        var regexSnippet = "[GeneratedRegex(@" + quote + "(!?\\[[^\\]]*\\]\\()(?<target><[^>]*>|[^)\\s]+)(\\\\" + quote + ")]\n"
            + "private static partial Regex MarkdownLink();";

        (string Title, string Content)[] cases =
        [
            ("brackets " + quote + "](", "REPRO21-1 ]( [[ [" + quote),
            ("slashes", "REPRO21-2 " + backslash + "[ " + backslash + "] " + backslash + "( " + backslash + "s"),
            ("quotes with brackets", quote + "A[[]B" + quote + " " + quote + "]( " + quote),
            ("C# snippet from a session", regexSnippet),
            ("long text ~4 KB", "REPRO21-5 ]( [[ " + backslash + "[ " + new string('A', 4096)),
        ];

        foreach (var item in cases)
        {
            var response = await proxy.CallAsync(new JsonObject
            {
                ["root"] = ProxySession.RepositoryRoot(),
                ["relative_path"] = "Temp/21.txt",
                ["content"] = item.Content,
            });

            var result = response["result"]!.AsObject();
            var text = result["content"]!.AsArray()[0]!["text"]!.GetValue<string>();

            if (result["isError"]?.GetValue<bool>() ?? false)
            {
                throw new InvalidOperationException($"{item.Title}: the proxy refused: {text}");
            }

            var health = JsonNode.Parse(text)!.AsObject();
            if (health["proxy"] is null)
            {
                throw new InvalidOperationException($"{item.Title}: no proxy state in the answer: {text}");
            }
        }

        Assert.Contains("REPRO21-2", proxy.LogText);
    }

    [Fact]
    public async Task EscapedQuotesInRepl_ReachProxyIntact()
    {
        await using var proxy = ProxySession.Start();
        await proxy.InitializeAsync();

        var response = await proxy.CallToolAsync("serena_health", new JsonObject
        {
            ["root"] = ProxySession.RepositoryRoot(),
            ["relative_path"] = "Tools/sshjobs/SshJobs/Features/Jobs/JobText.cs",
            ["needle"] = "internal static class JobText\n{",
            ["repl"] = "internal static class JobText\n{\n    // marker: \"(no matches)\"\n",
        });

        var result = response["result"]!.AsObject();
        Assert.False(result["isError"]?.GetValue<bool>() ?? false);
        Assert.Contains("marker:", proxy.LogText);
        Assert.Contains("(no matches)", proxy.LogText);
    }

    [Fact]
    public async Task NonObjectArguments_ReturnActionableError()
    {
        await using var proxy = ProxySession.Start();
        await proxy.InitializeAsync();

        var response = await proxy.CallAsync(JsonValue.Create("A[[]B")!);

        var result = response["result"]!.AsObject();
        Assert.True(result["isError"]?.GetValue<bool>() ?? false);

        var text = result["content"]!.AsArray()[0]!["text"]!.GetValue<string>();
        Assert.Contains("not a JSON object", text);
        Assert.Contains("escape", text);
    }
}
