#requires -Version 7.0
param(
    [Parameter(Mandatory)]
    [ValidatePattern('^[0-9]+\.[0-9]+\.[0-9]+$')]
    [string]$Version
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows x64 is required.' }
$name = "OpenCodeGoAdapter-$Version-win-x64"
$zip = (Resolve-Path -LiteralPath "artifacts/$Version/single-file/$name.zip").Path
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ((Get-Content -LiteralPath "$zip.sha256" -Raw).Trim() -cne "$hash  $name.zip") {
    throw 'Unexpected checksum or archive name'
}

# Check the actual entries before extraction, including duplicates and extra directories.
$expected = @("$name/AdapterCLI.exe", "$name/AdapterDesktop.exe", "$name/LICENSE.txt")
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    if ($archive.Entries.Count -ne $expected.Count -or
        (Compare-Object $expected $archive.Entries.FullName -CaseSensitive) -or
        ($archive.Entries | Where-Object Length -eq 0)) {
        throw 'Unexpected archive contents'
    }
} finally { $archive.Dispose() }

$root = Join-Path (Split-Path $zip) ([guid]::NewGuid().ToString('N'))
Expand-Archive -LiteralPath $zip -DestinationPath $root
$data = "$root/test data"
$apps = @('CLI', 'Desktop')
foreach ($app in $apps) {
    $exe = "Adapter$app.exe"
    if ((Get-Item -LiteralPath "$root/$name/$exe").VersionInfo.ProductVersion -cne $Version) {
        throw "Unexpected version for $exe"
    }
    $null = New-Item -ItemType Directory -Path "$root/$app"
    Move-Item -LiteralPath "$root/$name/$exe" -Destination "$root/$app"
}
Write-Host "Verified $name.zip, SHA-256, three entries and both product versions."

function Get-TestAddress {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
    } finally { $listener.Stop() }
}

function New-AdapterStart($app, $address, [switch]$SelfTest, [switch]$Contender) {
    $info = [Diagnostics.ProcessStartInfo]::new("$root/$app/Adapter$app.exe")
    $info.WorkingDirectory = "$root/$app"
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.Environment.Clear()
    foreach ($key in 'SystemRoot','WINDIR','USERPROFILE','LOCALAPPDATA','ProgramFiles','ProgramData','DOTNET_ROOT','DOTNET_ROOT_X64') {
        $value = [Environment]::GetEnvironmentVariable($key)
        if ($value) { $info.Environment[$key] = $value }
    }
    $info.Environment['TEMP'] = $root
    $info.Environment['TMP'] = $root
    $info.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = "$root/native-$app"
    if ($SelfTest) {
        $info.ArgumentList.Add('--self-test')
        return $info
    }
    # Only duplicate Desktop starts use the silent rejection path. No Startup shortcut is registered.
    if ($Contender -and $app -eq 'Desktop') { $info.ArgumentList.Add('--autostart') }
    $info.ArgumentList.Add('--data-directory')
    $info.ArgumentList.Add($data)
    $info.Environment['OpenCodeAdapter__ListenUrl'] = $address
    $info.Environment['OpenCodeAdapter__UpstreamBaseUrl'] = 'https://mock.invalid/v1/'
    $info.Environment['OpenCodeAdapter__AdapterKey'] = 'local-' + [guid]::NewGuid()
    $info.Environment['OpenCodeAdapter__UpstreamApiKey'] = 'mock-' + [guid]::NewGuid()
    return $info
}

function Stop-TestProcess($process) {
    try {
        if (!$process.HasExited) {
            $process.Kill($true)
            if (!$process.WaitForExit(5000)) { throw 'Timeout stopping test process' }
        }
    } finally { $process.Dispose() }
}

function Assert-AdapterExit($info, $label, $code, $timeout) {
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    $process = [Diagnostics.Process]::Start($info)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit($timeout)) { throw "$label timed out" }
        if ($process.ExitCode -ne $code) { throw "$label expected exit $code, got $($process.ExitCode)" }
        if ($info.FileName.EndsWith('AdapterCLI.exe')) {
            if ($code -eq 0 -and !$stdout.Result.Contains("OK  OpenCodeGoAdapter/$Version ")) {
                throw 'Wrong CLI self-test version'
            }
            if ($code -eq 2 -and $stderr.Result -notmatch 'уже работает|already using') {
                throw 'Missing CLI directory conflict message'
            }
        }
    } finally { Stop-TestProcess $process }
}

function Assert-Health($process, $address) {
    $deadline = [DateTime]::UtcNow.AddSeconds(25)
    do {
        if ($process.HasExited) { throw "Owner exited with code $($process.ExitCode)" }
        try {
            $health = Invoke-RestMethod "$address/health" -NoProxy -TimeoutSec 2
            break
        } catch {
            if ([DateTime]::UtcNow -ge $deadline) { throw }
            Start-Sleep -Milliseconds 200
        }
    } while ($true)
    if ($health.status -cne 'ok' -or $health.version -cne $Version -or $process.HasExited) {
        throw "Unexpected /health response at $address"
    }
}

function Get-DataSnapshot {
    (Get-ChildItem -LiteralPath $data -Force -Recurse -File | Sort-Object FullName | ForEach-Object {
        "$($_.FullName):$((Get-FileHash -LiteralPath $_.FullName).Hash)"
    }) -join '|'
}

function Test-Profiles($app, $url, $second) {
    $start = New-AdapterStart $app $url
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
    $profiles | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath "$data/profiles.json" -Encoding utf8
    $process = [Diagnostics.Process]::Start($start)
    try {
        Assert-Health $process $url
        Assert-Health $process $second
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
        Write-Host "$app verified three profile routes on two listeners."
    } finally { Stop-TestProcess $process }
}

foreach ($app in $apps) {
    Assert-AdapterExit (New-AdapterStart $app -SelfTest) "$app standalone self-test" 0 30000
    Write-Host "$app standalone self-test passed."
}

$url = Get-TestAddress
do { $second = Get-TestAddress } while ($second -eq $url)
foreach ($app in $apps) {
    $owner = [Diagnostics.Process]::Start((New-AdapterStart $app $url))
    try {
        Assert-Health $owner $url
        foreach ($route in @{ models = 'GET'; 'chat/completions' = 'POST' }.GetEnumerator()) {
            $response = Invoke-WebRequest "$url/v1/$($route.Key)" -Method $route.Value -NoProxy -TimeoutSec 5 -SkipHttpErrorCheck
            if ($response.StatusCode -ne 401) { throw "Expected HTTP 401 for $($route.Key)" }
        }
        Write-Host "$app verified /health and authorization without profiles."
        $before = Get-DataSnapshot
        foreach ($other in $apps) {
            # A different port prevents a bind failure from masking a broken directory lock.
            Assert-AdapterExit (New-AdapterStart $other $second -Contender) "$app vs $other" 2 15000
            Assert-Health $owner $url
            if ((Get-DataSnapshot) -cne $before) { throw "$other modified data owned by $app" }
            Write-Host "$app owner, $other rejected with exit 2; health and files unchanged."
        }
    } finally { Stop-TestProcess $owner }
}

# Reuse the same data directory and ports after each owner exits.
foreach ($app in $apps) { Test-Profiles $app $url $second }
