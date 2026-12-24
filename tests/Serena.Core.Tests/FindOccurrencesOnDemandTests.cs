using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Serena.Core.Agent;
using Serena.Core.Config;
using Serena.Core.Tools;
using Serena.Lsp;
using Serena.Lsp.Caching;
using Serena.Lsp.Client;
using Serena.Lsp.LanguageServers;
using Serena.Lsp.Protocol.Types;
using LspRange = Serena.Lsp.Protocol.Types.Range;

namespace Serena.Core.Tests;

public sealed class FindOccurrencesOnDemandTests : IAsyncDisposable
{
    private readonly string _tempDir;
    private readonly SerenaAgent _agent;
    private readonly ToolRegistry _registry;

    public FindOccurrencesOnDemandTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "serena_occurrences_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);

        var loggerFactory = NullLoggerFactory.Instance;
        _agent = new SerenaAgent(
            new SerenaConfig(NullLogger<SerenaConfig>.Instance),
            new LanguageServerRegistry(),
            loggerFactory);
        var context = new AgentToolContext(_agent, loggerFactory);
        _registry = new ToolRegistry();
        _registry.Register(new FindOccurrencesTool(context));
        _agent.SetToolRegistry(_registry);
    }

    [Fact]
    public async Task FirstCallInAFreshProject_BuildsTheOccurrenceIndexWithTheParser()
    {
        string relativePath = "Greeter.cs";
        await File.WriteAllTextAsync(Path.Combine(_tempDir, relativePath), """
            namespace Demo;
            public class Greeter
            {
                public void Run()
                {
                    var other = new Greeter();
                }
            }
            """);
        await _agent.ActivateProjectAsync(_tempDir);
        string cacheDb = Path.Combine(_tempDir, ".serena", "cache", "csharp", "symbols.db");
        File.Exists(cacheDb).Should().BeFalse("a fresh worktree has no index before the first find_occurrences call");

        string result = await Find("Greeter");

        result.Should().NotContain("no occurrence table");
        using var json = JsonDocument.Parse(result);
        var occurrences = json.RootElement.GetProperty("occurrences").EnumerateArray().ToList();
        occurrences.Should().Contain(o =>
            o.GetProperty("relative_path").GetString() == relativePath
            && o.GetProperty("line").GetInt32() == 2
            && o.GetProperty("is_declaration").GetBoolean());
        occurrences.Should().Contain(o =>
            o.GetProperty("line").GetInt32() == 6
            && o.GetProperty("containing_symbol").GetString()!.Contains("Run"));
        File.Exists(cacheDb).Should().BeTrue();
        _agent.GetLanguageServerReadyState(Language.CSharp).State.Should().Be(WorkspaceReadyState.NotStarted,
            "the parser builds C# outlines; no language server starts");
        _agent.FileWatcher.Should().NotBeNull("the file watcher starts once the index exists");
    }

    [Fact]
    public async Task AnExistingIndexWithoutOccurrenceRows_IsBackfilledWithoutReOutlining()
    {
        string relativePath = "Cached.cs";
        string absolutePath = Path.Combine(_tempDir, relativePath);
        await File.WriteAllTextAsync(absolutePath, "public class Cached { }\n");
        WriteOutlineOnlyCacheEntry(absolutePath, "Cached");
        await _agent.ActivateProjectAsync(_tempDir);

        string result = await Find("Cached");

        result.Should().NotContain("no occurrence table");
        using var json = JsonDocument.Parse(result);
        json.RootElement.GetProperty("total").GetInt32().Should().Be(1);
        var occurrence = json.RootElement.GetProperty("occurrences")[0];
        occurrence.GetProperty("line").GetInt32().Should().Be(1);
        occurrence.GetProperty("is_declaration").GetBoolean().Should().BeTrue("the existing outline still describes the file");

        var cache = _agent.GetSymbolCache(Language.CSharp);
        cache.Should().NotBeNull();
        cache!.TryGetUnchecked(absolutePath).Should().NotBeNull();
        cache.Occurrences.RowCount().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task AProjectWithoutSourceFiles_ReturnsAWorkaroundInsteadOfTheOldCommandHint()
    {
        await _agent.ActivateProjectAsync(_tempDir);

        string result = await Find("MissingName");

        result.Should().Contain("no occurrence table");
        result.Should().Contain("search_for_pattern");
        result.Should().NotContain("serena-dotnet");
        _agent.GetLanguageServerReadyState(Language.CSharp).State.Should().Be(WorkspaceReadyState.NotStarted);
    }

    [Fact]
    public async Task ConcurrentFirstCalls_ShareOneBuild()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempDir, "Shared.cs"), "public class Shared { }\n");
        await _agent.ActivateProjectAsync(_tempDir);

        var results = await Task.WhenAll(Find("Shared"), Find("Shared"));

        results.Should().OnlyContain(result => result.Contains("\"total\": 1"));
        _agent.GetLanguageServerReadyState(Language.CSharp).State.Should().Be(WorkspaceReadyState.NotStarted);
    }

    private Task<string> Find(string name) =>
        _registry.Get("find_occurrences")!.ExecuteAsync(new Dictionary<string, object?>
        {
            ["name"] = name,
        });

    private void WriteOutlineOnlyCacheEntry(string absolutePath, string symbolName)
    {
        string cacheDir = Path.Combine(_tempDir, ".serena", "cache", "csharp");
        var cache = new SymbolCache<UnifiedSymbolInformation[]>(
            cacheDir,
            "symbols.json",
            Serena.Core.Project.LanguageServerManager.SymbolCacheVersion,
            NullLogger.Instance);
        cache.Occurrences.Enabled = false;
        var range = new LspRange(new Position(0, 0), new Position(0, 0));
        var symbol = new UnifiedSymbolInformation
        {
            Name = symbolName,
            Kind = SymbolKind.Class,
            BodyRange = range,
            SelectionRange = range,
            Location = new Location("file:///" + absolutePath.Replace('\\', '/'), range),
        };
        cache.Set(absolutePath, CacheFingerprint.ForFile(absolutePath), [symbol]);
        cache.Save();
    }

    public async ValueTask DisposeAsync()
    {
        await _agent.DisposeAsync();
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }
}
