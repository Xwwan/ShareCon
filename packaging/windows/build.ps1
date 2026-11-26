param([ValidateSet('win-x64','win-arm64')][string]$Rid = 'win-x64')
$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$project = Join-Path $repoRoot 'ShareCon.App/ShareCon.App.csproj'
$output = Join-Path $repoRoot "artifacts/$Rid"
dotnet publish $project -c Release -r $Rid --self-contained false -o $output --source $repoRoot
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Built $output/ShareCon.App.exe"
