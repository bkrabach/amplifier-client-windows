param([Parameter(Mandatory=$true)][string]$InstallerReceipt,
      [Parameter(Mandatory=$true)][string]$Output)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true') { throw 'Use the disposable hosted Windows acceptance runner.' }
$receiptPath = (Resolve-Path -LiteralPath $InstallerReceipt).Path
$receipt = Get-Content -LiteralPath $receiptPath -Raw | ConvertFrom-Json
$setup = Join-Path (Split-Path $receiptPath) $receipt.artifact
if ((Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLowerInvariant() -ne $receipt.sha256) { throw 'Installer bytes changed.' }
$outputPath = [IO.Path]::GetFullPath($Output)
New-Item -ItemType Directory -Path $outputPath -ErrorAction Stop | Out-Null
$root = Join-Path ([IO.Path]::GetFullPath($env:TEMP)) ('amplifier-client-install-' + [Guid]::NewGuid().ToString('N'))
$app = Join-Path $root 'app'
$state = Join-Path $env:LOCALAPPDATA 'Microsoft\Amplifier for Windows'
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Amplifier.lnk'
$registration = 'HKCU:\Software\Amplifier\WindowsClient'
if ((Test-Path $state) -or (Test-Path $shortcut) -or (Test-Path $registration)) { throw 'The hosted account already has client state; leave it untouched.' }
New-Item -ItemType Directory -Path $state,$root | Out-Null
$sentinel = Join-Path $state 'installer-preservation-fixture.txt'
Set-Content -LiteralPath $sentinel -Value 'preserve synthetic connections and unsent work'
$markerHash = (Get-FileHash -LiteralPath $sentinel).Hash
$result = @{ok=$false; kind=$receipt.kind; source=$receipt.client.source; artifactSha256=$receipt.sha256; signed=$false}
function Run-Setup([string]$exe, [string[]]$arguments) {
    $process = Start-Process -FilePath $exe -ArgumentList $arguments -PassThru
    if (-not $process.WaitForExit(180000)) { throw 'Installer outcome unknown after timeout; retained task files.' }
    if ($process.ExitCode -ne 0) { throw "Installer returned $($process.ExitCode)." }
}
function Assert-Files {
    foreach ($file in $receipt.files) {
        $path = Join-Path $app $file.path
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -ne $file.sha256) { throw "Installed bytes changed: $($file.path)" }
    }
    if (-not (Test-Path $shortcut)) { throw 'The current-user app shortcut was not installed.' }
    if ((Get-FileHash -LiteralPath $sentinel).Hash -ne $markerHash) { throw 'Saved client state changed.' }
}
try {
    Run-Setup $setup @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/DIR="' + $app + '"'),('/LOG="' + $outputPath + '\install.log"'))
    Assert-Files
    $result.install = $true
    Run-Setup $setup @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/LOG="' + $outputPath + '\reinstall.log"'))
    Assert-Files
    $result.reinstall = $true
    Run-Setup (Join-Path $app 'Amplifier.exe') @('--self-test')
    $result.nativeSelfTest = $true
    Run-Setup (Join-Path $app 'unins000.exe') @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/LOG="' + $outputPath + '\uninstall.log"'))
    if ((Test-Path (Join-Path $app 'Amplifier.exe')) -or (Test-Path $shortcut) -or (Test-Path $registration)) { throw 'Uninstall left an owned registration or app executable.' }
    if ((Get-FileHash -LiteralPath $sentinel).Hash -ne $markerHash) { throw 'Uninstall changed saved state.' }
    $result.uninstall = $true
    $result.statePreserved = $true
    $result.ok = $true
    $result.limits = @('Unsigned hosted candidate. Reinstall, not a two-release upgrade.', 'Native host setup, certificate prompt and browser pairing are separate qualification.')
} finally {
    $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $outputPath 'installer-checks.json')
    if ($result.ok) {
        Remove-Item -LiteralPath $root -Recurse -Force
        Remove-Item -LiteralPath $sentinel -Force
        if (-not (Get-ChildItem -LiteralPath $state -Force)) { Remove-Item -LiteralPath $state }
    }
}
