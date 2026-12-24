# Upstream: Serena.DotNet

This repository is a fork of [d-german/serena-dotnet](https://github.com/d-german/serena-dotnet), renamed to `serena-mcp-proxy`. The upstream project is an independent .NET implementation of the Serena tool surface, inspired by [oraios/serena](https://github.com/oraios/serena); it is not a fork of the Python project.

| Item | Value |
|---|---|
| Upstream repository | https://github.com/d-german/serena-dotnet |
| Base version | 0.7.2, tag `v0.7.2`, commit `8d5b3ae` |
| Upstream license | MIT (Damon German) |
| Our additions | `proxy/` (this tool), embedded backend packaging, and the fork delta below |

## Fork delta on top of 0.7.2

| Area | What we add | Why |
|---|---|---|
| HTTP transport | `serve --transport streamable-http --port` | one shared instance for several agents |
| Razor | `.razor` files in the C# server, component class in the outline, links | Razor projects |
| Symbol navigation | `find_implementations`, `find_declaration`, `get_diagnostics_for_symbol` | agent navigation |
| Bulk edit | `replace_in_files` with `expected_count`, `dry_run`, occurrence ids | safe mass replacements |
| Tool contract | defaults and aliases (`project_name`, `tool_params_json`), rename/delete in `Partial` | fewer failed calls |
| Small fixes | invariant `uptime`, `MessagePack` pin | stability |
| On-demand occurrence index | `find_occurrences` builds the occurrence table on its first call in a project with no index (C# parser outlines, no language server) | fresh worktrees work without `project index` |

Upstream features we rely on and do not duplicate: `get_file_diagnostics`, `apply_edits`, `find_occurrences`, parser-based C# outlines, the SQLite symbol cache, the project file watcher, and `SERENA_CSHARP_SOLUTIONS`.

## Updating to a new upstream version

1. Fetch the upstream tag and rebase the proxy commits onto it; resolve conflicts in `Serena.Mcp/Program.cs` and the tool files.
2. `dotnet build Serena.slnx -c Release`; run the fast proxy tests and the upstream test suite.
3. `dotnet pack proxy/SerenaMcpProxy/SerenaMcpProxy.csproj -c Release` and verify `tools/net11.0/any/backend/` in the package.
4. Bump `<Version>` and `CHANGELOG.md`; record the new base commit in this file.

## Licensing

The backend keeps the upstream MIT license and copyright. The original Serena (oraios/serena) is not included in this repository; if you combine this tool with it, the GPL-3.0-or-later terms of the Serena application apply to that combination.
