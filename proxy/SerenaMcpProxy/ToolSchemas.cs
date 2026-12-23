using System.Text.Json.Nodes;

namespace SerenaMcpProxy;

/// <summary>
/// The tools list the proxy returns: every Serena tool schema gets a required root argument, and the
/// proxy adds its own serena_health tool. The call goes to the right tree by root (clients share one
/// entry point, so the root comes in the call; without root the proxy refuses).
/// </summary>
static class ToolSchemas
{
    public static JsonNode WithRootArgument(JsonNode? tools)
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
            AddRequired(schema, "root");
        }

        return array;
    }

    // A proxy tool: instance readiness for a directory. The client decides server availability by tools/list,
    // so "alive, but the instance is still starting" is reported by a separate tool instead of an error of the
    // base request (author decision 01.11.2026).
    public static JsonNode WithProxyTools(JsonNode? tools)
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
                ["required"] = new JsonArray("root"),
            },
        });

        return array;
    }

    static void AddRequired(JsonObject schema, string name)
    {
        if (schema["required"] is not JsonArray required)
        {
            schema["required"] = new JsonArray(name);
            return;
        }

        bool present = required.Any(item => item is JsonValue value
            && value.TryGetValue(out string? existing) && existing == name);
        if (!present) { required.Add(name); }
    }
}
