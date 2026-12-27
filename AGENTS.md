# Repository Guidelines

## Project structure

Open `Mars.slnx` at the repository root. The ASP.NET Core host lives in `src/Mars.WebApp/`, the Blazor admin UI in `src/Mars.Admin/`, and server projects in `src/Server/`. Look in `src/Mars.Contracts/` for shared API types and `src/Mars.WebApiClient/` for client code. Check both when changing an endpoint.

Tests live under `tests/`, with shared helpers in `tests/Mars.Test.Common/`. Use `benchmarks/` for performance work, `docs/` for documentation, and `assets/` for logos and demo media.

## Build and run locally

Install the .NET 10 SDK and run these commands from the repository root.

- `dotnet build Mars.slnx` restores dependencies and builds the solution.
- `dotnet watch run --project src/Mars.WebApp` starts the app and watches for changes.

Use the setup wizard to configure your local database on first launch. Keep credentials in `src/Mars.WebApp/appsettings.Local.json` and out of commits.

## Coding style

Follow `.editorconfig`. Use four spaces, UTF-8, LF line endings, and a final newline. Remove trailing whitespace. Use PascalCase for C# types and methods and camelCase for parameters and local variables. Manage shared NuGet versions in `Directory.Packages.props`.

## Testing

Tests use xUnit v3 with Microsoft.Testing.Platform. Add regression tests to the matching `Mars.<Area>.Tests` or `Mars.<Area>.Integration.Tests` project. Name test methods by operation, scenario, and expected result, as in `ParseToBytes_ValidString_ReturnsCorrectBytes`.

- `dotnet test --project tests/Mars.Core.Tests/Mars.Core.Tests.csproj` runs the core tests.
- `./test-all.ps1` builds the solution and runs unit and integration projects in parallel. Start Docker for container tests.
- `./test-all.ps1 -IncludeE2E` adds end-to-end and Docker image projects. Set `$env:MARS_DOCKER_TESTS = "1"` in PowerShell to enable gated container tests.

## Commits and pull requests

Recent commits use `type [area] summary`, for example `perf [data] cache DbContextOptions in MarsDbContext factories`. Keep each commit focused.

In pull requests, describe the behavior change, link related issues, and list the tests run. Include screenshots for visible admin UI changes and setup instructions for configuration or database changes.
