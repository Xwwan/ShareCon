$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$seven = 'C:\Program Files\7-Zip\7z.exe'
if (-not (Test-Path $seven)) { throw '7-Zip is required to verify DMG images.' }
foreach ($item in @(@('osx-x64', 'Intel-x64', '07-00-00-01'), @('osx-arm64', 'AppleSilicon-arm64', '0C-00-00-01'))) {
    $rid, $label, $cpu = $item
    $bundle = Join-Path $root "artifacts/bundle-$rid/ShareCon.app/Contents"
    $apphost = Join-Path $bundle 'MacOS/ShareCon.App'
    $plist = Join-Path $bundle 'Info.plist'
    $entitlements = Join-Path $bundle 'ShareCon.entitlements'
    $web = Join-Path $bundle 'MacOS/wwwroot/index.html'
    foreach ($required in @($apphost, $plist, $entitlements, $web)) {
        if (-not (Test-Path $required)) { throw "Missing app content: $required" }
    }
    $bytes = [IO.File]::ReadAllBytes($apphost)
    if ([BitConverter]::ToString($bytes[0..3]) -ne 'CF-FA-ED-FE' -or
        [BitConverter]::ToString($bytes[4..7]) -ne $cpu) { throw "Wrong Mach-O CPU in $apphost" }
    $info = Get-Content -LiteralPath $plist -Raw -Encoding UTF8
    if ($info -notmatch '0.1.0-beta.1' -or $info -notmatch 'NSInputMonitoringUsageDescription' -or
        $info -notmatch 'NSLocalNetworkUsageDescription') { throw "Missing version or permission declaration in $plist" }
    if ((Get-Content -LiteralPath $entitlements -Raw -Encoding UTF8) -notmatch 'com.apple.security.cs.allow-jit') {
        throw "Missing JIT entitlement in $entitlements"
    }
    $dmg = Join-Path $root "artifacts/ShareCon-macOS-$label.dmg"
    & $seven t $dmg | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "DMG integrity failed: $dmg" }
    $details = & $seven l -slt $dmg
    $modeEntry = $details | Select-String -SimpleMatch 'Path = ShareCon\ShareCon.app\Contents\MacOS\ShareCon.App' -Context 0,8 | Select-Object -First 1
    if (-not $modeEntry -or -not ($modeEntry.Context.PostContext -contains 'Mode = -rwxr-xr-x')) {
        throw "Apphost executable mode is missing in $dmg"
    }
    $extract = [IO.Path]::GetFullPath((Join-Path $root ".tmp/dmg-verify-$rid"))
    $safeRoot = [IO.Path]::GetFullPath((Join-Path $root '.tmp')) + [IO.Path]::DirectorySeparatorChar
    if (-not $extract.StartsWith($safeRoot, [StringComparison]::OrdinalIgnoreCase)) { throw "Unsafe verification path: $extract" }
    if (Test-Path -LiteralPath $extract) { Remove-Item -LiteralPath $extract -Recurse -Force }
    $inner = @('MacOS/ShareCon.App', 'Info.plist', 'ShareCon.entitlements', 'MacOS/wwwroot/index.html')
    foreach ($relative in $inner) {
        $archivePath = 'ShareCon\ShareCon.app\Contents\' + $relative.Replace('/', '\')
        & $seven x -y "-o$extract" $dmg $archivePath | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Cannot extract $archivePath from $dmg" }
        $actual = Join-Path $extract $archivePath
        $expected = Join-Path $bundle $relative
        if ((Get-FileHash -LiteralPath $actual -Algorithm SHA256).Hash -ne
            (Get-FileHash -LiteralPath $expected -Algorithm SHA256).Hash) {
            throw "DMG content differs from staged app: $archivePath"
        }
    }
    Remove-Item -LiteralPath $extract -Recurse -Force
    $stream = [IO.File]::OpenRead($dmg)
    try {
        $stream.Seek(-512, [IO.SeekOrigin]::End) | Out-Null
        $trailer = New-Object byte[] 4
        $stream.Read($trailer, 0, 4) | Out-Null
        if ([Text.Encoding]::ASCII.GetString($trailer) -ne 'koly') { throw "Invalid UDIF trailer: $dmg" }
    } finally { $stream.Dispose() }
    Write-Host "Verified $label DMG: app content, Mach-O CPU, permission declarations, UDIF trailer, 7-Zip integrity."
}
