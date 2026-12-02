param(
    [ValidateSet('win-x64', 'win-arm64')][string]$Runtime = 'win-x64',
    [Parameter(Mandatory)][string]$ClientDirectory,
    [Parameter(Mandatory)][string]$OutputDirectory
)
$ErrorActionPreference = 'Stop'
$sourceRoot = Split-Path $PSScriptRoot -Parent
$clientRoot = (Resolve-Path $ClientDirectory).Path
$source = (git -C $sourceRoot rev-parse HEAD).Trim()
if ($LASTEXITCODE -or $source -notmatch '^[a-f0-9]{40}$') { throw 'Select the committed client source' }
if (-not (Test-Path (Join-Path $clientRoot 'Amplifier.exe') -PathType Leaf)) { throw 'Build the native client first' }
[xml]$project = Get-Content (Join-Path $sourceRoot 'src/Amplifier.Windows/Amplifier.Windows.csproj')
$version = [string]$project.Project.PropertyGroup.Version
$target = if ($Runtime -eq 'win-arm64') { 'windows-aarch64' } else { 'windows-x86_64' }
New-Item -ItemType Directory -Force $OutputDirectory | Out-Null
# The producer selects and verifies Microsoft's ordinary per-user Evergreen bootstrapper.
# Consumer setup uses these exact bytes, never a mutable unverified download.
$runtimeInstaller = Join-Path $OutputDirectory 'MicrosoftEdgeWebview2Setup.exe'
$runtimeUrl = 'https://go.microsoft.com/fwlink/p/?LinkId=2124703'
Invoke-WebRequest -Uri $runtimeUrl -OutFile $runtimeInstaller
$signature = Get-AuthenticodeSignature $runtimeInstaller
if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch '(^|,\s*)O=Microsoft Corporation(,|$)') {
    throw 'The WebView2 prerequisite is not a valid Microsoft-signed installer'
}
$runtimeReceipt = [ordered]@{
    schema_version = 1; product = 'microsoft-edge-webview2-bootstrapper'; url = $runtimeUrl
    file = 'MicrosoftEdgeWebview2Setup.exe'; sha256 = (Get-FileHash $runtimeInstaller -Algorithm SHA256).Hash.ToLowerInvariant()
    bytes = (Get-Item $runtimeInstaller).Length; signature = 'Valid'; publisher = $signature.SignerCertificate.Subject
}
$clientReceipt = [ordered]@{
    schema_version = 1; product = 'amplifier-client-windows'; version = $version; source = $source
    targets = @($target); entrypoint = 'Amplifier.exe'
}
$clientReceipt | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $OutputDirectory 'client-manifest.json') -Encoding utf8NoBOM
$runtimeReceipt | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $OutputDirectory 'webview2-manifest.json') -Encoding utf8NoBOM
