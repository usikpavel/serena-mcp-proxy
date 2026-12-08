# Contributing

Thanks for taking the time to contribute.

## Scope

- This repository is a proxy and instance manager for Serena.DotNet. Backend behavior belongs upstream ([d-german/serena-dotnet](https://github.com/d-german/serena-dotnet)); changes here should be about the proxy, packaging, or the embedded backend pin.
- Windows 10/11 and Linux x64 are supported. macOS is not supported.

## Development

Requirements: Windows 10/11 or Linux x64, .NET 11 SDK. macOS is not supported: parent-exit cleanup is unavailable there.

```bash
dotnet build Serena.slnx -c Release
dotnet test proxy/SerenaMcpProxy.Tests/SerenaMcpProxy.Tests.csproj -c Release --filter "Category!=Slow"
```

Slow tests start a real Serena instance (about 1 GB of memory and a cold start of a few seconds to a minute):

```bash
dotnet test proxy/SerenaMcpProxy.Tests/SerenaMcpProxy.Tests.csproj -c Release --filter "Category=Slow"
```

Packaging:

```bash
dotnet pack proxy/SerenaMcpProxy/SerenaMcpProxy.csproj -c Release -o artifacts
```

If your machine defines the `PLATFORM` environment variable, clear it before building; otherwise the output goes to `bin/<platform>/`.

## Pull requests

- Keep one change per pull request; describe the behavior and the test that proves it.
- Add or update tests for behavior changes. A bug fix comes with a test that fails before it.
- Do not include internal task numbers, private paths, or credentials.
- Update `CHANGELOG.md` for user-visible changes and `UPSTREAM.md` when the backend pin moves.

## License

By contributing, you agree that your contributions are licensed under the MIT License.
