param([Parameter(Mandatory=$true)][string]$InstallerReceipt,
      [Parameter(Mandatory=$true)][string]$Output,
      [string]$BaselineReceipt)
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
$saved = @{
    'preferences.json' = (@{version=1; clientId=('1' * 32); services=@(@{id=('2' * 32); address='https://localhost:18443'; name='Synthetic retained connection'; hostIdentity='fixture-host'; paused=$true})} | ConvertTo-Json -Depth 8)
    'outbox.json' = (ConvertTo-Json -InputObject @(@{id=('3' * 32);registrationId=('2' * 32);endpoint='https://localhost:18443';hostIdentity='fixture-host';sessionId='fixture-chat';text='Synthetic saved draft';status='saved'}) -Depth 8)
}
$savedHashes = @{}
foreach ($name in $saved.Keys) { Set-Content -LiteralPath (Join-Path $state $name) -Value $saved[$name]; $savedHashes[$name]=(Get-FileHash -LiteralPath (Join-Path $state $name)).Hash }
$result = @{ok=$false; kind=$receipt.kind; source=$receipt.client.source; artifactSha256=$receipt.sha256; signed=$false}
function Run-Setup([string]$exe, [string[]]$arguments) {
    $process = Start-Process -FilePath $exe -ArgumentList $arguments -PassThru
    if (-not $process.WaitForExit(180000)) { throw 'Installer outcome unknown after timeout; retained task files.' }
    if ($process.ExitCode -ne 0) { throw "Installer returned $($process.ExitCode)." }
}
function Assert-SavedState {
    if ((Get-FileHash -LiteralPath $sentinel).Hash -ne $markerHash) { throw 'Saved client state changed.' }
    foreach ($name in $savedHashes.Keys) { if ((Get-FileHash -LiteralPath (Join-Path $state $name)).Hash -ne $savedHashes[$name]) { throw "Saved $name changed." } }
}
function Assert-Files($selected) {
    foreach ($file in $selected.files) {
        $path = Join-Path $app $file.path
        if ((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant() -ne $file.sha256) { throw "Installed bytes changed: $($file.path)" }
    }
    if (-not (Test-Path $shortcut)) { throw 'The current-user app shortcut was not installed.' }
    Assert-SavedState
}
function Remove-Installed([string]$logName) {
    # Inno can select unins001 after a prior uninstaller is still removing its
    # own executable. Use the current registration, as Windows Settings does.
    $registry = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::CurrentUser, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $key = $registry.OpenSubKey('Software\Microsoft\Windows\CurrentVersion\Uninstall\{AE6C818B-CE43-4F1D-ABBE-0D6A1EE4F811}_is1')
        if ($null -eq $key) { throw 'The owned client uninstall registration is missing.' }
        try { $command = $key.GetValue('UninstallString'); $location = $key.GetValue('InstallLocation') } finally { $key.Dispose() }
    } finally { $registry.Dispose() }
    if ($command -notmatch '^"([^"]+)"$') { throw 'The uninstall registration is not a single quoted executable.' }
    $uninstaller = [IO.Path]::GetFullPath($Matches[1])
    if (([IO.Path]::GetFullPath($location).TrimEnd('\') -ne $app) -or
        ([IO.Path]::GetDirectoryName($uninstaller) -ne $app) -or
        ([IO.Path]::GetFileName($uninstaller) -notmatch '^unins[0-9]{3}\.exe$') -or
        (-not (Test-Path -LiteralPath $uninstaller -PathType Leaf))) { throw 'The uninstall registration does not belong to the isolated client install.' }
    $result.registeredUninstallers = @($result.registeredUninstallers) + [IO.Path]::GetFileName($uninstaller)
    Run-Setup $uninstaller @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/LOG="' + $outputPath + '\' + $logName + '"'))
    if ((Test-Path (Join-Path $app 'Amplifier.exe')) -or (Test-Path $shortcut) -or (Test-Path $registration)) { throw 'Uninstall left an owned registration or app executable.' }
    Assert-SavedState
}
try {
    if ($BaselineReceipt) {
        $priorPath = (Resolve-Path -LiteralPath $BaselineReceipt).Path
        $prior = Get-Content -LiteralPath $priorPath -Raw | ConvertFrom-Json
        $priorSetup = Join-Path (Split-Path $priorPath) $prior.artifact
        if ($prior.client.version -eq $receipt.client.version -or $prior.client.source -eq $receipt.client.source) { throw 'Upgrade qualification requires distinct client versions and exact sources.' }
        if ((Get-FileHash -LiteralPath $priorSetup -Algorithm SHA256).Hash.ToLowerInvariant() -ne $prior.sha256) { throw 'Baseline installer bytes changed.' }
        Run-Setup $priorSetup @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/DIR="' + $app + '"'),('/LOG="' + $outputPath + '\baseline.log"'))
        foreach ($file in $prior.files) {
            if ((Get-FileHash -LiteralPath (Join-Path $app $file.path) -Algorithm SHA256).Hash.ToLowerInvariant() -ne $file.sha256) { throw 'Baseline installation differs from the retained client.' }
        }
        $priorVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $app 'Amplifier.dll')).ProductVersion
        if (-not $priorVersion.StartsWith($prior.client.version)) { throw 'The installed baseline version is wrong.' }
        $result.baseline = @{version=$prior.client.version;source=$prior.client.source;installedVersion=$priorVersion;historicalInstaller=$false;method='Retained native client wrapped by current installer owner'}
    }
    Run-Setup $setup @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/DIR="' + $app + '"'),('/LOG="' + $outputPath + '\install.log"'))
    Assert-Files $receipt
    $installedVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $app 'Amplifier.dll')).ProductVersion
    if (-not $installedVersion.StartsWith($receipt.client.version)) { throw 'Installed candidate version differs from its build.' }
    $result.installedVersion = $installedVersion
    $result.upgrade = [bool]$BaselineReceipt
    $result.install = $true
    Run-Setup $setup @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/LOG="' + $outputPath + '\reinstall.log"'))
    Assert-Files $receipt
    $result.reinstall = $true
    Run-Setup (Join-Path $app 'Amplifier.exe') @('--self-test')
    Run-Setup (Join-Path $app 'Amplifier.exe') @('--installer-state-check',('"' + $state + '"'))
    $result.nativeSelfTest = $true
    if ($BaselineReceipt) {
        # Explicit private-preview recovery uses the same registered uninstaller
        # and original prior installer. It is not an in-place forced downgrade
        # or a second activation/update owner.
        Remove-Installed 'rollback-remove.log'
        Run-Setup $priorSetup @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/DIR="' + $app + '"'),('/LOG="' + $outputPath + '\rollback-install.log"'))
        Assert-Files $prior
        $rollbackVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $app 'Amplifier.dll')).ProductVersion
        if (-not $rollbackVersion.StartsWith($prior.client.version)) { throw 'Rollback did not restore the selected previous version.' }
        $priorPaths = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($file in $prior.files) { [void]$priorPaths.Add($file.path) }
        $candidateOnly = @($receipt.files | Where-Object { -not $priorPaths.Contains($_.path) })
        foreach ($file in $candidateOnly) {
            if (Test-Path -LiteralPath (Join-Path $app $file.path)) { throw "Rollback retained a candidate-only payload: $($file.path)" }
        }
        Run-Setup (Join-Path $app 'Amplifier.exe') @('--self-test')
        Assert-Files $prior
        $result.rollback = @{ok=$true;version=$prior.client.version;source=$prior.client.source;installedVersion=$rollbackVersion;artifactSha256=$prior.sha256;method='Explicit uninstall followed by retained prior installer';candidateOnlyFilesRemoved=$candidateOnly.Count;statePreserved=$true;nativeSelfTest=$true;automatic=$false;hostChanged=$false}
        # A later explicit upgrade still uses the ordinary installer and can
        # read the same retained connection/draft state after recovery.
        Run-Setup $setup @('/VERYSILENT','/SUPPRESSMSGBOXES','/NORESTART',('/DIR="' + $app + '"'),('/LOG="' + $outputPath + '\upgrade-after-rollback.log"'))
        Assert-Files $receipt
        Run-Setup (Join-Path $app 'Amplifier.exe') @('--installer-state-check',('"' + $state + '"'))
        $result.upgradeAfterRollback = $true
    }
    Remove-Installed 'uninstall.log'
    $result.uninstall = $true
    $result.statePreserved = $true
    $result.ok = $true
    $result.savedConnectionAndDraft = $true
    $result.limits = @('Unsigned hosted candidate; no public update channel or historical installer claim.', 'Rollback is explicit client uninstall/reinstall, not automatic failed-update recovery or host rollback.', 'Native host setup, certificate prompt and browser pairing are separate qualification.')
} finally {
    $result.cleanup = @{attempted=$false;complete=$false;retainedForUnknownOrFailedOutcome=(-not $result.ok)}
    try {
        if ($result.ok) {
            $result.cleanup.attempted = $true
            Remove-Item -LiteralPath $root -Recurse -Force
            Remove-Item -LiteralPath $sentinel -Force
            foreach ($name in $saved.Keys) { Remove-Item -LiteralPath (Join-Path $state $name) -Force }
            if (-not (Get-ChildItem -LiteralPath $state -Force)) { Remove-Item -LiteralPath $state }
            $result.cleanup.complete = (-not (Test-Path $root)) -and (-not (Test-Path $state)) -and (-not (Test-Path $shortcut)) -and (-not (Test-Path $registration))
            if (-not $result.cleanup.complete) { throw 'Owned installer test resources remain after cleanup.' }
        }
    } finally {
        $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $outputPath 'installer-checks.json')
    }
}
