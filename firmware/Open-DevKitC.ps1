#requires -Version 7.4
[CmdletBinding()]
param(
    [IPAddress]$Address,
    [ValidateRange(1, 65535)][int]$Port,
    [string]$ProvisionDirectory = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'LadderEditor/DevKitC32')
)

$ErrorActionPreference = 'Stop'
$addressFile = Join-Path $ProvisionDirectory 'address.txt'
if ($null -eq $Address) {
    if (-not (Test-Path -LiteralPath $addressFile -PathType Leaf) -or
        -not [IPAddress]::TryParse((Get-Content -LiteralPath $addressFile -Raw).Trim(), [ref]$Address)) {
        throw 'Specify the address printed by the DevKitC USB console with -Address.'
    }
} else {
    [IO.Directory]::CreateDirectory($ProvisionDirectory) | Out-Null
    Set-Content -LiteralPath $addressFile -Value $Address.ToString()
}

$portFile = Join-Path $ProvisionDirectory 'port.txt'
if (-not $PSBoundParameters.ContainsKey('Port')) {
    $Port = 47632
    if ((Test-Path -LiteralPath $portFile -PathType Leaf) -and
        (-not [int]::TryParse((Get-Content -LiteralPath $portFile -Raw).Trim(), [ref]$Port) -or $Port -lt 1 -or $Port -gt 65535)) {
        throw 'Specify a port from 1 to 65535 with -Port, or correct port.txt.'
    }
}

$editor = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../src/LadderEditor/bin/Release/net10.0/Rungbrandt.exe')).ProviderPath
Start-Process -FilePath $editor -Environment @{
    LADDEREDITOR_CONTROLLER_PATH = [IPEndPoint]::new($Address, $Port).ToString()
}
