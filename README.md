![serena-mcp-proxy](assets/serena-banner.png)

![Serena MCP Proxy in the issue-worktree flow: tasks, worktrees, git branches and one proxy for every task tree](assets/layout.svg)

# serena-mcp-proxy

<!-- mcp-name: io.github.usikpavel/serena-mcp-proxy -->

[![nuget](https://img.shields.io/nuget/vpre/SerenaMcpProxy)](https://www.nuget.org/packages/SerenaMcpProxy)
![OS](https://img.shields.io/badge/OS-Windows%20%7C%20Linux-blue)
[![license](https://img.shields.io/badge/license-MIT-green)](LICENSE)
[![backend](https://img.shields.io/badge/Serena.DotNet-0.7.2-orange)](https://github.com/d-german/serena-dotnet)

**English** | [Русский](README.ru.md)

A small proxy for [Serena.DotNet](https://github.com/d-german/serena-dotnet). It keeps one Serena running per project (or worktree), lets many MCP clients share it, and can show, stop and restart those processes.

> **Status: 0.1.6.** Windows 10/11 and Linux x64. 0.x releases may still change commands and tool names before 1.0.

Serena is the original project by Oraios AI: [oraios/serena](https://github.com/oraios/serena). This project is not part of it. The package includes [Serena.DotNet](https://github.com/d-german/serena-dotnet) 0.7.2 (MIT) — a separate .NET version of Serena, not a fork of the Python code. The tool is used by [Solo .NET Harness](https://github.com/usikpavel/solo-dotnet-harness) — a repository workplace for a solo .NET developer.

## What is serena-mcp-proxy?

serena-mcp-proxy sits between MCP clients and Serena.DotNet: clients send their calls to one proxy, and
the proxy routes each call by its `root` to one shared Serena process for that folder.

Every MCP client starts its own server process. Without a proxy, every client starts its own Serena — a heavy process with the C# compiler service (Roslyn) and language servers. Several clients on one project mean several copies: more memory, slower start.

The `root` argument of each call says which folder gets the request.

- many clients and agents share one Serena per folder;
- the first start happens once; later calls go to the already warm process;
- the proxy starts processes itself and stops them when it exits (KillOnParentExit: job object on Windows, PR_SET_PDEATHSIG on Linux);
- `serena_health` answers whether the process for a folder is ready or still starting.

A similar problem is solved by [SerenaPool](https://github.com/QyQj/serena-pool): it shares Python Serena REPL workers between clients. Our proxy works differently: it gives clients Serena's own tools on a .NET backend and can serve many agents through one HTTP proxy.

## Why the .NET backend

The proxy does not drive the Python Serena. It includes [Serena.DotNet](https://github.com/d-german/serena-dotnet), a .NET version of the same tools for AI agents. This is part of the product, not a hidden detail:

- **One runtime.** Proxy and backend are C#/.NET. There is no Python, `uv` or `uvx` to install and no Python process to run.
- **Fewer processes, less memory.** One backend process serves every client of a folder; the Python setup starts a server and its language servers for each client.
- **Faster start and calls.** Nothing has to start a Python interpreter and its packages; Roslyn and .NET are the natural stack for C#.
- **One language to manage.** Process management, HTTP, logs and tools are written in the same language as the backend.

The original Serena ([oraios/serena](https://github.com/oraios/serena), Python) is still the most mature version. Use it when you need breadth. This project is for the .NET-first case.

## Requirements and limitations

- Windows 10/11 or Linux x64. Process management uses .NET 11 APIs; the per-user instance registry replaces WMI.
- .NET 11 SDK: it provides both `dnx` and the `dotnet tool` commands.
- macOS is not supported: .NET 11 `KillOnParentExit` has no macOS implementation, so instances cannot be guaranteed to die with the proxy.
- The backend is inside the package: Serena.DotNet. No separate Serena install; `--backend-exe` is for development, not a second supported backend.
- Local machine only: the proxy manages local processes and is not a hosted or multi-user service.

## Installation

All three modes run the same NuGet package with the same backend inside; only versioning and launch differ.

### dnx (one-off)

```bash
dnx SerenaMcpProxy@0.1.2 --yes
```

No install step. The version is fixed in the command or in the MCP client config.

### Global tool

```bash
dotnet tool install -g SerenaMcpProxy --version 0.1.2
```

One version for every project on the machine; the `serena-mcp-proxy` command appears on PATH.

### Local tool

```bash
dotnet new tool-manifest # once per repository
dotnet tool install SerenaMcpProxy --version 0.1.2
dotnet tool restore # after a clone
```

The version is fixed in the repository and restored by `dotnet tool restore`. The client runs `dotnet tool run serena-mcp-proxy` from the repository folder.

## MCP client configuration

### stdio: one proxy process per client

```json
{
  "mcpServers": {
    "serena": {
      "command": "dnx",
      "args": ["SerenaMcpProxy@0.1.2", "--yes"],
      "env": { "SERENA_PROXY_DEFAULT_ROOT": "D:\\work\\my-repo" }
    }
  }
}
```

The proxy asks the client which folders it has open (`roots/list`). If there is no answer, it uses `SERENA_PROXY_DEFAULT_ROOT`.

The example uses `dnx`. With a global tool, set `command` to `serena-mcp-proxy`. With a local tool, set `command` to `dotnet` and `args` to `["tool", "run", "serena-mcp-proxy"]`.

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

Every tool schema marks `root` as required. Without `root` the proxy refuses the call, names the arguments that arrived, and says what to pass. The first call in a new folder may answer "the instance is still starting - retry the call". Wait a few seconds and repeat, or call `serena_health` first.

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
| `--solution` | none | C# solution scope, passed as `SERENA_CSHARP_SOLUTIONS`. Pass it when the folder has several solutions or you need a fixed scope. A relative path is taken from each folder; several paths are separated by `;`. |
| `--self-nudge` | `on` | In HTTP mode, change the Comate `url` if the client did not arrive after start. |

Environment: `SERENA_PROXY_LOG` changes the proxy log path; `SERENA_PROXY_DEFAULT_ROOT` sets the default folder.

Logs: `%LOCALAPPDATA%\serena-mcp-proxy\logs` (process logs in `instances`).

## How it works

- **Pool.** The key is the full folder path; the value is a client to the running process. Calls for one folder share the process; different folders do not interfere.
- **Transports.** stdio: every client starts its own proxy; the session folder comes from `roots/list`. HTTP: one process serves every client; every call is routed by its own `root`.
- **Lifecycle.** Server-started instances use `KillOnParentExit`: a job object on Windows, `PR_SET_PDEATHSIG` on Linux. Language servers get the same flag. They die with the proxy, even on a hard kill. `stop` and `restart` work from the command line too.
- **Tools.** The list of Serena tools is read once and kept in memory. The proxy adds `root` to every tool schema and adds its own `serena_health`.
- **Cancellation and errors.** `notifications/cancelled` cancels the matching request. A missing or wrong `root`, arguments that are not an object, and typos in a tool name get a clear proxy message. A path from another folder gets a note in the answer.

## Build from source

```bash
dotnet build Serena.slnx -c Release
dotnet test proxy/SerenaMcpProxy.Tests/SerenaMcpProxy.Tests.csproj -c Release --filter "Category!=Slow"
dotnet pack proxy/SerenaMcpProxy/SerenaMcpProxy.csproj -c Release -o artifacts
```

The `dotnet pack` step builds `Serena.Cli` and puts it under `tools/net11.0/any/backend/`. Slow tests, package checks and platform details: [BUILD.md](BUILD.md).

## License

MIT. The backend inside the package is MIT (Damon German) and keeps its copyright. See [LICENSE](LICENSE) and [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Upstream history and rebase notes: [UPSTREAM.md](UPSTREAM.md).
