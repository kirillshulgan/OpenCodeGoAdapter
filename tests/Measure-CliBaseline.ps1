#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+$')] [string]$Version = '0.0.2',
    [ValidateSet('OpenCodeGoAdapter.exe','AdapterCLI.exe')] [string]$Executable = 'AdapterCLI.exe',
    [ValidateRange(1, 21)] [int]$Samples = 5
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows x64 is required for the DPAPI fixture.' }
$repo = Split-Path $PSScriptRoot
$name = "OpenCodeGoAdapter-$Version-win-x64"
$zip = Join-Path $repo "artifacts/$Version/single-file/$name.zip"
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
if ((Get-Content -LiteralPath "$zip.sha256" -Raw).Trim() -cne "$hash  $name.zip") { throw 'SHA-256 mismatch' }
$run = Join-Path $repo ("artifacts/stage0/" + [guid]::NewGuid().ToString('N'))
Expand-Archive -LiteralPath $zip -DestinationPath $run
$dir = Join-Path $run $name
$exe = Join-Path $dir $Executable
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Missing $Executable" }
$handler = [Net.Http.HttpClientHandler]::new()
$handler.UseProxy = $false
$handler.AllowAutoRedirect = $false
$client = [Net.Http.HttpClient]::new($handler)
$client.Timeout = [TimeSpan]::FromSeconds(2)

function Request-LocalAdapter([string]$Url, [int]$Expected, [string]$Key, [string]$HostOverride) {
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Get, $Url)
    $response = $null
    try {
        if ($Key) { $request.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $Key) }
        if ($HostOverride) { $request.Headers.Host = $HostOverride }
        $response = $client.Send($request)
        if ([int]$response.StatusCode -ne $Expected) { throw "$Url expected $Expected, got $([int]$response.StatusCode)" }
        return $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    } finally {
        if ($response) { $response.Dispose() }
        $request.Dispose()
    }
}

