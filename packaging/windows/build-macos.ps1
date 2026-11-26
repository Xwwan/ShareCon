param(
    [ValidateSet('both', 'osx-x64', 'osx-arm64')]
    [string]$Rid = 'both',
    [string]$RestoreSource = 'https://api.nuget.org/v3/index.json'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$artifactsRoot = [System.IO.Path]::GetFullPath((Join-Path $repoRoot 'artifacts'))
$project = Join-Path $repoRoot 'ShareCon.App/ShareCon.App.csproj'
$plist = Join-Path $repoRoot 'packaging/macos/Info.plist'
$entitlements = Join-Path $repoRoot 'packaging/macos/ShareCon.entitlements'
$rids = if ($Rid -eq 'both') { @('osx-x64', 'osx-arm64') } else { @($Rid) }

foreach ($targetRid in $rids) {
    $publishDir = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot "$targetRid-standalone"))
    $stageDir = [System.IO.Path]::GetFullPath((Join-Path $artifactsRoot "bundle-$targetRid"))
    $prefix = $artifactsRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar
    foreach ($target in @($publishDir, $stageDir)) {
        if (-not $target.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Refusing to remove a directory outside artifacts: $target"
        }
        if (Test-Path -LiteralPath $target) {
            Remove-Item -LiteralPath $target -Recurse -Force
        }
    }

    dotnet publish $project -c Release -r $targetRid --self-contained true -p:Version=0.1.0-beta.1 -o $publishDir --source $RestoreSource
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    $bundle = Join-Path $stageDir 'ShareCon.app'
    $contents = Join-Path $bundle 'Contents'
    $macosDir = Join-Path $contents 'MacOS'
    New-Item -ItemType Directory -Path $macosDir -Force | Out-Null
    Get-ChildItem -LiteralPath $publishDir -Force | Copy-Item -Destination $macosDir -Recurse -Force
    Copy-Item -LiteralPath $plist -Destination (Join-Path $contents 'Info.plist')
    Copy-Item -LiteralPath $entitlements -Destination (Join-Path $contents 'ShareCon.entitlements')

    $label = if ($targetRid -eq 'osx-x64') { 'Intel-x64' } else { 'AppleSilicon-arm64' }
    $zip = Join-Path $artifactsRoot "ShareCon-macOS-$label.zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    $archive = [System.IO.Compression.ZipFile]::Open($zip, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in (Get-ChildItem -LiteralPath $bundle -File -Recurse)) {
            $relative = $file.FullName.Substring($stageDir.Length + 1).Replace('\', '/')
            $entry = $archive.CreateEntry($relative, [System.IO.Compression.CompressionLevel]::Optimal)
            $inputStream = [System.IO.File]::OpenRead($file.FullName)
            $outputStream = $entry.Open()
            try { $inputStream.CopyTo($outputStream) }
            finally { $outputStream.Dispose(); $inputStream.Dispose() }
        }
    }
    finally { $archive.Dispose() }
    Write-Host "Built $zip"
}
