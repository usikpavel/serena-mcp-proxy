# serena-mcp-proxy

<!-- mcp-name: io.github.usikpavel/serena-mcp-proxy -->

**English** | [Русский](README.ru.md)

An MCP proxy and instance manager for [Serena.DotNet](https://github.com/d-german/serena-dotnet): one Serena instance per project or worktree, stdio and streamable HTTP transports, and commands to inspect, stop and restart instances.

> **Status: 0.1.0-preview.1.** Windows-only MVP. The CLI and the tool surface may change before 1.0.

Serena itself is [oraios/serena](https://github.com/oraios/serena) by Oraios AI. This project is not affiliated with Oraios AI. The backend embedded in the package is [Serena.DotNet](https://github.com/d-german/serena-dotnet) 0.7.2 (MIT), an independent .NET reimplementation inspired by oraios/serena — not a fork of the Python project.

## Why a proxy

Every MCP client starts its own server process. Without a proxy that means every client starts its own Serena — a heavy process with Roslyn and language servers. Several clients on one project mean several copies, each using memory and starting slowly.

The proxy keeps it simple: one Serena per project (or worktree), and the `root` argument of each call decides which one gets the request.

- several clients and agents share one Serena per directory;
- the first start happens once, and later calls go to the already warm instance;
- the proxy starts instances itself and stops them when it exits (Windows job object);
- `serena_health` says whether the instance for a directory is ready or still starting.

## Why the .NET backend

The proxy does not drive the Python Serena: it embeds [Serena.DotNet](https://github.com/d-german/serena-dotnet), a .NET implementation of the same agent-facing tool surface. This choice is part of the product, not an implementation detail:

- **One runtime.** The proxy and the backend are C#/.NET; there is no Python, `uv` or `uvx` in the install or in the process tree.
- **Fewer processes, less memory.** One backend instance is shared by every client and every call for a root, instead of one Python server (plus its language-server children) per client.
- **Faster start and calls.** The C# path does not pay for a Python interpreter and a package environment, and the calls stay inside one process pool; Roslyn and the .NET runtime are the native stack for C#.
- **One language to manage.** Instance lifecycle (WMI process scan, Windows job objects, `taskkill`), HTTP transport, logging and tooling are written in the same language as the backend, so the proxy manages it directly and can grow without a second ecosystem.
- **One protocol, no fallbacks.** The proxy speaks MCP to clients and MCP over streamable HTTP to the backend; there are no alternate backends or degraded modes.

The original Serena ([oraios/serena](https://github.com/oraios/serena), Python) remains the reference implementation; use it for breadth and maturity. This project targets the .NET-first case.

## Requirements

- Windows 10 or 11 (the MVP uses WMI, job objects and `taskkill`).
- .NET 10 SDK for `dnx`, or the .NET 10 runtime for a `dotnet tool` install.

*The backend is embedded: there is no separate Serena install, no Python, `uv` or `uvx`.*

## Install

Three ways to run the same tool; the binary and the embedded backend are identical, only versioning and launch differ.

| Mode | Command | Version pinned by | Best for |
|---|---|---|---|
| `dnx` (one-off) | `dnx SerenaMcpProxy@0.1.0-preview.1 --yes` | the command / MCP config | MCP clients that can run `dnx`; no install step |
| Global tool | `dotnet tool install -g SerenaMcpProxy --version 0.1.0-preview.1` | the machine | one version for every project on the machine; `serena-mcp-proxy` on PATH |
| Local tool | `dotnet tool install SerenaMcpProxy --version 0.1.0-preview.1` with a tool manifest | the repository | version pinned in git and reproduced by `dotnet tool restore`; run with `dotnet tool run serena-mcp-proxy` |

All three resolve the same NuGet package (with `tools/net10.0/any/backend/`) and run the same command. The tool is not global-only: nothing in it requires a global install or machine-wide state.

One-off run with `dnx` (no global install):

```bash
dnx SerenaMcpProxy@0.1.0-preview.1 --yes
```

Global tool:

```bash
dotnet tool install -g SerenaMcpProxy --version 0.1.0-preview.1
serena-mcp-proxy --help
```

As a local tool, add it to a manifest and restore:

```bash
dotnet new tool-manifest # if the repository has no .config/dotnet-tools.json yet
dotnet tool install SerenaMcpProxy --version 0.1.0-preview.1
dotnet tool restore
```

With a local tool, the MCP client starts `dotnet tool run serena-mcp-proxy` with the repository as the working directory (or uses the absolute path to the local tool shim).

## MCP client configuration

### stdio: one proxy process per client

```json
{
  "mcpServers": {
    "serena": {
      "command": "dnx",
      "args": ["SerenaMcpProxy@0.1.0-preview.1", "--yes"],
      "env": { "SERENA_PROXY_DEFAULT_ROOT": "D:\\work\\my-repo" }
    }
  }
}
```

The proxy asks the client for its roots (`roots/list`); `SERENA_PROXY_DEFAULT_ROOT` is the fallback.

### Streamable HTTP: one proxy, many agents

Start the proxy once (for example, from a VS Code task) and point every client at it:

```bash
serena-mcp-proxy --transport http --port 9181 --root "D:\work\my-repo"
```

```json
{
  "mcpServers": {
    "serena": { "type": "streamableHttp", "url": "http://localhost:9181/mcp" }
  }
}
```

Diagnostics without calling Serena: `http://localhost:9181/health`.

## The root argument

In HTTP mode the default root is only a fallback. **Every `tools/call` must carry `root`** — the project or worktree root, not a file path. The proxy starts or finds the instance for that root, so one proxy serves several worktrees:

```json
{ "name": "find_symbol", "arguments": { "root": "D:\\work\\my-repo", "name_path_pattern": "MyClass" } }
```

Without `root` the proxy refuses the call and explains what to pass. The first call in a new root may answer "the instance is still starting - retry the call"; repeat it after a few seconds, or call `serena_health` first.

`--solution` is optional. Without it the backend discovers the solution in the root; pass it when the root contains several solutions or you need a fixed C# scope.

## Commands

| Command | What it does |
|---|---|
| `serena-mcp-proxy status [--json]` | Live instances: port, pid, memory, whether the port is held, root. `--json` is the stable machine contract. |
| `serena-mcp-proxy ensure <root>` | Start an instance for a root (warm-up); prints the port. |
| `serena-mcp-proxy stop <root>` | Stop the instance of a root. |
| `serena-mcp-proxy stop --all` | Stop every live instance on the machine. |
| `serena-mcp-proxy restart <root>` | Stop and start again — reloads the project model after a build. |
| `serena-mcp-proxy prune [--dry-run] [--config <file>]` | Remove paths that no longer exist from `~/.serena/serena_config.yml` and stop their instances. |
| `serena-mcp-proxy nudge [--port 9181] [--config <file>]` | Toggle the `url` in `.comate/mcp.json` so that the Comate client reconnects. |

## Options

| Option | Default | Meaning |
|---|---|---|
| `--transport` | `stdio` | `stdio` or `http`. |
| `--port` | `9181` | Port of the HTTP transport. |
| `--first-port` | `9182` | First port of the instance pool. |
| `--root` | current directory | Default root (fallback: `SERENA_PROXY_DEFAULT_ROOT`). |
| `--backend-exe` | `backend/serena.exe` next to the proxy | Development builds: use a local Serena build instead of the embedded one. |
| `--solution` | none | C# solution scope passed as `SERENA_CSHARP_SOLUTIONS`; a relative path is resolved against each instance root, several paths are separated by `;`. |
| `--self-nudge` | `on` | In HTTP mode, toggle the Comate config url when the client did not arrive after start. |

Environment: `SERENA_PROXY_LOG` overrides the proxy log path; `SERENA_PROXY_DEFAULT_ROOT` sets the default root.

Logs: `%LOCALAPPDATA%\serena-mcp-proxy\logs` (instance logs under `instances`).

## How it works

- **Pool.** The key is the normalized root path; the value is a client to the running instance. Calls for the same root share the instance, different trees do not interfere.
- **Transports.** stdio: every client starts its own proxy and the session root comes from `roots/list`. HTTP: one process serves every client; the `Mcp-Session-Id` header only namespaces request ids, and every call is routed by its own `root`.
- **Lifecycle.** In HTTP mode the proxy joins an anonymous Windows job object, so its instances (and their child processes) die with the proxy, even on a hard kill. `stop` and `restart` also work from the CLI.
- **Tool list.** The Serena `tools/list` snapshot is taken once and served from memory; the proxy adds `root` to every schema and its own `serena_health` tool.
- **Cancellation.** `notifications/cancelled` cancels the matching `HttpClient` request to Serena.
- **Protocol errors.** A missing or mistyped `root`, arguments that are not an object, and tool-name typos get a clear proxy message; a path from another tree gets a note in the answer.

## Build from source

```bash
dotnet build Serena.slnx -c Release
dotnet test proxy/SerenaMcpProxy.Tests/SerenaMcpProxy.Tests.csproj -c Release --filter "Category!=Slow"
dotnet pack proxy/SerenaMcpProxy/SerenaMcpProxy.csproj -c Release -o artifacts
```

The `dotnet pack` step publishes `Serena.Cli` and embeds it under `tools/net10.0/any/backend/`. The `Serena.slnx` name is inherited from the upstream Serena.DotNet solution; it builds the backend and the proxy together.

## Scope and limitations

- Windows-only; Linux and macOS are not supported yet.
- One backend: the embedded Serena.DotNet. `--backend-exe` exists for development, not as a second supported backend.
- The proxy manages processes on the local machine; it is not a hosted or multi-user service.
- `0.x` preview: command output and tool schemas may change.

## Related projects

- [oraios/serena](https://github.com/oraios/serena) — the original Serena (Python; the application is GPL-3.0-or-later, SolidLSP is MIT).
- [d-german/serena-dotnet](https://github.com/d-german/serena-dotnet) — the .NET Serena backend this package embeds (MIT).
- [SerenaPool](https://github.com/QyQj/serena-pool) — a kindred project: one Serena instance per project for MCP clients.

## License

MIT. The embedded backend is MIT (Damon German) and keeps its copyright; see [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Upstream provenance and rebase notes: [UPSTREAM.md](UPSTREAM.md).
