# Changelog

All notable changes to this project are documented in this file. The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.1.6] - 2026-12-24

### Fixed

- `find_occurrences` in a fresh worktree (no `.serena` index yet) no longer fails with "no occurrence table": the first call builds the occurrence index from the source text, with C# outlines from the parser and no language server started. An index built before 0.6.0 without occurrence rows is backfilled from text; a project with no source files or a failed build returns the `search_for_pattern` workaround instead of the `serena-dotnet project index` command, which the proxy package does not install.

## [0.1.5] - 2026-12-23

### Fixed

- A second HTTP proxy start with the same log file and a busy port no longer fails with an unhandled `IOException`: the log is opened for sharing, the proxy reports `port <N> did not open` and exits without starting a Serena instance.

## [0.1.4] - 2026-12-23

### Fixed

- `YamlDotNet` is updated to 18.1.2: recursive node hashing could exhaust the stack (GHSA-r5w3-c3gf-w53h).
- The `FileWriteGate` retry now recognizes sharing violations on Unix as well (`EAGAIN`/`EWOULDBLOCK`), so transient file locks are handled the same way on Linux and on Windows.
- `search_for_pattern` and `replace_in_files`: glob filters support brace alternatives (`*.{cs,html,js,json}`), a glob without a directory matches the file name at any depth, and an invalid glob returns a clear error instead of an empty result.
- Proxy tool schemas list `root` as a required argument, and a call without `root` names the arguments that arrived and their size, so a large package is not mistaken for a truncation.

## [0.1.3] - 2026-12-08

### Changed

- The tool is published without a symbols package. NuGet.org rejects the `.snupkg` for the `tools/` layout ("pdb(s) for a corresponding dll(s) not found") even when PDB paths and GUIDs match the DLLs; the `.nupkg` no longer packs backend PDBs.

### Fixed

- `FileWriteGate` retries transient Windows sharing violations (antivirus or the indexer holding a freshly written file) with exponential backoff of about a second, so concurrent edits of different files no longer fail under load.

## [0.1.0] - 2026-12-08

### Changed

- .NET 11 baseline: `StartDetached`, `StandardOutputHandle`/`StandardErrorHandle` and `KillOnParentExit` replace `cmd start`, shell redirection and the Win32 job object.
- Language servers are started with `KillOnParentExit`, so they die with the backend even on a hard kill.
- Package path is `tools/net11.0/any/backend/`; .NET 11 SDK is required.
- Linux x64 support: a per-user instance registry replaces the WMI scan; the backend is started as `dotnet serena.dll`.
- macOS is not supported: `KillOnParentExit` has no macOS implementation.
- Upgrade note: instances started by `0.1.0-preview.1` are not in the new registry; stop them with the old version (`serena-mcp-proxy stop --all`) before updating.
- README (EN/ru): shields.io badges and a link to Solo .NET Harness.

## [0.1.0-preview.1] - 2026-12-07

### Added

- MCP proxy to Serena with an instance pool keyed by project or worktree root; stdio and streamable HTTP transports; the `serena_health` tool.
- Commands `status`, `ensure`, `stop`, `restart`, `prune`, `nudge`.
- Embedded Serena.DotNet 0.7.2 backend inside the tool package (`tools/net11.0/any/backend/`), usable through `dnx` and `dotnet tool`.
- `--solution` C# scope, `--backend-exe` for development builds, per-user logs under `%LOCALAPPDATA%\serena-mcp-proxy`.
- xUnit tests for the client/proxy boundary, CLI commands, HTTP mode and instance lifecycle.

### Known limitations

- Windows only.
- Preview: command output and tool schemas may change.
