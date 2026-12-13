# Contributing to Rungbrandt

Search existing issues before opening a bug report or feature request. A small example based on **Help → Examples** makes a problem easier to reproduce. For a new board, include the exact model and a link to the pinout.

Keep private projects in `*.local.ladder.json` files. Review changes to public samples before committing. Remove credentials, controller addresses, network settings, port names, and personal paths from shared files, logs, and screenshots.

## Build and test

Install the .NET 10 SDK. From the repository root, run the same Release build and basic checks used by CI.

```powershell
dotnet build Rungbrandt.slnx --configuration Release
dotnet run --project tests/LadderEditor.RegressionTests --configuration Release --no-build
dotnet run --project tests/LadderEditor.ToolchainTests --configuration Release --no-build
```

These checks run without a board or Arduino installation. See the [test guide](tests/README.md) for host firmware tests and optional Arduino compile checks. To try the app on Windows, run `dotnet run --project src/LadderEditor` and follow the [Quick Start](docs/quick-start.md).

## Pull requests

- Keep the change focused and link the issue it addresses. Describe the behavior before and after the change.
- Follow the [ladder and I/O editing rules](AGENTS.md). Include a regression test for a bug fix when possible.
- For UI changes, follow the [style guide](docs/ui-style.md) and check the corresponding app page and mockup in light and dark themes.
- List the checks you ran and any checks still needed. Distinguish simulator runs, board compilation, and tests on physical hardware.
