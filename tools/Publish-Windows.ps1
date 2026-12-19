#requires -Version 7.4
[CmdletBinding()]
param(
    [ValidatePattern('\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z')]
    [string]$Version
)

$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$output = Join-Path $root 'artifacts/release'
$project = Join-Path $root 'src/LadderEditor/LadderEditor.csproj'
$stem = 'Rungbrandt-win-x64'
$versionArgs = @()
if ($Version) {
    if (-not $IsWindows) { throw 'Build the Windows installer on Windows.' }
    $output = Join-Path $output $Version
    if (Test-Path -LiteralPath $output) { throw "Choose a fresh version or move the existing folder $output." }
    $stem = "Rungbrandt-$Version-win-x64"
    $versionArgs = @("-p:Version=$Version")
}
$tempRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
$stage = [IO.Directory]::CreateTempSubdirectory('rungbrandt-release-').FullName

Push-Location -LiteralPath $root
try {
    if ($Version) {
        dotnet tool restore --tool-manifest (Join-Path $root '.config/dotnet-tools.json')
        if ($LASTEXITCODE -ne 0) { throw 'Could not restore the Velopack packaging tool.' }
    }

    $package = Join-Path $stage 'package'
    dotnet publish $project --configuration Release --runtime win-x64 --self-contained true `
        --artifacts-path (Join-Path $stage 'build') --output $package `
        -p:BundleLegacyFirmware=false -p:DebugType=None -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true @versionArgs
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

    Get-ChildItem -LiteralPath $package -Recurse -File -Filter '*.pdb' | ForEach-Object {
        Remove-Item -LiteralPath $_.FullName
    }

    $assets = Get-Content -LiteralPath (Join-Path $stage 'build/obj/LadderEditor/project.assets.json') -Raw |
        ConvertFrom-Json -AsHashtable
    $dependencies = Get-Content -LiteralPath (Join-Path $package 'Rungbrandt.deps.json') -Raw |
        ConvertFrom-Json -AsHashtable
    & (Join-Path $PSScriptRoot 'Collect-PackageNotices.ps1') -Assets $assets -Dependencies $dependencies -Package $package

    $sampleFolder = Join-Path $package 'samples'
    New-Item -ItemType Directory -Path $sampleFolder | Out-Null
    foreach ($sample in @('Traffic Light Sequencer.ladder.json', 'Car Wash Sequencer.ladder.json',
                          'Batch Counter.ladder.json', 'Supply Fan.ladder.json', 'Lead Lag Pumps.ladder.json',
                          'Room Controls.ladder.json', 'Nano Supply Fan.ladder.json', 'Air Handler Simulator.ladder.json')) {
        Copy-Item -LiteralPath (Join-Path $root "samples/$sample") -Destination $sampleFolder
    }
    Copy-Item -LiteralPath (Join-Path $root 'docs/quick-start.md') -Destination $package
    @'
Rungbrandt for Windows x64

Run Setup to install or upgrade Rungbrandt for your Windows account.
For the portable ZIP, extract the entire archive and open Rungbrandt.exe.
Save your projects outside the application folder so upgrades preserve them.

The editor opens a blank project. Press F1 for Quick Start or see quick-start.md.
Try Help > Examples > Traffic Light Sequencer. Select Simulator under Build and Connect.
Choose Build & Download, then Download. Confirm replacing the simulator's program and tag values.
When the download finishes, choose OK to start the simulator. Open Main to watch the lights cycle.
Try Car Wash Sequencer next. Press Next and Back to move through the stages.

The samples folder contains more projects. Native hardware builds use a separate Arduino toolchain.

See Rungbrandt-LICENSE.txt for the MIT License and ThirdParty for dependency notices.
'@ | Set-Content -LiteralPath (Join-Path $package 'README.txt') -Encoding utf8

    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $package 'Rungbrandt-LICENSE.txt')

    # Make the portable copy before Velopack prepares the installer payload.
    $zip = Join-Path $stage "$stem.zip"
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $files = @($zip)
    if ($Version) {
        # Keep the package ID stable so a newer Setup upgrades the existing installation.
        $packages = Join-Path $stage 'velopack'
        dotnet tool run vpk -- --skip-updates --legacyConsole pack --packId Nobyess.Rungbrandt `
            --packTitle Rungbrandt --packAuthors 'Lonnie Headley' --packVersion $Version `
            --mainExe Rungbrandt.exe --icon (Join-Path $root 'src/LadderEditor/Assets/XicContact.ico') `
            --runtime win-x64 --channel win-x64 --packDir $package --outputDir $packages --noPortable --delta None
        if ($LASTEXITCODE -ne 0) { throw "Velopack failed with exit code $LASTEXITCODE." }
        $setup = @(Get-ChildItem -LiteralPath $packages -File -Filter '*-Setup.exe')
        if ($setup.Count -ne 1) { throw 'Expected one Windows setup executable.' }
        $installer = Join-Path $stage "$stem-Setup.exe"
        Move-Item -LiteralPath $setup[0].FullName -Destination $installer
        $files += $installer
    }

    New-Item -ItemType Directory -Path $output -Force:(-not $Version) | Out-Null
    foreach ($file in $files) {
        $name = Split-Path -Leaf $file
        $published = Join-Path $output $name
        $hash = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant()
        Move-Item -LiteralPath $file -Destination $published -Force
        "$hash  $name" | Set-Content -LiteralPath "$published.sha256" -Encoding ascii
        Write-Output "Packaged $published"
    }
}
finally {
    Pop-Location
    $resolvedStage = (Resolve-Path -LiteralPath $stage).Path
    if ((Split-Path -Parent $resolvedStage) -eq $tempRoot -and
        (Split-Path -Leaf $resolvedStage).StartsWith('rungbrandt-release-', [StringComparison]::Ordinal)) {
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}
