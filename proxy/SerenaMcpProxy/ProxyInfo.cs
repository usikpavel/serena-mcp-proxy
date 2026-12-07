using System.Reflection;

namespace SerenaMcpProxy;

/// <summary>The proxy version: the package version without the source-revision suffix.</summary>
static class ProxyInfo
{
    public static string Version { get; } = ResolveVersion();

    static string ResolveVersion()
    {
        var assembly = typeof(ProxyInfo).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrEmpty(informational))
        {
            var plus = informational.IndexOf('+');
            return plus < 0 ? informational : informational[..plus];
        }

        return assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    }
}
