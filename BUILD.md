# Build and publish

## Build

```bash
dotnet build Serena.slnx -c Release
```

The solution includes the Serena.DotNet backend and the proxy. If your machine defines the `PLATFORM` environment variable, clear it first (`$env:PLATFORM=""`); otherwise the output goes to `bin/<platform>/`.

## Tests

Fast tests (no live Serena instance):

```bash
dotnet test proxy/SerenaMcpProxy.Tests/SerenaMcpProxy.Tests.csproj -c Release --filter "Category!=Slow"
```

Slow tests (start a real instance, about 1 GB of memory):

```bash
dotnet test proxy/SerenaMcpProxy.Tests/SerenaMcpProxy.Tests.csproj -c Release --filter "Category=Slow"
```

## Pack the tool

```bash
dotnet pack proxy/SerenaMcpProxy/SerenaMcpProxy.csproj -c Release -o artifacts
```

The result is `artifacts/SerenaMcpProxy.<version>.nupkg` (plus `.snupkg`). The pack target publishes `Serena.Cli` and embeds it under `tools/net11.0/any/backend/`.

## Verify the package

```bash
dotnet tool install --tool-path .tools-test SerenaMcpProxy --add-source artifacts --version 0.1.0-preview.1
.tools-test/serena-mcp-proxy.exe --help
```

Check the archive layout:

```bash
tar -tf artifacts/SerenaMcpProxy.0.1.0-preview.1.nupkg
```

## Publish a single-file backend (upstream scenario)

```bash
dotnet publish src/Serena.Cli/Serena.Cli.csproj -c Release -r win-x64
```

The output is a single-file executable under `src/Serena.Cli/bin/Release/net11.0/win-x64/publish/`.
