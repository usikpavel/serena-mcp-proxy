namespace SerenaMcpProxy;

/// <summary>
/// Per-user state: proxy and instance logs. The default proxy log can be overridden with the
/// SERENA_PROXY_LOG environment variable.
/// </summary>
static class StatePaths
{
    public static string Root { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "serena-mcp-proxy");

    public static string Logs => Path.Combine(Root, "logs");

    public static string Instances => Path.Combine(Logs, "instances");

    public static string ProxyLog => Path.Combine(Logs, "serena-mcp-proxy.log");

    public static string CliLog => Path.Combine(Logs, "serena-mcp-proxy-cli.log");

    /// <summary>Instance registry: the single source of truth for live instances on every platform.</summary>
    public static string InstanceState => Path.Combine(Root, "instances.json");
}
