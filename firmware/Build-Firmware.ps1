[CmdletBinding()]
param(
    [string]$ProjectFile,
    [string]$BuildDirectory = (Join-Path ([IO.Path]::GetTempPath()) ('ladder-esp32-' + [Guid]::NewGuid().ToString('N'))),
    [string]$ProvisionDirectory,
    [switch]$EmptyFirmware
)

$ErrorActionPreference = 'Stop'
if ($EmptyFirmware) {
    if ($PSBoundParameters.ContainsKey('ProjectFile')) { throw 'Choose either -ProjectFile or -EmptyFirmware.' }
    if ($ProvisionDirectory) { throw 'The unprogrammed release image must be built without linked credentials.' }
} elseif ([string]::IsNullOrWhiteSpace($ProjectFile)) {
    throw 'Specify -ProjectFile with an ESP32-DevKitC-32 project, or use -EmptyFirmware for an unprogrammed image.'
} else {
    $ProjectFile = (Resolve-Path -LiteralPath $ProjectFile).ProviderPath
}

if (-not $env:IDF_PATH -or -not (Test-Path -LiteralPath (Join-Path $env:IDF_PATH 'tools/idf.py'))) {
    throw 'Activate ESP-IDF 5.5 before running this script.'
}

$BuildDirectory = [IO.Path]::GetFullPath($BuildDirectory)
if ($BuildDirectory.Contains(' ')) { throw 'Choose a build directory with an unspaced path.' }
$provision = if ($ProvisionDirectory) { (Resolve-Path -LiteralPath $ProvisionDirectory).ProviderPath } else { '' }
$stage = Join-Path $BuildDirectory 'source'
$build = Join-Path $BuildDirectory 'build'
$main = Join-Path $stage 'main'
New-Item -ItemType Directory -Force -Path $main, $build | Out-Null

# ESP-IDF works in the staging directory even when the editor repository's path contains spaces.
foreach ($file in 'CMakeLists.txt', 'partitions.csv', 'sdkconfig.defaults') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $stage -Force
}
Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'main') -File | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination $main -Force
}

$image = ''
if (!$EmptyFirmware) {
    $image = Join-Path $BuildDirectory 'supply-fan.plc'
    $exporter = Join-Path $PSScriptRoot '../tools/PlcImagePack/PlcImagePack.csproj'
    dotnet run --project $exporter --configuration Release --artifacts-path (Join-Path $BuildDirectory 'dotnet') -- $ProjectFile $image
    if ($LASTEXITCODE -ne 0) { throw 'The ladder project could not be packed.' }
}

$idf = Join-Path $env:IDF_PATH 'tools/idf.py'
$idfArgs = @($idf, '-C', $stage, '-B', $build, '-D', "PLC_SEED_IMAGE:FILEPATH=$image",
    '-D', "PLC_PROVISION_DIR:PATH=$provision", '-D', "PLC_EMPTY_FIRMWARE:BOOL=$($EmptyFirmware.IsPresent)")
python @idfArgs build
if ($LASTEXITCODE -ne 0) { throw 'ESP-IDF build failed.' }

$flashImage = Join-Path $BuildDirectory 'esp32-devkitc-32.bin'
python @idfArgs merge-bin -o $flashImage
if ($LASTEXITCODE -ne 0) { throw 'ESP-IDF could not merge the flash image.' }
Write-Output "Flash image at offset 0x0: $flashImage"
