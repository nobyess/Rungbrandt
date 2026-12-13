# Preparing a release

Build a Windows x64 package from a clean checkout with PowerShell 7.4 or later and the .NET 10 SDK.

```powershell
dotnet build Rungbrandt.slnx --configuration Release
dotnet run --project tests/LadderEditor.RegressionTests --configuration Release --no-build
dotnet run --project tests/LadderEditor.ToolchainTests --configuration Release --no-build
./tools/Publish-Windows.ps1
```

The script writes `Rungbrandt-win-x64.zip` and its SHA-256 file to `artifacts/release/`. The archive contains the app, its .NET runtime, available dependency notices, the Quick Start guide and public examples. Extract it to an empty folder. Check that startup opens a blank project, press **F1** for the guide and run **Help → Examples → Traffic Light Sequencer** in the simulator before attaching the two files to a draft release.

The [GitHub workflow](../.github/workflows/ci.yml) builds the solution and runs the core and toolchain checks on Windows and Ubuntu. Ubuntu also runs the host firmware tests with GCC and G++. Manual runs and version-tag pushes build a Windows artifact for review. The workflow does not publish a GitHub Release. [GitHub Releases documentation](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository)

Before release, run the [optional Arduino compile checks](../tests/README.md) with the board packages installed. On a clean profile without Arduino tools, check that the simulator works and **Edit → Arduino Setup…** offers setup guidance. Verify a real Windows USB download and reconnect on a test controller separately.

Keep controller addresses and saved Wi-Fi settings in local project copies ending in `.local.ladder.json`. Git ignores new `.ladder.json` files by default. To add a public sample, review its settings and list its exact path in `.gitignore`. Review `git status --short` and `git diff --cached --name-only` before the first commit. Use the reviewed branch as the release source. Project snapshots, firmware made with local provisioning data, and local tool outputs belong outside the public files.

Verify that the ZIP includes the project's [MIT License](../LICENSE) as `Rungbrandt-LICENSE.txt` and the dependency notices in `ThirdParty/`. The portable package omits the optional legacy ESP32 setup image and bundled esptool. A maintainer can build those separately using the [legacy firmware instructions](../firmware/README.md).
