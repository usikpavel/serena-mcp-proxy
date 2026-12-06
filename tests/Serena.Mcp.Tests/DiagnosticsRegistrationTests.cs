// Copyright © 2026 Usik Pavel
using Microsoft.Extensions.Logging.Abstractions;
using Serena.Core.Agent;
using Serena.Core.Config;
using Serena.Core.Tools;
using Serena.Lsp.LanguageServers;

namespace Serena.Mcp.Tests;

/// <summary>
/// The diagnostics tool must be reachable through the MCP registry, not merely implemented:
/// a tool that is not registered is invisible to the agent.
/// </summary>
public class DiagnosticsRegistrationTests
{
    [Fact]
    public void BuildToolRegistry_RegistersGetFileDiagnostics()
    {
        var loggerFactory = NullLoggerFactory.Instance;
        var config = new SerenaConfig(NullLogger<SerenaConfig>.Instance);
        var agent = new SerenaAgent(config, new LanguageServerRegistry(), loggerFactory);

        var registry = Program.BuildToolRegistry(agent, loggerFactory);

        Assert.Contains("get_file_diagnostics", registry.Names);
    }
}
