#requires -Version 7.4
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$output = Join-Path $root 'artifacts/release'
$project = Join-Path $root 'src/LadderEditor/LadderEditor.csproj'
$packageName = 'Rungbrandt-win-x64.zip'
$tempRoot = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path
$stage = [IO.Directory]::CreateTempSubdirectory('rungbrandt-release-').FullName

Push-Location -LiteralPath $root
try {
    $package = Join-Path $stage 'package'
    dotnet publish $project --configuration Release --runtime win-x64 --self-contained true `
        --artifacts-path (Join-Path $stage 'build') --output $package `
        -p:BundleLegacyFirmware=false -p:DebugType=None -p:DebugSymbols=false -p:ContinuousIntegrationBuild=true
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
                          'Batch Counter.ladder.json', 'Supply Fan.ladder.json',
                          'Nano Supply Fan.ladder.json', 'Air Handler Simulator.ladder.json')) {
        Copy-Item -LiteralPath (Join-Path $root "samples/$sample") -Destination $sampleFolder
    }
    Copy-Item -LiteralPath (Join-Path $root 'docs/quick-start.md') -Destination $package
    @'
Rungbrandt for Windows x64

Extract the entire archive and open Rungbrandt.exe.
The editor opens a blank project. Press F1 for Quick Start or see quick-start.md.
Try Help > Examples > Traffic Light Sequencer. Select Simulator under Build and Connect.
Choose Build & Download, then Download. Confirm replacing the simulator's program and tag values.
When the download finishes, choose OK to start the simulator. Open Main to watch the lights cycle.
Try Car Wash Sequencer next. Press Next and Back to move through the stages.

The samples folder contains more projects. Native hardware builds use a separate Arduino toolchain.

See Rungbrandt-LICENSE.txt for the MIT License and ThirdParty for dependency notices.
'@ | Set-Content -LiteralPath (Join-Path $package 'README.txt') -Encoding utf8

    Copy-Item -LiteralPath (Join-Path $root 'LICENSE') -Destination (Join-Path $package 'Rungbrandt-LICENSE.txt')

    $zip = Join-Path $stage $packageName
    [IO.Compression.ZipFile]::CreateFromDirectory($package, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    New-Item -ItemType Directory -Force -Path $output | Out-Null
    $publishedZip = Join-Path $output $packageName
    Move-Item -LiteralPath $zip -Destination $publishedZip -Force
    "$hash  $packageName" | Set-Content -LiteralPath "$publishedZip.sha256" -Encoding ascii
    Write-Output "Packaged $publishedZip"
}
finally {
    Pop-Location
    $resolvedStage = (Resolve-Path -LiteralPath $stage).Path
    if ((Split-Path -Parent $resolvedStage) -eq $tempRoot -and
        (Split-Path -Leaf $resolvedStage).StartsWith('rungbrandt-release-', [StringComparison]::Ordinal)) {
        Remove-Item -LiteralPath $resolvedStage -Recurse -Force
    }
}
