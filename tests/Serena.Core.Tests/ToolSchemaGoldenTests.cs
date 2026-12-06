// Copyright © 2026 Usik Pavel
// Золотые схемы: набор инструментов клона и параметры ключевых — расхождение ловится тестом (задача 208.5).

using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Serena.Core.Agent;
using Serena.Core.Config;
using Serena.Core.Tools;
using Serena.Lsp.LanguageServers;

namespace Serena.Core.Tests;

public class ToolSchemaGoldenTests
{
    private static ToolRegistry BuildRegistry()
    {
        var loggerFactory = NullLoggerFactory.Instance;
        var config = new SerenaConfig(NullLogger<SerenaConfig>.Instance);
        var agent = new SerenaAgent(config, new LanguageServerRegistry(), loggerFactory);
        return Serena.Mcp.Program.BuildToolRegistry(agent, loggerFactory);
    }

    [Fact]
    public void ToolNames_MatchGoldenList()
    {
        string[] expected =
        [
            "activate_project", "apply_edits", "check_onboarding_performed", "clear_active_solution", "create_text_file",
            "delete_lines", "delete_memory", "edit_memory", "execute_shell_command", "find_declaration",
            "find_file",             "find_implementations", "find_occurrences", "find_referencing_symbols", "find_symbol",
            "get_current_config", "get_diagnostics_for_symbol", "get_file_diagnostics",
            "get_language_server_status", "get_symbols_overview", "initial_instructions", "insert_after_symbol",
            "insert_at_line", "insert_before_symbol", "kill_language_server", "list_dir", "list_memories",
            "list_queryable_projects", "onboarding", "query_project", "read_file", "read_memory",
            "remove_project", "rename_memory", "rename_symbol", "replace_content", "replace_in_files",
            "replace_lines", "replace_symbol_body", "restart_language_server", "safe_delete_symbol",
            "search_for_pattern", "set_active_solution", "warm_language_server", "write_memory",
        ];

        BuildRegistry().Names.OrderBy(name => name, StringComparer.Ordinal)
            .Should().Equal(expected);
    }

    [Fact]
    public void LineTools_UseOneBasedCanonicalParameters()
    {
        ToolRegistry registry = BuildRegistry();

        ParameterNames(registry, "delete_lines").Should().Equal("relative_path", "start_line", "end_line");
        ParameterNames(registry, "insert_at_line").Should().Equal("relative_path", "line_number", "content");
        ParameterNames(registry, "replace_lines").Should().Equal("relative_path", "start_line", "end_line", "new_content");
    }

    [Fact]
    public void ProjectAndDiagnosticsTools_UseCanonicalParameters()
    {
        ToolRegistry registry = BuildRegistry();

        ParameterNames(registry, "query_project")
            .Should().Equal("project_name", "project", "tool_name", "tool_params_json", "tool_params");
        ParameterNames(registry, "remove_project").Should().Equal("project_name", "project");
        ParameterNames(registry, "get_file_diagnostics")
            .Should().Equal("relative_path", "min_severity", "max_answer_chars");
        ParameterNames(registry, "replace_in_files").Should().Equal(
            "needle", "repl", "expected_count", "mode", "relative_path", "paths_include_glob",
            "paths_exclude_glob", "allow_multiple_occurrences", "dry_run", "occurrence_ids", "max_answer_chars");
    }

    [Fact]
    public void SymbolNavigationTools_UseCanonicalParameters()
    {
        ToolRegistry registry = BuildRegistry();

        ParameterNames(registry, "find_implementations").Should().Equal("name_path", "relative_path", "max_answer_chars");
        ParameterNames(registry, "find_declaration")
            .Should().Equal("name_path", "relative_path", "include_body", "max_answer_chars");
        ParameterNames(registry, "get_diagnostics_for_symbol").Should()
            .Equal("name_path", "relative_path", "min_severity", "check_symbol_references", "max_answer_chars");
    }

    private static IEnumerable<string> ParameterNames(ToolRegistry registry, string toolName) =>
        registry.Get(toolName)!.Parameters.Select(parameter => parameter.Name);
}
