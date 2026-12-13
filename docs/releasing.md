# Preparing a release

On Windows x64, run the checks from a clean checkout with PowerShell 7.4 or later and the .NET 10 SDK.

```powershell
dotnet build Rungbrandt.slnx --configuration Release
dotnet run --project tests/LadderEditor.RegressionTests --configuration Release --no-build
dotnet run --project tests/LadderEditor.ToolchainTests --configuration Release --no-build
```

## Build the packages

For a portable build, run `./tools/Publish-Windows.ps1`. This writes `Rungbrandt-win-x64.zip` and its SHA-256 file to `artifacts/release/`.

To build both the installer and portable ZIP, supply a version. The following command uses an example prerelease version.

```powershell
./tools/Publish-Windows.ps1 -Version 0.1.0-beta.1
```

The script automatically restores the pinned Velopack tool (`vpk`) and creates `artifacts/release/<version>/`. Use a new version for each build. The script refuses to overwrite an existing version folder. It produces `Rungbrandt-<version>-win-x64-Setup.exe` and `Rungbrandt-<version>-win-x64.zip`, each with a matching `.sha256` file. Both packages include the .NET runtime, dependency notices, the Quick Start guide and public examples.

The [GitHub workflow](../.github/workflows/ci.yml) builds the solution and runs the core and toolchain checks on Windows and Ubuntu. Ubuntu also runs the host firmware tests with GCC and G++. To build versioned packages, enter a version in a manual run or push a matching tag such as `v0.1.0-beta.1`. The workflow uploads artifacts for review. Publishing a [GitHub Release](https://docs.github.com/en/repositories/releasing-projects-on-github/managing-releases-in-a-repository) is a separate step.

## Verify before publishing

Test a fresh install and an upgrade. Setup installs for the current Windows user. Save a test project outside the installation directory, close Rungbrandt, run the newer Setup executable and reopen the project. The installer is unsigned. Updates are manual and require no hosted feed.

Extract the portable ZIP to an empty folder. For each package, check that startup opens a blank project, press **F1** for the guide and run **Help → Examples → Traffic Light Sequencer** in the simulator. Attach the verified packages and their checksums to a draft release.

Before release, run the [optional Arduino compile checks](../tests/README.md) with the board packages installed. On a clean profile without Arduino tools, check that the simulator works and **Edit → Arduino Setup…** offers setup guidance. Verify a real Windows USB download and reconnect on a test controller separately.

Keep controller addresses and saved Wi-Fi settings in local project copies ending in `.local.ladder.json`. Git ignores new `.ladder.json` files by default. To add a public sample, review its settings and list its exact path in `.gitignore`. Review `git status --short` and `git diff --cached --name-only` before the first commit. Use the reviewed branch as the release source. Project snapshots, firmware made with local provisioning data, and local tool outputs belong outside the public files.

Verify that both packages include the project's [MIT License](../LICENSE) as `Rungbrandt-LICENSE.txt` and the dependency notices in `ThirdParty/`. Both omit the optional legacy ESP32 setup image and bundled esptool. A maintainer can build those separately using the [legacy firmware instructions](../firmware/README.md).
