using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace SerenaMcpProxy.Tests;

/// <summary>
/// `prune`: dead `projects:` entries in the Serena config. The fast case runs on a temporary config
/// (`--config`), so the author's config is never touched; the slow one starts a live instance for a
/// junction root and checks that `prune` stops it after the directory is removed.
/// </summary>
public sealed class PruneTests
{
    [Fact]
    public async Task PruneRemovesOnlyDeadEntries_AndKeepsConfigIntact()
    {
        var sandbox = Path.Combine(Path.GetTempPath(), $"serena-prune-{Guid.NewGuid():N}");
        Directory.CreateDirectory(sandbox);

        try
        {
            var alive = Path.Combine(sandbox, "alive-root");
            Directory.CreateDirectory(alive);
            var dead = Path.Combine(sandbox, "dead-root");
            var configPath = Path.Combine(sandbox, "serena_config.yml");

            var original = "projects:\n"
                + $"- {alive}\n"
                + $"- {dead}\n"
                + "gui:\n"
                + "  theme: dark\n";
            await File.WriteAllTextAsync(configPath, original, new UTF8Encoding(true));

            var userConfig = UserConfigPath();
            var userConfigBefore = Snapshot(userConfig);

            var dryRun = await ProxyCli.RunAsync("prune", "--config", configPath, "--dry-run");
            Assert.Equal(0, dryRun.ExitCode);
            Assert.Contains($"would remove: {dead}", dryRun.Output);
            Assert.DoesNotContain($"would remove: {alive}", dryRun.Output);
            Assert.Contains("--dry-run: file not touched", dryRun.Output);
            Assert.Equal(original, await File.ReadAllTextAsync(configPath));

            var prune = await ProxyCli.RunAsync("prune", "--config", configPath);
            Assert.Equal(0, prune.ExitCode);
            Assert.Contains($"removing: {dead}", prune.Output);
            Assert.Contains("OK prune: removed 1 entries", prune.Output);

            var updatedBytes = await File.ReadAllBytesAsync(configPath);
            Assert.True(HasUtf8Bom(updatedBytes));

            var updated = Encoding.UTF8.GetString(updatedBytes, 3, updatedBytes.Length - 3);
            Assert.DoesNotContain(dead, updated);
            Assert.Contains(alive, updated);
            Assert.Contains("gui:\n  theme: dark", updated);

            Assert.Equal(userConfigBefore, Snapshot(userConfig));
        }
        finally
        {
            TryDeleteDirectory(sandbox);
        }
    }

    /// <summary>
    /// Slow case: the instance is alive while the root directory is already removed. `prune` must remove the
    /// entry and stop the instance by pid; after that `status` has no record for the root. Run explicitly: a
    /// Serena start takes up to a minute and about 1 GB of memory.
    /// </summary>
    [Fact]
    [Trait("Category", "Slow")]
    public async Task PruneStopsInstanceOfDeletedJunctionRoot()
    {
        if (!OperatingSystem.IsWindows()) { return; } // junctions and mklink are Windows-only

        var sandbox = Path.Combine(Path.GetTempPath(), $"serena-prune-live-{Guid.NewGuid():N}");
        Directory.CreateDirectory(sandbox);
        var target = Path.Combine(sandbox, "target");
        var link = Path.Combine(sandbox, "junction-root");
        var configPath = Path.Combine(sandbox, "serena_config.yml");
        Directory.CreateDirectory(target);

        try
        {
            await CreateJunctionAsync(link, target);
            await File.WriteAllTextAsync(
                configPath,
                "projects:\n" + $"- {link}\n" + "gui:\n" + "  theme: dark\n",
                new UTF8Encoding(true));

            var ensure = await ProxyCli.RunAsync("ensure", link);
            Assert.Equal(0, ensure.ExitCode);
            Assert.True(HasInstance(await StatusJsonAsync(), link));

            await DeleteJunctionAsync(link);
            Assert.False(Directory.Exists(link));

            var prune = await ProxyCli.RunAsync("prune", "--config", configPath);
            Assert.Equal(0, prune.ExitCode);
            Assert.Contains("removing and stopping", prune.Output);
            Assert.Contains("OK prune: removed 1 entries", prune.Output);
            Assert.False(HasInstance(await StatusJsonAsync(), link));
        }
        finally
        {
            // The instance may remain (for example, the test failed before `prune`): stop it by root, then remove the link
            try { await ProxyCli.RunAsync("stop", link); }
            catch (Exception) { /* the proxy is gone - the directory is removed anyway */ }

            if (Directory.Exists(link)) { await DeleteJunctionAsync(link); }
            TryDeleteDirectory(sandbox);
        }
    }

    static async Task<JsonArray> StatusJsonAsync()
    {
        var status = await ProxyCli.RunAsync("status", "--json");
        Assert.Equal(0, status.ExitCode);
        return JsonNode.Parse(status.Output)?.AsArray() ?? [];
    }

    static bool HasInstance(JsonArray instances, string root) => instances.Any(instance => string.Equals(
        instance?["root"]?.GetValue<string>(), root, StringComparison.OrdinalIgnoreCase));

    static string UserConfigPath() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".serena", "serena_config.yml");

    static string? Snapshot(string path) => File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : null;

    static bool HasUtf8Bom(byte[] bytes) => bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;

    static async Task CreateJunctionAsync(string link, string target)
    {
        var output = await RunCmdAsync("mklink", "/J", link, target);
        if (!Directory.Exists(link))
        {
            throw new InvalidOperationException($"mklink /J did not create the junction {link} -> {target}: {output.Trim()}");
        }
    }

    static async Task DeleteJunctionAsync(string link)
    {
        var output = await RunCmdAsync("rmdir", link);
        if (Directory.Exists(link))
        {
            throw new InvalidOperationException($"rmdir did not remove the junction {link}: {output.Trim()}");
        }
    }

    static async Task<string> RunCmdAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("cmd.exe")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("/c");
        foreach (var argument in arguments) { startInfo.ArgumentList.Add(argument); }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("failed to start cmd.exe");
        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        return await outputTask + await errorTask;
    }

    static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) { Directory.Delete(path, recursive: true); }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
