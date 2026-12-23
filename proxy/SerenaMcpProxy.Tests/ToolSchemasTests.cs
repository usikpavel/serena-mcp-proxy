using System.Text.Json.Nodes;
using Xunit;

namespace SerenaMcpProxy.Tests;

public sealed class ToolSchemasTests
{
    [Fact]
    public void EveryToolSchema_GetsRootInPropertiesAndRequired()
    {
        var tools = new JsonArray(
            new JsonObject
            {
                ["name"] = "find_symbol",
                ["inputSchema"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { ["name_path_pattern"] = new JsonObject { ["type"] = "string" } },
                    ["required"] = new JsonArray("name_path_pattern"),
                },
            },
            new JsonObject
            {
                ["name"] = "search_for_pattern",
                ["inputSchema"] = new JsonObject { ["type"] = "object" },
            });

        var polished = ToolSchemas.WithRootArgument(tools);

        foreach (var tool in polished.AsArray())
        {
            var schema = tool!["inputSchema"]!.AsObject();
            Assert.NotNull(schema["properties"]?["root"]);
            Assert.Contains("root", RequiredNames(schema));
        }

        Assert.Contains("name_path_pattern", RequiredNames(polished.AsArray()[0]!["inputSchema"]!.AsObject()));
    }

    [Fact]
    public void SerenaHealthSchema_RequiresRoot()
    {
        var tools = ToolSchemas.WithProxyTools(new JsonArray());
        var health = tools.AsArray().Single(tool => tool?["name"]?.GetValue<string>() == "serena_health");

        Assert.Contains("root", RequiredNames(health!["inputSchema"]!.AsObject()));
    }

    private static List<string> RequiredNames(JsonObject schema) =>
        schema["required"]!.AsArray().Select(item => item!.GetValue<string>()).ToList();
}
