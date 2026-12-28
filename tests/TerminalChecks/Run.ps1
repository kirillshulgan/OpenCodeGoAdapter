# Run through Test-Stage5.ps1 only. Never copy console contents to the report.
$ErrorActionPreference = 'Stop'
$root = $PWD.Path
if ((Split-Path $root -Leaf) -notmatch '^[0-9a-f]{32}$' -or !(Test-Path -LiteralPath "$root/AdapterCLI.exe")) {
    throw 'Use tests/Test-Stage5.ps1 to prepare an isolated test directory.'
}
$report = Join-Path $root 'result.txt'
$adapter = $null

function Wait-Frame([string]$text) {
    for ($i = 0; $i -lt 100; $i++) {
        if ($adapter.HasExited) { throw "Unexpected exit $($adapter.ExitCode)" }
        if ([ConsoleProbe]::Contains($text)) { return }
        Start-Sleep -Milliseconds 60
    }
    throw "Missing frame marker '$text' at width $([Console]::WindowWidth)"
}

function Send-Key([ConsoleKey]$key, [string]$marker, [int]$character = 0, [switch]$Control) {
    [ConsoleProbe]::Send($adapter.Id, $key, $character, $Control)
    if ($marker) { Wait-Frame $marker }
}

function Start-Adapter([switch]$Setup, [string]$Exe = "$root/AdapterCLI.exe", [string]$Directory = "$root/data") {
    $info = [Diagnostics.ProcessStartInfo]::new($Exe)
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $root
    $info.ArgumentList.Add('--data-directory')
    $info.ArgumentList.Add($Directory)
    $info.Environment.Clear()
    foreach ($key in 'SystemRoot','WINDIR','TEMP','TMP','USERPROFILE','LOCALAPPDATA','ProgramFiles','ProgramData','DOTNET_ROOT','DOTNET_ROOT_X64') {
        $value = [Environment]::GetEnvironmentVariable($key)
        if ($value) { $info.Environment[$key] = $value }
    }
    $info.Environment['OpenCodeAdapter__ListenUrl'] = $url
    $info.Environment['OpenCodeAdapter__UpstreamBaseUrl'] = 'https://mock.invalid/v1/'
    if (!$Setup) {
        $info.Environment['OpenCodeAdapter__AdapterKey'] = 'local-' + [guid]::NewGuid()
        $info.Environment['OpenCodeAdapter__UpstreamApiKey'] = 'mock-' + [guid]::NewGuid()
    }
    [Console]::Clear()
    return [Diagnostics.Process]::Start($info)
}

function Assert-Exit {
    if (!$adapter.WaitForExit(8000) -or $adapter.ExitCode -ne 0) { throw 'Expected a graceful exit' }
    if (![Console]::CursorVisible) { throw 'Cursor was not restored' }
    $adapter.Dispose()
    $script:adapter = $null
}

