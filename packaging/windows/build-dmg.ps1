param(
    [ValidateSet('both', 'osx-x64', 'osx-arm64')]
    [string]$Rid = 'both',
    [string]$RestoreSource = 'https://api.nuget.org/v3/index.json'
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$tempRoot = Join-Path $repoRoot '.tmp'
$artifactsRoot = Join-Path $repoRoot 'artifacts'
New-Item -ItemType Directory -Path $tempRoot -Force | Out-Null

$goCommand = Get-Command go -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
$goExe = Join-Path $tempRoot 'go-tool/go/bin/go.exe'
if ($goCommand) {
    $versionText = (& $goCommand.Source version) -join ' '
    $version = [regex]::Match($versionText, 'go(\d+)\.(\d+)')
    if ($LASTEXITCODE -eq 0 -and $version.Success -and
        (([int]$version.Groups[1].Value -gt 1) -or
        ([int]$version.Groups[1].Value -eq 1 -and [int]$version.Groups[2].Value -ge 24))) {
        $goExe = $goCommand.Source
    }
}
if (-not (Test-Path -LiteralPath $goExe)) {
    $archive = Join-Path $tempRoot 'go1.27.4.windows-amd64.zip'
    curl.exe -fL --retry 2 --output $archive 'https://go.dev/dl/go1.27.4.windows-amd64.zip'
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    $expected = '178AB98950AC69AB25069307DC6ADE79F3816E414CCE95B4DA166A115CDE1E7E'
    $actual = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash
    if ($actual -ne $expected) { throw 'Go toolchain SHA-256 mismatch' }
    Expand-Archive -LiteralPath $archive -DestinationPath (Join-Path $tempRoot 'go-tool') -Force
}

$env:GOMODCACHE = Join-Path $tempRoot 'gomodcache'
$env:GOCACHE = Join-Path $tempRoot 'gocache'
$env:GOPATH = Join-Path $tempRoot 'gopath'
$env:GOPROXY = 'direct'
# go.sum pins the module checksum. This network does not reach sum.golang.org.
$env:GOSUMDB = 'off'

& (Join-Path $PSScriptRoot 'build-macos.ps1') -Rid $Rid -RestoreSource $RestoreSource
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$helper = Join-Path $tempRoot 'dmgpack.exe'
Push-Location (Join-Path $repoRoot 'packaging/dmgpack')
try {
    & $goExe build -o $helper .
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
finally { Pop-Location }

$rids = if ($Rid -eq 'both') { @('osx-x64', 'osx-arm64') } else { @($Rid) }
foreach ($targetRid in $rids) {
    $label = if ($targetRid -eq 'osx-x64') { 'Intel-x64' } else { 'AppleSilicon-arm64' }
    $stage = Join-Path $artifactsRoot "bundle-$targetRid"
    $output = Join-Path $artifactsRoot "ShareCon-macOS-$label.dmg"
    $partial = $output + '.partial'
    & $helper $stage $partial
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Move-Item -LiteralPath $partial -Destination $output -Force
    Write-Host "Built $output"
}
