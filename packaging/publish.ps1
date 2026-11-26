param(
    [Parameter(Mandatory = $true)][switch]$ConfirmPublish,
    [switch]$PushOnly,
    [string]$Repository = 'Xwwan/ShareCon'
)
$ErrorActionPreference = 'Stop'
if (-not $ConfirmPublish) { throw 'Explicit -ConfirmPublish approval is required' }
$root = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$branch = 'release/v0.1.0-beta.1'
$tag = 'v0.1.0-beta.1'
$assets = @(
    (Join-Path $root 'artifacts/ShareCon-0.1.0-beta.1-win-x64-setup.exe'),
    (Join-Path $root 'artifacts/ShareCon-macOS-Intel-x64.dmg'),
    (Join-Path $root 'artifacts/ShareCon-macOS-AppleSilicon-arm64.dmg'),
    (Join-Path $root 'artifacts/SHA256SUMS.txt')
)
Push-Location $root
try {
    if ((git branch --show-current) -ne $branch) { throw "Switch to $branch first" }
    if (git status --porcelain) { throw 'Commit or discard local changes before publishing' }
    if ((git remote get-url origin) -ne "git@github.com:$Repository.git") { throw 'Origin does not match the approved repository' }
    if (-not $PushOnly -and -not (Get-Command gh -ErrorAction SilentlyContinue)) {
        throw 'Install and authenticate GitHub CLI (gh) to create a Release; use -PushOnly for SSH Git push alone'
    }
    foreach ($asset in $assets) { if (-not (Test-Path -LiteralPath $asset)) { throw "Missing release asset: $asset" } }
    foreach ($line in (Get-Content -LiteralPath $assets[3] -Encoding UTF8)) {
        $fields = $line -split '  ', 2
        $file = Join-Path (Join-Path $root 'artifacts') $fields[1]
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant() -ne $fields[0]) {
            throw "Checksum mismatch: $file"
        }
    }
    if (-not $PushOnly) {
        & gh auth status
        if ($LASTEXITCODE -ne 0) { throw 'GitHub CLI is not authenticated for Release creation' }
    }
    & git push origin "HEAD:refs/heads/main" "HEAD:refs/heads/$branch"
    if ($LASTEXITCODE -ne 0) { throw 'Git push failed; no release was created' }
    if ($PushOnly) { Write-Host 'Branches pushed over SSH; GitHub Release was not created.'; return }
    & gh release create $tag @assets --repo $Repository --target $branch --prerelease `
        --title 'ShareCon v0.1.0-beta.1' --notes-file (Join-Path $root 'docs/release-notes-v0.1.0-beta.1.md')
    if ($LASTEXITCODE -ne 0) { throw 'GitHub Release creation failed' }
} finally { Pop-Location }
