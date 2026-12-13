[CmdletBinding()]
param(
    [string]$ProvisionDirectory = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'LadderEditor/DevKitC32'),
    [Parameter(Mandatory)][string]$CompletionPath,
    [ValidateRange(1, 65535)][int]$Port,
    [switch]$ReuseWiFi
)

$ErrorActionPreference = 'Stop'
$utf8 = New-Object System.Text.UTF8Encoding($false)
$ProvisionDirectory = [IO.Path]::GetFullPath($ProvisionDirectory)
$CompletionPath = [IO.Path]::GetFullPath($CompletionPath)

function Save-Json {
    param([string]$Path, [object]$Value)
    $temporary = Join-Path ([IO.Path]::GetDirectoryName($Path)) ('.' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [IO.File]::WriteAllText($temporary, ($Value | ConvertTo-Json -Compress), $utf8)
        Move-Item -LiteralPath $temporary -Destination $Path -Force
    }
    finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
    }
}

function Complete {
    param([string]$Status, [string]$Step, [string]$ErrorId)
    Save-Json $CompletionPath @{ status = $Status; step = $Step; errorId = $ErrorId }
}

function Open-WiFiDialog {
    Add-Type -AssemblyName System.Windows.Forms
    Add-Type -AssemblyName System.Drawing
    [Windows.Forms.Application]::EnableVisualStyles()
    $form = New-Object Windows.Forms.Form
    $form.Text = 'Rungbrandt - DevKitC Wi-Fi setup'
    $form.ClientSize = New-Object Drawing.Size(462, 235)
    $form.StartPosition = 'CenterScreen'
    $form.FormBorderStyle = 'FixedDialog'
    $form.MaximizeBox = $false
    $form.MinimizeBox = $false
    $form.TopMost = $true

    $instruction = New-Object Windows.Forms.Label
    $instruction.Text = 'Enter the 2.4 GHz Wi-Fi details for your DevKitC.'
    $instruction.SetBounds(16, 16, 430, 20)
    $ssidLabel = New-Object Windows.Forms.Label
    $ssidLabel.Text = 'Wi-Fi name (SSID)'
    $ssidLabel.SetBounds(16, 47, 430, 18)
    $ssidBox = New-Object Windows.Forms.TextBox
    $ssidBox.SetBounds(16, 68, 430, 24)
    $ssidBox.MaxLength = 31
    $passwordLabel = New-Object Windows.Forms.Label
    $passwordLabel.Text = 'Wi-Fi password'
    $passwordLabel.SetBounds(16, 108, 430, 18)
    $passwordBox = New-Object Windows.Forms.TextBox
    $passwordBox.SetBounds(16, 129, 430, 24)
    $passwordBox.MaxLength = 63
    $passwordBox.UseSystemPasswordChar = $true
    $errorText = New-Object Windows.Forms.Label
    $errorText.ForeColor = [Drawing.Color]::Firebrick
    $errorText.SetBounds(16, 165, 430, 28)
    $submit = New-Object Windows.Forms.Button
    $submit.Text = 'Save Wi-Fi'
    $submit.SetBounds(275, 195, 87, 27)
    $cancel = New-Object Windows.Forms.Button
    $cancel.Text = 'Cancel'
    $cancel.DialogResult = 'Cancel'
    $cancel.SetBounds(369, 195, 77, 27)

    $submit.Add_Click({
        $ssidLength = $utf8.GetByteCount($ssidBox.Text)
        if ($ssidLength -lt 1 -or $ssidLength -gt 31 -or $ssidBox.Text -match '[\x00\r\n]') {
            $errorText.Text = 'The Wi-Fi name must use 1 to 31 UTF-8 bytes.'
            return
        }
        if ($passwordBox.Text -cnotmatch '\A[ -~]{8,63}\z') {
            $errorText.Text = 'Use a WPA2 passphrase of 8 to 63 printable ASCII characters.'
            return
        }
        $form.DialogResult = 'OK'
        $form.Close()
    })
    $form.Controls.AddRange([Windows.Forms.Control[]]@(
        $instruction, $ssidLabel, $ssidBox, $passwordLabel, $passwordBox, $errorText, $submit, $cancel))
    $form.AcceptButton = $submit
    $form.CancelButton = $cancel
    try {
        if ($form.ShowDialog() -eq [Windows.Forms.DialogResult]::OK) {
            return @{ ssid = $ssidBox.Text; password = $passwordBox.Text }
        }
        return $null
    }
    finally {
        $passwordBox.Clear()
        $form.Dispose()
    }
}

function Initialize-PrivateDirectory {
    [IO.Directory]::CreateDirectory($ProvisionDirectory) | Out-Null
    $acl = [IO.Directory]::GetAccessControl($ProvisionDirectory)
    $acl.SetAccessRuleProtection($true, $false)
    $owner = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $rule = New-Object Security.AccessControl.FileSystemAccessRule(
        $owner, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')
    $acl.SetAccessRule($rule)
    [IO.Directory]::SetAccessControl($ProvisionDirectory, $acl)
}

$step = 'Check provisioning folder'
try {
    foreach ($syncRoot in @($env:OneDrive, $env:OneDriveConsumer, $env:OneDriveCommercial)) {
        if (-not $syncRoot) { continue }
        $syncPath = [IO.Path]::GetFullPath($syncRoot).TrimEnd('\')
        if ($ProvisionDirectory.Equals($syncPath, [StringComparison]::OrdinalIgnoreCase) -or
            $ProvisionDirectory.StartsWith($syncPath + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw 'Choose a provisioning directory outside OneDrive.'
        }
    }

    $wifiPath = Join-Path $ProvisionDirectory 'wifi.txt'
    if ($ReuseWiFi) {
        if (-not (Test-Path -LiteralPath $wifiPath -PathType Leaf)) { throw 'There are no saved Wi-Fi settings to reuse.' }
        Initialize-PrivateDirectory
    } else {
        $step = 'Collect Wi-Fi details'
        $credentials = Open-WiFiDialog
        if (-not $credentials) {
            Complete 'cancelled'
            exit 0
        }
        $step = 'Save Wi-Fi settings'
        Initialize-PrivateDirectory
        try {
            [IO.File]::WriteAllLines($wifiPath, [string[]]@($credentials.ssid, $credentials.password), $utf8)
        }
        finally { $credentials.Clear() }
    }

    if ($PSBoundParameters.ContainsKey('Port')) {
        $step = 'Save the TCP port'
        [IO.File]::WriteAllText((Join-Path $ProvisionDirectory 'port.txt'), $Port.ToString([Globalization.CultureInfo]::InvariantCulture), $utf8)
    }

    Complete 'ready' 'Done'
}
catch {
    Complete 'failed' -Step $step -ErrorId $_.FullyQualifiedErrorId
    if ('Windows.Forms.MessageBox' -as [type]) {
        [Windows.Forms.MessageBox]::Show($_.Exception.Message, 'DevKitC setup', 'OK', 'Error') | Out-Null
    }
    else {
        Write-Error $_.Exception.Message
    }
    exit 1
}