function Invoke-AdapterSample([string]$Scenario, [int]$Number) {
    $data = (New-Item -ItemType Directory -Path "$run/$Scenario-$Number").FullName
    $first = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $second = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $first.Start()
        $second.Start()
        $url = "http://127.0.0.1:$($first.LocalEndpoint.Port)"
        $other = "http://127.0.0.1:$($second.LocalEndpoint.Port)"
    } finally {
        $first.Stop()
        $second.Stop()
    }

    $start = [Diagnostics.ProcessStartInfo]::new($exe)
    $start.WorkingDirectory = $dir
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $start.StandardErrorEncoding = [Text.Encoding]::UTF8
    $start.ArgumentList.Add('--data-directory')
    $start.ArgumentList.Add($data)
    $start.Environment.Clear()
    foreach ($var in 'SystemRoot','TEMP','TMP','USERPROFILE','LOCALAPPDATA','ProgramFiles','ProgramData','DOTNET_ROOT','DOTNET_ROOT_X64') {
        $v = [Environment]::GetEnvironmentVariable($var)
        if ($v) { $start.Environment[$var] = $v }
    }
    $start.Environment['OpenCodeAdapter__ListenUrl'] = $url
    $start.Environment['OpenCodeAdapter__UpstreamBaseUrl'] = 'https://mock.invalid/v1/'
    if ($Scenario -eq 'legacy') {
        $start.Environment['OpenCodeAdapter__AdapterKey'] = 'local-' + [guid]::NewGuid()
        $start.Environment['OpenCodeAdapter__UpstreamApiKey'] = 'test-' + [guid]::NewGuid()
    }
    if ($Scenario -eq 'profiles') {
        foreach ($ref in 'LOCAL_A','LOCAL_B','LOCAL_C','KEY_A','KEY_B','KEY_C') {
            $start.Environment[$ref] = 'test-' + [guid]::NewGuid()
        }
        $id = 'dpapi_' + [guid]::NewGuid().ToString('N')
        $cipher = [Security.Cryptography.ProtectedData]::Protect(
            [Text.Encoding]::UTF8.GetBytes('test-' + [guid]::NewGuid()),
            [Text.Encoding]::UTF8.GetBytes($id), [Security.Cryptography.DataProtectionScope]::CurrentUser)
        [IO.File]::WriteAllBytes("$data/$id.bin", $cipher)
        $profiles = @(
            @{ Url="$url/go/v1"; LocalKeyEnv='LOCAL_A'; KeyEnvs=@('KEY_A',$id); Selection='Pinned'; SelectedKey=$id }
            @{ Url="$url/chatgpt/v1"; LocalKeyEnv='LOCAL_B'; KeyEnvs=@('KEY_B'); Compatibility='Off' }
            @{ Url="$other/go/v1"; LocalKeyEnv='LOCAL_C'; KeyEnvs=@('KEY_C'); Compatibility='Copilot' }
        )
        foreach ($p in $profiles) { $p.UpstreamBaseUrl = 'https://mock.invalid/v1/' }
        $profiles | ConvertTo-Json -Depth 5 | Set-Content "$data/profiles.json" -Encoding utf8
        $settings = Get-Content "$run/empty-0/consolesettings.json" -Raw | ConvertFrom-Json
        $settings | Add-Member -NotePropertyName Language -NotePropertyValue 'en' -Force
        $settings | ConvertTo-Json -Depth 10 | Set-Content "$data/consolesettings.json" -Encoding utf8
    }
    $watch = [Diagnostics.Stopwatch]::StartNew()
    $process = [Diagnostics.Process]::Start($start)
    try {
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if ($Scenario -eq 'empty') {
            if (!$process.WaitForExit(10000) -or $process.ExitCode -ne 1 -or
                $stderr.Result -notmatch 'Нет действующей пары ключей' -or
                (Test-Path "$data/credentials.json")) { throw 'Unexpected first run without input' }
            return
        }
        while ($true) {
            if ($process.HasExited -or $watch.Elapsed.TotalSeconds -gt 20) { throw "$Scenario failed to start" }
            try {
                $body = Request-LocalAdapter "$url/health" 200
                $watch.Stop()
                break
            } catch [Net.Http.HttpRequestException] { Start-Sleep -Milliseconds 20 }
        }
        $health = $body | ConvertFrom-Json
        if ($health.status -ne 'ok' -or $health.version -cne $Version) { throw 'Invalid health response' }
        if ($Scenario -eq 'profiles') {
            foreach ($p in $profiles) {
                $local = $start.Environment[$p.LocalKeyEnv]
                $slots = Request-LocalAdapter "$($p.Url)/keys/usage" 200 $local 'example.invalid:9999' | ConvertFrom-Json
                if (@($slots).Count -ne $p.KeyEnvs.Count) { throw 'Incorrect pool size' }
            }
            $null = Request-LocalAdapter "$url/go/v1/keys/usage" 401 $start.Environment['LOCAL_B']
            $null = Request-LocalAdapter "$other/chatgpt/v1/models" 404
            $null = Request-LocalAdapter "$url/v1/models" 404
        } else {
            $null = Request-LocalAdapter "$url/v1/models" 401
            $null = Request-LocalAdapter "$url/unknown" 404
            if (Test-Path "$data/profiles.json") { throw 'Unexpected implicit migration' }
        }
        for ($i = 0; $i -lt 100; $i++) { $null = Request-LocalAdapter "$url/health" 200 }
        Start-Sleep -Milliseconds 1000
        $process.Refresh()
        if ($process.HasExited) { throw 'Unexpected exit after warmup' }
        $result = [pscustomobject]@{
            Scenario=$Scenario; Sample=$Number; StartupMs=[math]::Round($watch.Elapsed.TotalMilliseconds,1)
            WorkingSetMiB=[math]::Round($process.WorkingSet64 / 1MB,2)
            PrivateMiB=[math]::Round($process.PrivateMemorySize64 / 1MB,2)
        }
    } finally {
        if (!$process.HasExited) { $process.Kill($true); $process.WaitForExit() }
        $process.Dispose()
    }
    $marker = if ($Scenario -eq 'legacy') { 'Язык интерфейса\s*:\s*RU' } else { 'Interface language\s*:\s*EN' }
    if ($stdout.Result -notmatch $marker) { throw "Startup language mismatch for $Scenario" }
    return $result
}

try {
    Invoke-AdapterSample empty 0
    $results = foreach ($n in 1..$Samples) {
        Invoke-AdapterSample legacy $n
        Invoke-AdapterSample profiles $n
    }
    $report = [ordered]@{
        Version=$Version; Executable=$Executable; Sha256=$hash; ZipBytes=(Get-Item $zip).Length
        Files=@(Get-ChildItem $dir -File | Select-Object Name,Length)
        OS=[Environment]::OSVersion.VersionString; PowerShell=$PSVersionTable.PSVersion.ToString()
        EmptyExitCode=1; Measurements=$results
    }
    $report | ConvertTo-Json -Depth 6 | Set-Content "$run/baseline.json" -Encoding utf8
    $results | Format-Table
    Write-Output "$run/baseline.json"
} finally { $client.Dispose() }
