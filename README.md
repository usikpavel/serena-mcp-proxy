# serena-mcp-proxy

<!-- mcp-name: io.github.usikpavel/serena-mcp-proxy -->

**English** | [Русский](README.ru.md)

A small proxy for [Serena.DotNet](https://github.com/d-german/serena-dotnet). It keeps one Serena running per project (or worktree), lets many MCP clients share it, and can show, stop and restart those processes.

> **Status: 0.1.0-preview.1.** Windows only for now. Commands and tool names may change before 1.0.

Serena is the original project by Oraios AI: [oraios/serena](https://github.com/oraios/serena). This project is not part of it. The package includes [Serena.DotNet](https://github.com/d-german/serena-dotnet) 0.7.2 (MIT) — a separate .NET version of Serena, not a fork of the Python code.

## Why a proxy

Every MCP client starts its own server process. Without a proxy, every client starts its own Serena — a heavy process with the C# compiler service (Roslyn) and language servers. Several clients on one project mean several copies: more memory, slower start.

The proxy keeps one Serena per project (or worktree). The `root` argument of each call says which one gets the request.

- many clients and agents share one Serena per folder;
- the first start happens once; later calls go to the already warm process;
- the proxy starts processes itself and stops them when it exits (Windows job object);
- `serena_health` answers whether the process for a folder is ready or still starting.

## How it differs from SerenaPool

[SerenaPool](https://github.com/QyQj/serena-pool) solves a similar problem: one Serena per project for many MCP clients. The difference is in the backend, the interface and the transport.

| | serena-mcp-proxy | SerenaPool |
|---|---|---|
| Serena backend | Serena.DotNet (C#), built into the package; no Python or `uv` | Python Serena; `serena` and `uv` must be in `PATH` |
| What a client gets | Serena's own tools, passed through unchanged | an isolated Serena REPL session per caller |
| MCP transport | stdio or streamable HTTP; one HTTP proxy serves many agents | stdio for MCP clients; HTTP is used by its dashboard |
| Routing | `root` in every call; one proxy can serve several worktrees | a lease per `workdir` inside one pool |
| Platforms | Windows (MVP) | Windows, Linux, macOS |

In short: SerenaPool shares Python REPL workers. This project exposes the backend's own tools on a .NET stack and can serve many agents through one HTTP proxy.

## Why the .NET backend

The proxy does not drive the Python Serena. It includes [Serena.DotNet](https://github.com/d-german/serena-dotnet), a .NET version of the same tools for AI agents. This is part of the product, not a hidden detail:

- **One runtime.** Proxy and backend are C#/.NET. There is no Python, `uv` or `uvx` to install and no Python process to run.
- **Fewer processes, less memory.** One backend process serves every client and every call for a folder. You do not get one Python server (and the language servers it starts) per client.
- **Faster start and calls.** Nothing has to start a Python interpreter and its packages. Requests stay inside one set of processes. Roslyn and .NET are the natural stack for C#.
- **One language to manage.** Starting, finding and stopping processes (WMI, Windows job objects, `taskkill`), HTTP, logs and tools are written in the same language as the backend. The proxy can manage it directly and grow without a second toolchain.
- **One protocol, no plan B.** The proxy speaks MCP to clients and MCP over HTTP to the backend. There are no other backends and no reduced modes.

The original Serena ([oraios/serena](https://github.com/oraios/serena), Python) is still the most mature version. Use it when you need breadth. This project is for the .NET-first case.

## Requirements

- Windows 10 or 11. The first version uses Windows tools for process management: WMI, job objects and `taskkill`.
- .NET 10 SDK for `dnx`, or the .NET 10 runtime for a `dotnet tool` install.

*The backend is inside the package. You do not install Serena separately, and you do not need Python, `uv` or `uvx`.*

## Install

Three ways to run the same tool. The program and the backend inside it are the same; only versioning and launch differ.

| Mode | Command | Where the version is fixed | When it fits |
|---|---|---|---|
| `dnx` (one-off) | `dnx SerenaMcpProxy@0.1.0-preview.1 --yes` | in the command / MCP config | MCP clients that can run `dnx`; no install step |
| Global tool | `dotnet tool install -g SerenaMcpProxy --version 0.1.0-preview.1` | on the machine | one version for every project on the machine; `serena-mcp-proxy` on PATH |
| Local tool | `dotnet tool install SerenaMcpProxy --version 0.1.0-preview.1` with a tool manifest | in the repository | the version is fixed in git and restored by `dotnet tool restore`; run with `dotnet tool run serena-mcp-proxy` |

All three download the same NuGet package (with `tools/net10.0/any/backend/`) and run the same command. Nothing here needs a global install or machine-wide state.

One-off run with `dnx` (no global install):

```bash
dnx SerenaMcpProxy@0.1.0-preview.1 --yes
```

Global tool:

```bash
dotnet tool install -g SerenaMcpProxy --version 0.1.0-preview.1
serena-mcp-proxy --help
```

Local tool with a manifest:

```bash
dotnet new tool-manifest # if the repository has no .config/dotnet-tools.json yet
dotnet tool install SerenaMcpProxy --version 0.1.0-preview.1
dotnet tool restore
```

With a local tool, the MCP client runs `dotnet tool run serena-mcp-proxy` from the repository folder. It can also use the full path to the local tool launcher.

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

The proxy asks the client which folders it has open (`roots/list`). If there is no answer, it uses `SERENA_PROXY_DEFAULT_ROOT`.

### Streamable HTTP: one proxy, many agents

Start the proxy once (for example, from a VS Code task). Then point every client to it:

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

In HTTP mode the default root is only a fallback. **Every `tools/call` must carry `root`** — the project or worktree folder, not a file. The proxy starts or finds the process for that folder, so one proxy serves several worktrees:

```json
{ "name": "find_symbol", "arguments": { "root": "D:\\work\\my-repo", "name_path_pattern": "MyClass" } }
```

Without `root` the proxy refuses the call and says what to pass. The first call in a new folder may answer "the instance is still starting - retry the call". Wait a few seconds and repeat, or call `serena_health` first.

`--solution` is optional. Without it the backend finds the solution in the root. Pass it when the folder has several solutions or you need a fixed C# scope.

## Commands

| Command | What it does |
|---|---|
| `serena-mcp-proxy status [--json]` | Running processes: port, pid, memory, whether the process holds its port, folder. `--json` is the stable machine format. |
| `serena-mcp-proxy ensure <root>` | Start a process for a folder (warm-up); prints the port. |
| `serena-mcp-proxy stop <root>` | Stop the process for a folder. |
| `serena-mcp-proxy stop --all` | Stop every running process on the machine. |
| `serena-mcp-proxy restart <root>` | Stop and start again — reloads the project model after a build. |
| `serena-mcp-proxy prune [--dry-run] [--config <file>]` | Remove folders that no longer exist from `~/.serena/serena_config.yml` and stop their processes. |
| `serena-mcp-proxy nudge [--port 9181] [--config <file>]` | Change the `url` in `.comate/mcp.json` and back, so the Comate client reconnects. |

## Options

| Option | Default | Meaning |
|---|---|---|
| `--transport` | `stdio` | `stdio` or `http`. |
| `--port` | `9181` | Port for HTTP. |
| `--first-port` | `9182` | First port for the process pool. |
| `--root` | current folder | Default folder (fallback: `SERENA_PROXY_DEFAULT_ROOT`). |
| `--backend-exe` | `backend/serena.exe` next to the proxy | For development: use a local Serena build instead of the one in the package. |
| `--solution` | none | C# solution scope, passed as `SERENA_CSHARP_SOLUTIONS`. A relative path is taken from each folder; several paths are separated by `;`. |
| `--self-nudge` | `on` | In HTTP mode, change the Comate `url` if the client did not arrive after start. |

Environment: `SERENA_PROXY_LOG` changes the proxy log path; `SERENA_PROXY_DEFAULT_ROOT` sets the default folder.

Logs: `%LOCALAPPDATA%\serena-mcp-proxy\logs` (process logs in `instances`).

## How it works

- **Pool.** The key is the full folder path; the value is a client to the running process. Calls for one folder share the process; different folders do not interfere.
- **Transports.** stdio: every client starts its own proxy; the session folder comes from `roots/list`. HTTP: one process serves every client; the `Mcp-Session-Id` header only separates request ids; every call is routed by its own `root`.
- **Lifecycle.** In HTTP mode the proxy joins an anonymous Windows job object. Its processes (and their child processes) die with the proxy, even on a hard kill. `stop` and `restart` work from the command line too.
- **Tool list.** The list of Serena tools is read once and kept in memory. The proxy adds `root` to every tool schema and adds its own `serena_health`.
- **Cancellation.** `notifications/cancelled` cancels the matching request to Serena.
- **Errors.** A missing or wrong `root`, arguments that are not an object, and typos in a tool name get a clear proxy message. A path from another folder gets a note in the answer.

## Build from source

```bash
dotnet build Serena.slnx -c Release
dotnet test proxy/SerenaMcpProxy.Tests/SerenaMcpProxy.Tests.csproj -c Release --filter "Category!=Slow"
dotnet pack proxy/SerenaMcpProxy/SerenaMcpProxy.csproj -c Release -o artifacts
```

The `dotnet pack` step builds `Serena.Cli` and puts it under `tools/net10.0/any/backend/`. The name `Serena.slnx` comes from the upstream Serena.DotNet solution; it builds the backend and the proxy together.

## Scope and limitations

- Windows only. Linux and macOS are not supported yet.
- One backend: Serena.DotNet inside the package. `--backend-exe` is for development, not a second supported backend.
- The proxy manages processes on the local machine. It is not a hosted or multi-user service.
- `0.x` preview: command output and tool names may change.

## Related projects

- [oraios/serena](https://github.com/oraios/serena) — the original Serena (Python; the app is GPL-3.0-or-later, SolidLSP is MIT).
- [d-german/serena-dotnet](https://github.com/d-german/serena-dotnet) — the .NET Serena backend inside this package (MIT).
- [SerenaPool](https://github.com/QyQj/serena-pool) — a similar project: shares Python Serena REPL workers between MCP clients (MIT).

## License

MIT. The backend inside the package is MIT (Damon German) and keeps its copyright. See [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Upstream history and rebase notes: [UPSTREAM.md](UPSTREAM.md).
