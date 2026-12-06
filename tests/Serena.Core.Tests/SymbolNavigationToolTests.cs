// Copyright © 2026 Usik Pavel
// Схемы символьных инструментов: имена и обязательность параметров.

using FluentAssertions;
using Serena.Core.Agent;
using Serena.Core.Tools;

namespace Serena.Core.Tests;

public class SymbolNavigationToolTests
{
    [Fact]
    public void FindImplementationsTool_HasCanonicalParams()
    {
        var tool = new FindImplementationsTool(NullToolContext.Instance);

        tool.Name.Should().Be("find_implementations");
        tool.Parameters.Select(parameter => parameter.Name)
            .Should().Equal("name_path", "relative_path", "max_answer_chars");
    }

    [Fact]
    public void FindDeclarationTool_HasCanonicalParams()
    {
        var tool = new FindDeclarationTool(NullToolContext.Instance);

        tool.Name.Should().Be("find_declaration");
        tool.Parameters.Select(parameter => parameter.Name)
            .Should().Equal("name_path", "relative_path", "include_body", "max_answer_chars");
    }

    [Fact]
    public void GetDiagnosticsForSymbolTool_HasCanonicalParams()
    {
        var tool = new GetDiagnosticsForSymbolTool(NullToolContext.Instance);

        tool.Name.Should().Be("get_diagnostics_for_symbol");
        tool.Parameters.Select(parameter => parameter.Name)
            .Should().Equal("name_path", "relative_path", "min_severity", "check_symbol_references", "max_answer_chars");
    }
}
