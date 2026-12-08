using Xunit;

namespace SerenaMcpProxy.Tests;

/// <summary>
/// Global options are recursive: a CLI subcommand must see `--backend-exe` too. Regression test for the
/// case where `ensure --backend-exe` silently fell back to the packaged backend path.
/// </summary>
public sealed class CliOptionsTests
{
    [Fact]
    public async Task EnsureUsesBackendExeFromCommandLine()
    {
        var root = Path.Combine(Path.GetTempPath(), $"serena-cli-options-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var missing = Path.Combine(root, "missing-backend.exe");

        try
        {
            var result = await ProxyCli.RunAsync("ensure", root, "--backend-exe", missing);

            Assert.Equal(1, result.ExitCode);
            Assert.Contains(missing, result.Output);
            Assert.Contains("--backend-exe", result.Output);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