try {
    Add-Type -Path "$PSScriptRoot/ConsoleProbe.cs"
    [ConsoleProbe]::CheckOwner(0)
    $null = New-Item -ItemType Directory -Path "$root/data"
    '{"Language":"en","RefreshIntervalMs":100,"DisplayMode":"Dashboard"}' | Set-Content "$root/data/consolesettings.json"
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        $url = "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
    } finally { $listener.Stop() }
    [Console]::CursorVisible = $true
    $adapter = Start-Adapter -Setup
    Wait-Frame 'First launch'
    Send-Key Escape
    Assert-Exit
    if (Test-Path "$root/data/credentials.json") { throw 'Cancelled setup created credentials' }
    'First launch and cancellation OK' | Add-Content $report

    [Console]::SetWindowSize(64, 22)
    [Console]::SetBufferSize(64, 22)
    $adapter = Start-Adapter
    Wait-Frame 'RUNNING'
    if ([Console]::CursorVisible) { throw 'Expected hidden cursor on Dashboard' }
    foreach ($iteration in 1..2) {
        Send-Key F1 'F5 Clear'
        Send-Key F2 'Application settings'
        Send-Key P 'Address changes' 112
        Send-Key Escape 'Application settings'
        Send-Key Escape 'RUNNING'
        Send-Key F3 'Chat sessions'
        Send-Key Escape 'RUNNING'
        Send-Key F4 'Overall statistics'
        Send-Key Escape 'RUNNING'
        Send-Key F12 '/    Connection'
        Send-Key Escape 'RUNNING'
        Send-Key K '/    Connection' 11 -Control
        Send-Key Escape 'RUNNING'
    }
    Send-Key F5 'Clear request history?'
    Send-Key Escape 'RUNNING'
    Send-Key F6 'РАБОТАЕТ'
    Send-Key F6 'RUNNING'
    Send-Key F7 'PAUSED'
    Send-Key F7 'RUNNING'
    Send-Key F8 'Switch to console logs?'
    Send-Key Escape 'RUNNING'
    Send-Key F9 'Restore default settings?'
    Send-Key Escape 'RUNNING'
    Send-Key F10 'Exit application?'
    Send-Key Enter
    Assert-Exit
    '64x22, repeated navigation, F1-F10, F12, Ctrl+K, language and cursor OK' | Add-Content $report

    $adapter = Start-Adapter
    Wait-Frame 'RUNNING'
    [ConsoleProbe]::Interrupt($adapter.Id)
    Assert-Exit
    'Ctrl+C and cursor restoration OK' | Add-Content $report

    $original = "$root/baseline/OpenCodeGoAdapter-0.0.2-win-x64/OpenCodeGoAdapter.exe"
    if (Test-Path -LiteralPath $original) {
        $legacy = (New-Item -ItemType Directory -Path "$root/legacy").FullName
        '{"Language":"en","RefreshIntervalMs":100,"DisplayMode":"Dashboard"}' | Set-Content "$legacy/consolesettings.json"
        $adapter = Start-Adapter -Setup -Exe $original -Directory $legacy
        Wait-Frame 'First launch'
        Send-Key F2 'Local key generated'
        Send-Key DownArrow
        Send-Key Enter 'Input is hidden'
        foreach ($letter in 'mockprovider'.ToCharArray()) {
            Send-Key ([ConsoleKey]::Parse([ConsoleKey], "$letter", $true)) '' ([int]$letter)
        }
        Send-Key Enter 'First launch'
        Send-Key F5 'RUNNING'
        Send-Key F2 'Application settings'
        Send-Key P 'Address changes' 112
        Send-Key I 'Restart the adapter' 105
        Send-Key Escape 'Application settings'
        Send-Key Escape 'RUNNING'
        Send-Key F10 'Exit application?'
        Send-Key Enter
        Assert-Exit

        $saved = Get-Content "$legacy/credentials.json" -Raw | ConvertFrom-Json
        if ($saved.Protection -ne 'WindowsDpapi') { throw 'Expected DPAPI' }
        $credentials = (Get-FileHash "$legacy/credentials.json").Hash
        $standalone = (New-Item -ItemType Directory -Path "$root/standalone").FullName
        Copy-Item -LiteralPath "$legacy/credentials.json", "$legacy/consolesettings.json" -Destination $standalone
        $files = Get-ChildItem $legacy -File | Where-Object { $_.Name -ne 'consolesettings.json' }
        $before = ($files | Get-FileHash).Hash -join ','
        foreach ($data in $standalone, $legacy) {
            $adapter = Start-Adapter -Setup -Directory $data
            Wait-Frame 'RUNNING'
            if ($data -eq $legacy) {
                Send-Key F12 'Profile keys'
            } else {
                Send-Key F12 '/    Connection'
            }
            Send-Key Escape 'RUNNING'
            Send-Key F10 'Exit application?'
            Send-Key Enter
            Assert-Exit
        }
        if (($files | Get-FileHash).Hash -join ',' -cne $before -or
            (Get-FileHash "$standalone/credentials.json").Hash -cne $credentials) {
            throw 'Legacy profile or keys changed'
        }
        'Stage 0 wizard, DPAPI, import and both upgrades OK' | Add-Content $report
    }
} catch {
    $_.Exception.Message | Add-Content $report
    exit 1
} finally {
    if ($adapter) {
        if (!$adapter.HasExited) { $adapter.Kill(); $adapter.WaitForExit() }
        $adapter.Dispose()
    }
}
