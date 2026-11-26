$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$installer = Join-Path $root 'artifacts/setup-build/ShareCon.Setup.exe'
$target = Join-Path $root '.tmp/setup-smoke'
if (-not (Test-Path $installer)) { throw 'Build setup first.' }
function Invoke-Setup([string[]]$SetupArguments) {
    & $installer @SetupArguments
    if ($LASTEXITCODE -ne 0) { throw "Installer failed: $SetupArguments" }
}
Invoke-Setup -SetupArguments @('/quiet', '/test-root', $target)
$app = Join-Path $target 'app/ShareCon.App.exe'
if (-not (Test-Path $app)) { throw 'Install did not create application' }
& (Join-Path $PSScriptRoot 'test-shutdown.ps1') -Executable $app
if ($LASTEXITCODE -ne 0) { throw 'Installed app did not shut down cleanly' }
$config = Join-Path $root '.tmp/setup-smoke-user-settings.json'
[IO.File]::WriteAllText($config, 'user settings sentinel', [Text.UTF8Encoding]::new($false))
Invoke-Setup -SetupArguments @('/quiet', '/test-root', $target)
if (-not (Test-Path $app) -or (Get-Content -Encoding UTF8 $config) -ne 'user settings sentinel') { throw 'Upgrade failed or settings changed' }
Invoke-Setup -SetupArguments @('/uninstall', '/quiet', '/test-root', $target)
if (Test-Path $app) { throw 'Uninstall left the app executable' }
if ((Get-Content -Encoding UTF8 $config) -ne 'user settings sentinel') { throw 'Uninstall removed settings' }
Write-Host 'Install, installed-app startup/shutdown, upgrade, settings preservation, uninstall passed (isolated target).'
$bundle = Join-Path $root 'artifacts/ShareCon-0.1.0-beta.1-win-x64-setup.exe'
$wrappedTarget = Join-Path $root '.tmp/setup-wrapper-smoke'
if (-not (Test-Path $bundle)) { throw 'Missing release setup.exe' }
& $bundle ("/C:ShareCon.Setup.exe /quiet /test-root $wrappedTarget") /Q
$wrappedApp = Join-Path $wrappedTarget 'app/ShareCon.App.exe'
for ($attempt = 0; $attempt -lt 40 -and -not (Test-Path $wrappedApp); $attempt++) { Start-Sleep -Milliseconds 250 }
if (-not (Test-Path $wrappedApp)) { throw 'Release setup.exe did not install the app' }
& $bundle ("/C:ShareCon.Setup.exe /quiet /test-root $wrappedTarget") /Q
Start-Sleep -Seconds 2
if (-not (Test-Path $wrappedApp)) { throw 'Release setup.exe upgrade failed' }
Invoke-Setup -SetupArguments @('/uninstall', '/quiet', '/test-root', $wrappedTarget)
if (Test-Path $wrappedApp) { throw 'Release setup.exe installed app was not removed' }
Write-Host 'Release setup.exe extraction, install, and upgrade passed (isolated target).'
