using System.Diagnostics;
using System.Text;

namespace SerenaMcpProxy.Tests;

/// <summary>
/// Runs a proxy CLI command as a separate process: arguments, exit code and the combined output
/// (stdout+stderr) in UTF-8. Needed by the `prune`, `restart` and `stop` tests: they are commands of the
/// same exe as the MCP server.
/// </summary>
static class ProxyCli
{
    public static async Task<(int ExitCode, string Output)> RunAsync(params string[] arguments)
    {
        var executable = ProxySession.ProxyExecutable();
        var startInfo = new ProcessStartInfo(executable)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };
        foreach (var argument in arguments) { startInfo.ArgumentList.Add(argument); }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"failed to start the proxy: {executable}");

        // CLI commands never read stdin: close it so a command that mistakenly starts the stdio server exits
        process.StandardInput.Close();

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(300));
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await outputTask + await errorTask);
    }
}
