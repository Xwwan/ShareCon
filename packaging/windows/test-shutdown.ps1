param([string]$Executable)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
if (-not $Executable) { $Executable = Join-Path $repoRoot 'artifacts/win-x64/ShareCon.App.exe' }
$Executable = (Resolve-Path -LiteralPath $Executable).Path

function Get-FreeTcpPort {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try { return ([Net.IPEndPoint]$listener.LocalEndpoint).Port }
    finally { $listener.Stop() }
}

$webPort = Get-FreeTcpPort
do { $inputPort = Get-FreeTcpPort } while ($inputPort -eq $webPort)
$testDir = Join-Path $repoRoot ('.tmp/shutdown-smoke-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $testDir -Force | Out-Null
$settings = @{
    DeviceId = [Guid]::NewGuid().ToString('N')
    Name = 'ShareCon shutdown smoke test'
    ListenPort = $inputPort
    Peers = @()
} | ConvertTo-Json -Depth 5
[IO.File]::WriteAllText((Join-Path $testDir 'sharecon.settings.json'), $settings,
    [Text.UTF8Encoding]::new($false))

$started = $null
$http = [Net.Http.HttpClient]::new()
$baseUrl = "http://127.0.0.1:$webPort"
try {
    $arguments = '--data-dir "' + $testDir + '" --web-port ' + $webPort + ' --no-browser'
    $started = Start-Process -FilePath $Executable -ArgumentList $arguments -PassThru -WindowStyle Hidden
    $html = $null
    for ($attempt = 0; $attempt -lt 40; $attempt++) {
        if ($started.HasExited) { throw "ShareCon exited during startup: $($started.ExitCode)" }
        try {
            $response = $http.GetAsync($baseUrl + '/').GetAwaiter().GetResult()
            if ($response.IsSuccessStatusCode) {
                $html = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
                break
            }
        }
        catch [Net.Http.HttpRequestException] { }
        Start-Sleep -Milliseconds 200
    }
    if (-not $html) { throw 'Management page did not start' }
    $tokenMatch = [regex]::Match($html, 'name="sharecon-token" content="([0-9A-F]{64})"')
    if (-not $tokenMatch.Success) { throw 'CSRF token missing from management page' }

    $withoutToken = $http.PostAsync($baseUrl + '/api/shutdown',
        [Net.Http.StringContent]::new('{}', [Text.Encoding]::UTF8, 'application/json'))
    $blocked = $withoutToken.GetAwaiter().GetResult()
    if ([int]$blocked.StatusCode -ne 403 -or $started.HasExited) {
        throw "Unauthenticated shutdown was not blocked: $([int]$blocked.StatusCode)"
    }

    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post,
        $baseUrl + '/api/shutdown')
    $request.Headers.Add('X-ShareCon-Token', $tokenMatch.Groups[1].Value)
    $request.Content = [Net.Http.StringContent]::new('{}', [Text.Encoding]::UTF8, 'application/json')
    $accepted = $http.SendAsync($request).GetAwaiter().GetResult()
    if (-not $accepted.IsSuccessStatusCode) {
        throw "Authenticated shutdown failed: $([int]$accepted.StatusCode)"
    }
    if (-not $started.WaitForExit(10000)) { throw 'Process did not exit after shutdown response' }
    if ($started.ExitCode -ne 0) { throw "Process exited with code $($started.ExitCode)" }
    Write-Host 'Shutdown smoke test passed: missing token 403; valid token 200; process exited 0.'
}
finally {
    $http.Dispose()
    if ($started -and -not $started.HasExited) {
        Stop-Process -Id $started.Id -Force -ErrorAction SilentlyContinue
    }
    $resolved = [IO.Path]::GetFullPath($testDir)
    $expectedRoot = [IO.Path]::GetFullPath((Join-Path $repoRoot '.tmp')) + [IO.Path]::DirectorySeparatorChar
    if (-not $resolved.StartsWith($expectedRoot, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to remove path outside test root: $resolved"
    }
    if (Test-Path -LiteralPath $resolved) { Remove-Item -LiteralPath $resolved -Recurse -Force }
}
