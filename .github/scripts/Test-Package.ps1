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

$start = [Diagnostics.ProcessStartInfo]::new("$dir/AdapterCLI.exe")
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

# Exercise real Kestrel listeners without contacting a provider.
$listener.Start()
try {
    $second = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
} finally {
    $listener.Stop()
}
if ($second -eq $url) { throw 'Expected distinct ports' }
$profiles = @(
    @{ Url = "$url/go/v1"; LocalKeyEnv = 'LOCAL_A'; KeyEnvs = @('PROVIDER_A','PROVIDER_B') }
    @{ Url = "$url/chatgpt/v1"; LocalKeyEnv = 'LOCAL_B'; KeyEnvs = @('PROVIDER_B') }
    @{ Url = "$second/go/v1"; LocalKeyEnv = 'LOCAL_C'; KeyEnvs = @('PROVIDER_C') }
)
foreach ($profile in $profiles) {
    $profile.UpstreamBaseUrl = 'https://mock.invalid/v1/'
    $start.Environment[$profile.LocalKeyEnv] = 'local-' + [guid]::NewGuid()
    foreach ($key in $profile.KeyEnvs) { $start.Environment[$key] = 'mock-' + [guid]::NewGuid() }
}
$profiles | ConvertTo-Json -Depth 4 | Set-Content "$root/profile/profiles.json" -Encoding utf8
$process = [Diagnostics.Process]::Start($start)
try {
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    do {
        if ($process.HasExited) { throw "Profiles startup failed with code $($process.ExitCode)" }
        try {
            $null = Invoke-RestMethod "$second/health" -NoProxy -TimeoutSec 2
            break
        } catch {
            if ([DateTime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Milliseconds 250
        }
    } while ($true)
    foreach ($profile in $profiles) {
        $headers = @{ Authorization = "Bearer $($start.Environment[$profile.LocalKeyEnv])" }
        $usage = Invoke-RestMethod "$($profile.Url)/keys/usage" -Headers $headers -NoProxy -TimeoutSec 5
        if ($usage.Count -ne $profile.KeyEnvs.Count) { throw 'Wrong key pool' }
        $wrong = Invoke-WebRequest "$($profile.Url)/models" -Headers @{ Authorization = 'Bearer wrong' } -NoProxy -TimeoutSec 5 -SkipHttpErrorCheck
        if ($wrong.StatusCode -ne 401) { throw 'Incorrect profile authorization' }
    }
    foreach ($path in @("$second/chatgpt/v1/models", "$url/v1/models")) {
        $missing = Invoke-WebRequest $path -NoProxy -TimeoutSec 5 -SkipHttpErrorCheck
        if ($missing.StatusCode -ne 404) { throw 'Unexpected route on listener' }
    }
    Write-Host 'Verified three profile routes on two listeners.'
} finally {
    if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
    $process.Dispose()
}
