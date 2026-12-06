// Copyright © 2026 Usik Pavel
// v0.4.0: replace_in_files — guard on the number of changed files, dry run, glob filters.

using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Serena.Core.Agent;
using Serena.Core.Config;
using Serena.Core.Tools;
using Serena.Lsp.LanguageServers;

namespace Serena.Core.Tests;

public class ReplaceInFilesToolTests : IDisposable
{
    private readonly string _tempDir;
    private readonly ToolRegistry _registry;

    public ReplaceInFilesToolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "serena_replace_in_files_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
        Directory.CreateDirectory(Path.Combine(_tempDir, "docs"));

        File.WriteAllText(Path.Combine(_tempDir, "a.cs"), "// header\nclass A { }\n");
        File.WriteAllText(Path.Combine(_tempDir, "b.cs"), "// header\nclass B { }\n");
        File.WriteAllText(Path.Combine(_tempDir, "c.txt"), "// header\nplain\n");
        File.WriteAllText(Path.Combine(_tempDir, "docs", "d.md"), "// header\ndoc\n");

        var lsRegistry = new LanguageServerRegistry();
        var config = new SerenaConfig(NullLogger<SerenaConfig>.Instance);
        var agent = new SerenaAgent(config, lsRegistry, NullLoggerFactory.Instance);
        var context = new AgentToolContext(agent, NullLoggerFactory.Instance);
        _registry = new ToolRegistry();
        _registry.Register(new ReplaceInFilesTool(context));
        agent.SetToolRegistry(_registry);
        agent.ActivateProjectAsync(_tempDir).Wait();
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private Task<string> CallAsync(IDictionary<string, object?> args) =>
        _registry.All.First(tool => tool.Name == "replace_in_files")
            .ExecuteAsync(new Dictionary<string, object?>(args), CancellationToken.None);

    [Fact]
    public async Task GuardMatches_WritesEveryFile()
    {
        string result = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "// header",
            ["repl"] = "// (c) 2026",
            ["mode"] = "literal",
            ["expected_count"] = 4,
        });

        result.Should().Contain("\"changed_files\":4");
        File.ReadAllText(Path.Combine(_tempDir, "a.cs")).Should().Contain("// (c) 2026");
        File.ReadAllText(Path.Combine(_tempDir, "docs", "d.md")).Should().Contain("// (c) 2026");
    }

    [Fact]
    public async Task GuardMismatch_WritesNothing()
    {
        string result = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "// header",
            ["repl"] = "// (c) 2026",
            ["expected_count"] = 2,
        });

        result.Should().Contain("\"applied\":false");
        result.Should().Contain("\"matching_files\":4");
        File.ReadAllText(Path.Combine(_tempDir, "a.cs")).Should().Contain("// header");
    }

    [Fact]
    public async Task DryRun_ReportsWithoutWriting()
    {
        string result = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "class ",
            ["repl"] = "public class ",
            ["expected_count"] = 2,
            ["dry_run"] = true,
        });

        result.Should().Contain("\"dry_run\":true");
        File.ReadAllText(Path.Combine(_tempDir, "a.cs")).Should().Contain("class A");
        File.ReadAllText(Path.Combine(_tempDir, "a.cs")).Should().NotContain("public class");
    }

    [Fact]
    public async Task IncludeGlob_LimitsFiles()
    {
        string result = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "// header",
            ["repl"] = "// (c) 2026",
            ["expected_count"] = 1,
            ["paths_include_glob"] = "*.md",
        });

        result.Should().Contain("\"changed_files\":1");
        File.ReadAllText(Path.Combine(_tempDir, "docs", "d.md")).Should().Contain("// (c) 2026");
        File.ReadAllText(Path.Combine(_tempDir, "a.cs")).Should().Contain("// header");
    }

    [Fact]
    public async Task AmbiguousOccurrencesInsideOneFile_AreReportedAndNothingIsWritten()
    {
        File.WriteAllText(Path.Combine(_tempDir, "e.cs"), "x\nx\n");

        string result = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "x",
            ["repl"] = "y",
            ["expected_count"] = 5,
        });

        result.Should().Contain("\"applied\":false");
        result.Should().Contain("e.cs");
        File.ReadAllText(Path.Combine(_tempDir, "e.cs")).Should().Be("x\nx\n");
    }

    [Fact]
    public async Task RegexMode_ReplacesWithBackreference()
    {
        File.WriteAllText(Path.Combine(_tempDir, "f.cs"), "var value = 42;\n");

        string result = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "var (\\w+) = (\\d+);",
            ["repl"] = "var $1 = $2; // number",
            ["mode"] = "regex",
            ["expected_count"] = 1,
        });

        result.Should().Contain("\"changed_files\":1");
        File.ReadAllText(Path.Combine(_tempDir, "f.cs")).Should().Contain("// number");
    }

    [Fact]
    public async Task DryRun_ReturnsOccurrenceIds()
    {
        string result = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "// header",
            ["repl"] = "// (c) 2026",
            ["dry_run"] = true,
        });

        result.Should().Contain("\"dry_run\":true");
        result.Should().Contain("\"total\":4");
        result.Should().Contain("\"id\":\"a.cs:0:0:");
    }

    [Fact]
    public async Task OccurrenceIds_ApplyOnlySelected()
    {
        string dryRun = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "// header",
            ["repl"] = "// (c) 2026",
            ["dry_run"] = true,
        });

        string result = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "// header",
            ["repl"] = "// (c) 2026",
            ["occurrence_ids"] = new List<string> { IdOf(dryRun, "a.cs") },
        });

        result.Should().Contain("\"applied\":true");
        result.Should().Contain("\"changed_files\":1");
        File.ReadAllText(Path.Combine(_tempDir, "a.cs")).Should().Contain("// (c) 2026");
        File.ReadAllText(Path.Combine(_tempDir, "b.cs")).Should().Contain("// header");
    }

    [Fact]
    public async Task StaleOccurrenceId_WritesNothing()
    {
        string dryRun = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "// header",
            ["repl"] = "// (c) 2026",
            ["dry_run"] = true,
        });

        // The file changed between the dry run and the selection: the id must be refused.
        File.WriteAllText(Path.Combine(_tempDir, "a.cs"), "// something else\nclass A { }\n");

        string result = await CallAsync(new Dictionary<string, object?>
        {
            ["needle"] = "// header",
            ["repl"] = "// (c) 2026",
            ["occurrence_ids"] = new List<string> { IdOf(dryRun, "a.cs") },
        });

        result.Should().Contain("\"applied\":false");
        result.Should().Contain("stale_ids");
        File.ReadAllText(Path.Combine(_tempDir, "b.cs")).Should().Contain("// header");
        File.ReadAllText(Path.Combine(_tempDir, "a.cs")).Should().Contain("// something else");
    }

    private static string IdOf(string dryRunJson, string file)
    {
        using var document = JsonDocument.Parse(dryRunJson);
        return document.RootElement.GetProperty("occurrences").EnumerateArray()
            .First(item => item.GetProperty("file").GetString() == file)
            .GetProperty("id").GetString()!;
    }
}
