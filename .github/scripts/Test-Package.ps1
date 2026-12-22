#requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')]
    [string]$Version
)

$ErrorActionPreference = 'Stop'
$name = "OpenCodeGoAdapter-$Version-win-x64"
$zip = (Resolve-Path "artifacts/$Version/single-file/$name.zip").Path
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ((Get-Content "$zip.sha256" -Raw).Trim() -cne "$hash  $name.zip") {
    throw 'Unexpected checksum or archive name'
}

$root = Join-Path (Split-Path $zip) ([guid]::NewGuid().ToString('N'))
Expand-Archive -LiteralPath $zip -DestinationPath $root
$dir = Join-Path $root $name
$files = Get-ChildItem $root -Recurse -File -Force
if ($files.Count -ne 2 -or !(Test-Path "$dir/LICENSE.txt" -PathType Leaf)) {
    throw 'Unexpected archive contents'
}

$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try {
    $listener.Start()
    $url = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
} finally {
    $listener.Stop()
}

$start = [Diagnostics.ProcessStartInfo]::new("$dir/OpenCodeGoAdapter.exe")
$start.WorkingDirectory = $dir
$start.UseShellExecute = $false
$start.RedirectStandardInput = $true
$start.ArgumentList.Add('--data-directory')
$start.ArgumentList.Add("$root/profile")
$start.Environment['OpenCodeAdapter__ListenUrl'] = $url
$start.Environment['OpenCodeAdapter__UpstreamBaseUrl'] = 'https://mock.invalid/v1/'
$start.Environment['OpenCodeAdapter__AdapterKey'] = 'local-' + [guid]::NewGuid()
$start.Environment['OpenCodeAdapter__UpstreamApiKey'] = 'mock-' + [guid]::NewGuid()
$process = [Diagnostics.Process]::Start($start)
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    do {
        if ($process.HasExited) { throw "Adapter exited with code $($process.ExitCode)" }
        try {
            $health = Invoke-RestMethod "$url/health" -NoProxy -TimeoutSec 2
            break
        } catch {
            if ([DateTime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Milliseconds 250
        }
    } while ($true)
    if ($health.status -ne 'ok' -or $health.version -cne $Version) { throw 'Unexpected /health response' }
    foreach ($route in @{ models = 'GET'; 'chat/completions' = 'POST' }.GetEnumerator()) {
        $response = Invoke-WebRequest "$url/v1/$($route.Key)" -Method $route.Value -NoProxy -TimeoutSec 5 -SkipHttpErrorCheck
        if ($response.StatusCode -ne 401) { throw "Expected HTTP 401 for $($route.Key)" }
    }
    Write-Host "Verified $name.zip, /health and local authorization."
} finally {
    if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
    $process.Dispose()
}
