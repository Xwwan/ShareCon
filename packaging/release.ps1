param([string]$RestoreSource = 'https://api.nuget.org/v3/index.json')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$artifacts = Join-Path $root 'artifacts'
& (Join-Path $PSScriptRoot 'windows/build-setup.ps1')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& (Join-Path $PSScriptRoot 'windows/test-setup.ps1')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& (Join-Path $PSScriptRoot 'windows/build-dmg.ps1') -RestoreSource $RestoreSource
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& (Join-Path $PSScriptRoot 'windows/verify-dmg.ps1')
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$names = @(
    'ShareCon-0.1.0-beta.1-win-x64-setup.exe',
    'ShareCon-macOS-Intel-x64.dmg',
    'ShareCon-macOS-AppleSilicon-arm64.dmg'
)
$lines = foreach ($name in $names) {
    $path = Join-Path $artifacts $name
    if (-not (Test-Path $path)) { throw "Missing release asset: $path" }
    '{0}  {1}' -f (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant(), $name
}
[IO.File]::WriteAllLines((Join-Path $artifacts 'SHA256SUMS.txt'), $lines, [Text.UTF8Encoding]::new($false))
$lines | Write-Host
