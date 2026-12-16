# Contributing

Thanks for taking the time to contribute.

## Scope

- This repository is the SSH job runner, MCP server and dashboard. It works with any host reachable
  over SSH; the config lives outside the repository.
- Keep one change per pull request; describe the behavior and the test that proves it.
- Add or update tests for behavior changes. A bug fix comes with a test that fails before it.
- Do not include host names, keys, passwords, or private paths.
- Update `CHANGELOG.md` for user-visible changes.

## Development

Requirements: .NET 10 SDK and `git`.

```bash
dotnet build sshjobs.slnx -c Release
dotnet run --project tests/SshJobs.Tests/SshJobs.Tests.csproj -c Release
dotnet pack src/SshJobs/SshJobs.csproj -c Release -o nupkg
```

If your machine defines the `PLATFORM` environment variable, clear it before building.

## Pull requests

- Keep changes focused; do not mix refactoring with behavior changes.
- Explain why the change is needed and how it was verified.
- Public text is English; `README.ru.md` is the Russian translation.

## License

By contributing, you agree that your contributions are licensed under the MIT License.
