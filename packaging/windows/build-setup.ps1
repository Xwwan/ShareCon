$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$artifacts = Join-Path $root 'artifacts'
$payload = Join-Path $artifacts 'setup-payload.zip'
$publish = Join-Path $artifacts 'win-x64-installer-payload'
$output = Join-Path $artifacts 'setup-build'
dotnet publish (Join-Path $root 'ShareCon.App/ShareCon.App.csproj') -c Release -r win-x64 --self-contained false -p:Version=0.1.0-beta.1 -o $publish --source $root
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if (Test-Path $payload) { Remove-Item -LiteralPath $payload -Force }
Compress-Archive -Path (Join-Path $publish '*') -DestinationPath $payload -CompressionLevel Optimal
dotnet publish (Join-Path $PSScriptRoot 'ShareCon.Setup/ShareCon.Setup.csproj') -c Release -r win-x64 --self-contained false -o $output --source $root
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$setup = Join-Path $artifacts 'ShareCon-0.1.0-beta.1-win-x64-setup.exe'
$sed = Join-Path $artifacts 'setup.sed'
$files = @(Get-ChildItem -LiteralPath $output -File | Where-Object Name -Like 'ShareCon.Setup.*' | Sort-Object Name)
$strings = @('[Strings]', 'InstallPrompt=', 'DisplayLicense=', 'FinishMessage=', "TargetName=$setup", 'FriendlyName=ShareCon Setup', 'AppLaunched=ShareCon.Setup.exe', 'PostInstallCmd=<None>', 'AdminQuietInstCmd=', 'UserQuietInstCmd=')
$entries = @('[SourceFiles]', "SourceFiles0=$output\", '[SourceFiles0]')
for ($i = 0; $i -lt $files.Count; $i++) {
    $strings += ('FILE{0}="{1}"' -f $i, $files[$i].Name)
    $entries += ('%FILE{0}%=' -f $i)
}
$header = @('[Version]', 'Class=IEXPRESS', 'SEDVersion=3', '[Options]', 'PackagePurpose=InstallApp', 'ShowInstallProgramWindow=1', 'HideExtractAnimation=1', 'UseLongFileName=1', 'InsideCompressed=0', 'CAB_FixedSize=0', 'CAB_ResvCodeSigning=0', 'RebootMode=N', 'InstallPrompt=%InstallPrompt%', 'DisplayLicense=%DisplayLicense%', 'FinishMessage=%FinishMessage%', 'TargetName=%TargetName%', 'FriendlyName=%FriendlyName%', 'AppLaunched=%AppLaunched%', 'PostInstallCmd=%PostInstallCmd%', 'AdminQuietInstCmd=%AdminQuietInstCmd%', 'UserQuietInstCmd=%UserQuietInstCmd%', 'SourceFiles=SourceFiles')
[IO.File]::WriteAllLines($sed, @($header + $strings + $entries), [Text.Encoding]::ASCII)
if (Test-Path $setup) { Remove-Item -LiteralPath $setup -Force }
& "$env:WINDIR\System32\iexpress.exe" /N /Q /M $sed
for ($attempt = 0; $attempt -lt 60 -and -not (Test-Path $setup); $attempt++) {
    Start-Sleep -Milliseconds 500
}
if (-not (Test-Path $setup) -or (Get-Item $setup).Length -lt 100000) { throw "IExpress failed to build $setup" }
$lastLength = -1
$stable = 0
for ($attempt = 0; $attempt -lt 60 -and $stable -lt 3; $attempt++) {
    $length = (Get-Item -LiteralPath $setup).Length
    if ($length -eq $lastLength) { $stable++ } else { $stable = 0; $lastLength = $length }
    Start-Sleep -Milliseconds 500
}
if ($stable -lt 3) { throw "IExpress output did not stabilize: $setup" }
Write-Host "Built $setup"
