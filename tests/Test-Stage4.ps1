#requires -Version 7.2
[CmdletBinding()]
param([string]$PreviewDirectory, [string]$BackgroundChecks)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows x64 is required.' }
if ($BackgroundChecks -and !$PreviewDirectory) { throw 'BackgroundChecks requires PreviewDirectory' }
if ($BackgroundChecks) { $BackgroundChecks = (Resolve-Path -LiteralPath $BackgroundChecks).Path }
$repo = Split-Path $PSScriptRoot
$version = ([xml](Get-Content "$repo/Directory.Build.props" -Raw)).Project.PropertyGroup.Version
$name = "OpenCodeGoAdapter-$version-win-x64"
$root = (New-Item -ItemType Directory -Path "$repo/artifacts/stage4/$([guid]::NewGuid().ToString('N'))").FullName
Expand-Archive -LiteralPath "$repo/artifacts/$version/single-file/$name.zip" -DestinationPath $root
$cli = "$root/$name/AdapterCLI.exe"
$copy = "$root/copied.exe"
Copy-Item -LiteralPath $cli -Destination $copy
$children = [Collections.Generic.List[Diagnostics.Process]]::new()

function Get-TestAddress {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    try {
        $listener.Start()
        "http://127.0.0.1:$($listener.LocalEndpoint.Port)"
    } finally { $listener.Stop() }
}

function Start-TestAdapter($exe, $directory, $url, [switch]$Empty, [switch]$Automatic, [switch]$BackgroundOwner) {
    $info = [Diagnostics.ProcessStartInfo]::new($exe)
    $info.WorkingDirectory = $root
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardInput = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardErrorEncoding = [Text.Encoding]::UTF8
    if ($BackgroundOwner) {
        foreach ($arg in '--background-check', $directory, $url, '--tray-shell') { $info.ArgumentList.Add($arg) }
    } else {
        if ($Automatic) { $info.ArgumentList.Add('--autostart') }
        $info.ArgumentList.Add('--data-directory')
        $info.ArgumentList.Add($directory)
    }
    $info.Environment.Clear()
    foreach ($key in 'SystemRoot','WINDIR','TEMP','TMP','USERPROFILE','LOCALAPPDATA','ProgramFiles','ProgramData','DOTNET_ROOT','DOTNET_ROOT_X64') {
        $value = [Environment]::GetEnvironmentVariable($key)
        if ($value) { $info.Environment[$key] = $value }
    }
    $info.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = "$root/native"
    $info.Environment['OpenCodeAdapter__ListenUrl'] = $url
    $info.Environment['OpenCodeAdapter__UpstreamBaseUrl'] = 'https://mock.invalid/v1/'
    if (!$Empty) {
        $info.Environment['OpenCodeAdapter__AdapterKey'] = 'local-' + [guid]::NewGuid()
        $info.Environment['OpenCodeAdapter__UpstreamApiKey'] = 'mock-' + [guid]::NewGuid()
    }
    $process = [Diagnostics.Process]::Start($info)
    $children.Add($process)
    return $process
}

function Assert-TestExit($process, $code, $pattern) {
    if (!$process.WaitForExit(15000)) { throw "Timeout waiting for exit $code" }
    if ($process.ExitCode -ne $code -or $process.StandardError.ReadToEnd() -notmatch $pattern) {
        throw "Expected $code and '$pattern', received $($process.ExitCode)"
    }
}

function Assert-TestHealth($process, $url) {
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while ([DateTime]::UtcNow -lt $deadline) {
        if ($process.HasExited) { throw "Owner exited with $($process.ExitCode)" }
        try {
            $result = Invoke-RestMethod "$url/health" -NoProxy -TimeoutSec 2
            if ($result.status -eq 'ok' -and $result.version -eq $version) { return }
        } catch { Start-Sleep -Milliseconds 100 }
    }
    throw "Owner unreachable at $url"
}

function Get-TestSnapshot($directory) {
    (Get-ChildItem -LiteralPath $directory -File -Force -Recurse | Sort-Object FullName | ForEach-Object {
        "$($_.FullName):$((Get-FileHash -LiteralPath $_.FullName).Hash)"
    }) -join '|'
}

function Wait-TestWindow($process, $pattern) {
    for ($i = 0; $i -lt 200; $i++) {
        $process.Refresh()
        if ($process.HasExited) { throw "Window process exited with $($process.ExitCode)" }
        if ($process.MainWindowTitle -match $pattern) { return }
        Start-Sleep -Milliseconds 100
    }
    throw "Expected window '$pattern'"
}

function Assert-ManualLaunchRejected($primary, $exe, $directory, $url) {
    $snapshot = Get-TestSnapshot $directory
    $manual = Start-TestAdapter $exe $directory $url
    Wait-TestWindow $manual '^OpenCode Go Adapter$'
    if (!$manual.CloseMainWindow()) { throw 'Cannot dismiss the second Desktop warning' }
    Assert-TestExit $manual 2 '.*'
    Assert-TestHealth $primary $url
    if ((Get-TestSnapshot $directory) -cne $snapshot) { throw 'Manual launch changed data of the running instance' }
}

function Get-TestControl($process, [string]$id, [string]$caption = '') {
    $byProcess = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::ProcessIdProperty, $process.Id)
    $byId = [System.Windows.Automation.PropertyCondition]::new(
        [System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
    for ($i = 0; $i -lt 100; $i++) {
        if ($process.HasExited) { throw "Desktop exited before $id appeared" }
        $windows = [System.Windows.Automation.AutomationElement]::RootElement.FindAll(
            [System.Windows.Automation.TreeScope]::Children, $byProcess)
        foreach ($window in $windows) {
            $control = $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $byId)
            if ($control -and (!$caption -or $control.Current.Name -ceq $caption)) { return $control }
        }
        Start-Sleep -Milliseconds 100
    }
    throw "Desktop control not found: $id $caption"
}

function Invoke-TestButton($button) {
    $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
}

try {
    $data = "$root/Data"
    $a = Get-TestAddress
    do { $b = Get-TestAddress } while ($a -eq $b)
    $first = Start-TestAdapter $cli $data $a
    $second = Start-TestAdapter $copy $data $b
    $deadline = [DateTime]::UtcNow.AddSeconds(15)
    while (!$first.HasExited -and !$second.HasExited -and [DateTime]::UtcNow -lt $deadline) {
        Start-Sleep -Milliseconds 50
    }
    if ($first.HasExited) {
        $first,$second = $second,$first
        $a,$b = $b,$a
    }
    Assert-TestExit $second 2 'уже работает'
    Assert-TestHealth $first $a
    $before = Get-TestSnapshot $data
    Assert-TestExit (Start-TestAdapter $copy ' ' $b) 3 'исключительный доступ'
    $null = New-Item -ItemType Junction -Path "$root/alias" -Target $data
    foreach ($path in '.\Data\', 'data', "$root/alias", "$root/Data/../Data", $data) {
        Assert-TestExit (Start-TestAdapter $copy $path $b -Empty) 2 'уже работает'
        if ((Get-TestSnapshot $data) -cne $before) { throw 'Configuration changed after rejection' }
        Assert-TestHealth $first $a
    }
    Write-Output 'Race, copied executable, path aliases, repeated rejection and health OK'

    $other = Start-TestAdapter $cli "$root/Other" $b
    Assert-TestHealth $other $b
    Assert-TestExit (Start-TestAdapter $cli "$root/PortConflict" $a) 1 ([regex]::Escape($a))
    Assert-TestHealth $first $a
    Assert-TestHealth $other $b
    $other.Kill()
    $other.WaitForExit()
    Write-Output 'Independent directories and port conflict OK'

    if ($PreviewDirectory) {
        $desktop = Join-Path $PreviewDirectory 'AdapterDesktop.exe'
        $previewCli = Join-Path $PreviewDirectory 'AdapterCLI.exe'
        Assert-TestExit (Start-TestAdapter $previewCli $data $b) 2 'уже работает'
        $dialog = Start-TestAdapter $desktop $data $b
        Wait-TestWindow $dialog '^OpenCode Go Adapter$'
        if (!$dialog.CloseMainWindow()) { throw 'Cannot dismiss Desktop rejection' }
        Assert-TestExit $dialog 2 '.*'
        Assert-TestHealth $first $a
        if ((Get-TestSnapshot $data) -cne $before) { throw 'Preview changed running configuration' }

        $idle = "$root/Idle"
        $window = Start-TestAdapter $desktop $idle $b
        Wait-TestWindow $window 'OpenCode Go Adapter.*v\d'
        Assert-TestHealth $window $b
        $unchanged = Get-TestSnapshot $idle
        Assert-TestExit (Start-TestAdapter $cli $idle $b) 2 'уже работает'
        $dialog = Start-TestAdapter $desktop $idle $b
        Wait-TestWindow $dialog '^OpenCode Go Adapter$'
        if (!$dialog.CloseMainWindow()) { throw 'Cannot dismiss second Desktop' }
        Assert-TestExit $dialog 2 '.*'
        Assert-TestHealth $window $b
        if ($window.HasExited -or (Get-TestSnapshot $idle) -cne $unchanged) { throw 'Desktop owner affected' }
        if (!$window.CloseMainWindow()) { throw 'Cannot close preview' }
        Assert-TestExit $window 0 '.*'
        $afterClose = Start-TestAdapter $previewCli $idle $b
        Assert-TestHealth $afterClose $b
        $afterClose.Kill()
        $afterClose.WaitForExit()
        Write-Output 'CLI and Desktop matrix, active listeners and graceful exit OK'

        Add-Type -AssemblyName UIAutomationClient
        # Exercise the published entry point without registering anything in the user's Startup folder.
        $auto = (New-Item -ItemType Directory -Path "$root/Вход в Windows").FullName
        $autoBin = (New-Item -ItemType Directory -Path "$root/Desktop с пробелами").FullName
        $autoExe = Join-Path $autoBin 'AdapterDesktop.exe'
        Copy-Item -LiteralPath $desktop -Destination $autoExe
        $automatic = Start-TestAdapter $autoExe $auto $b -Automatic
        Assert-TestHealth $automatic $b
        Wait-TestWindow $automatic 'OpenCode Go Adapter.*v\d'
        Assert-ManualLaunchRejected $automatic $autoExe $auto $b
        Write-Output 'Ordinary Desktop over published --autostart: warning, exit 2, original health and files OK'
        Assert-TestExit (Start-TestAdapter $autoExe $auto $b -Automatic) 2 '.*'
        Assert-TestExit (Start-TestAdapter $previewCli $auto $b) 2 'уже работает'
        if (!$automatic.CloseMainWindow()) { throw 'Cannot close autostarted Desktop' }
        Assert-TestExit $automatic 0 '.*'
        @{StartInTray=$true} | ConvertTo-Json | Set-Content "$auto/desktopsettings.json" -Encoding utf8
        $failed = Start-TestAdapter $autoExe $auto $a -Automatic
        Wait-TestWindow $failed 'OpenCode Go Adapter.*v\d'
        if (!$failed.CloseMainWindow()) { throw 'Cannot close Desktop after autostart bind failure' }
        Assert-TestExit $failed 0 '.*'
        $setup = Start-TestAdapter $autoExe $auto $b -Empty -Automatic
        Invoke-TestButton (Get-TestControl $setup 'Cancel' 'Отмена')
        Assert-TestExit $setup 0 '.*'
        Write-Output 'Autostart: spaced paths, duplicate rejection, bind error and wizard recovery OK'

        if ($BackgroundChecks) {
            # The WPF test owner injects only the upstream SSE response and menu selection.
            $background = "$root/Фоновый запуск SSE"
            $owner = Start-TestAdapter $BackgroundChecks $background $b -BackgroundOwner -Empty
            $ready = $owner.StandardOutput.ReadLineAsync().WaitAsync([TimeSpan]::FromSeconds(20)).GetAwaiter().GetResult()
            if ($ready -cne 'BACKGROUND_READY') {
                if ($owner.HasExited) { Write-Output $owner.StandardError.ReadToEnd() }
                throw 'Hidden owner did not receive the first SSE event'
            }
            Assert-ManualLaunchRejected $owner $autoExe $background $b
            Assert-TestExit (Start-TestAdapter $previewCli $background $b) 2 'уже работает'
            $owner.StandardInput.WriteLine('continue')
            $owner.StandardInput.Flush()
            if (!$owner.WaitForExit(20000)) { throw 'Timed out exiting during SSE' }
            $report = $owner.StandardOutput.ReadToEnd()
            Write-Output $report
            if ($owner.ExitCode -ne 0 -or $report -notmatch 'Background SSE Restart:' -or
                $report -notmatch 'Background SSE Exit:' -or $report -notmatch 'Tray \(Windows\)') {
                throw "Background check failed: $($owner.StandardError.ReadToEnd())"
            }
            $next = Start-TestAdapter $previewCli $background $b
            Assert-TestHealth $next $b
            $next.Kill()
            $next.WaitForExit()
            Write-Output 'Hidden WPF owner with active SSE: normal Desktop and CLI rejected, CLI acquired same port and directory after Exit OK'
        }

        $cancelled = Start-TestAdapter $desktop "$root/Wizard" $b -Empty
        $cancel = Get-TestControl $cancelled 'Cancel' 'Отмена'
        Assert-TestExit (Start-TestAdapter $cli "$root/Wizard" $b -Empty) 2 'уже работает'
        Invoke-TestButton $cancel
        Assert-TestExit $cancelled 0 '.*'
        if (Test-Path "$root/Wizard/credentials.json") { throw 'Cancelled wizard saved credentials' }
        foreach ($language in 'ru','en') {
            $directory = (New-Item -ItemType Directory -Path "$root/Shared-$language").FullName
            @{Language=$language; DisplayMode='Console'} | ConvertTo-Json | Set-Content "$directory/consolesettings.json"
            $pair = @{SchemaVersion=1; Protection='WindowsDpapi'}
            foreach ($key in 'AdapterKey','UpstreamApiKey') {
                $bytes = [Text.Encoding]::UTF8.GetBytes('test-' + [guid]::NewGuid())
                $pair[$key] = [Convert]::ToBase64String([Security.Cryptography.ProtectedData]::Protect(
                    $bytes, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser))
            }
            $pair | ConvertTo-Json | Set-Content "$directory/credentials.json" -Encoding utf8
            $beforeDesktop = Start-TestAdapter $previewCli $directory $b -Empty
            Assert-TestHealth $beforeDesktop $b
            $beforeDesktop.Kill()
            $beforeDesktop.WaitForExit()
            $unchanged = Get-TestSnapshot $directory
            $window = Start-TestAdapter $desktop $directory $b -Empty
            Assert-TestHealth $window $b
            $running = if ($language -eq 'ru') { 'Работает' } else { 'Running' }
            $stopped = if ($language -eq 'ru') { 'Остановлен' } else { 'Stopped' }
            $null = Get-TestControl $window Status $running
            Invoke-TestButton (Get-TestControl $window StopButton)
            $null = Get-TestControl $window Status $stopped
            Assert-TestExit (Start-TestAdapter $previewCli $directory $b) 2 'уже работает|already using'
            Invoke-TestButton (Get-TestControl $window StartButton)
            Assert-TestHealth $window $b
            $null = Get-TestControl $window Status $running
            if (!$window.CloseMainWindow()) { throw 'Cannot close Desktop' }
            Assert-TestExit $window 0 '.*'
            $afterDesktop = Start-TestAdapter $previewCli $directory $b -Empty
            Assert-TestHealth $afterDesktop $b
            $afterDesktop.Kill()
            $afterDesktop.WaitForExit()
            if ((Get-TestSnapshot $directory) -cne $unchanged) { throw 'Switching UI changed settings' }
        }
        Write-Output 'Cancelled wizard, stopped server ownership and CLI to Desktop to CLI in RU/EN OK'
    }

    # Keep a handle open across the crash so the next start must handle an abandoned mutex.
    $drive = [IO.Path]::GetPathRoot($root)
    $volume = (mountvol.exe $drive /L).Trim()
    $canonical = ($volume + [IO.Path]::GetFullPath($data).Substring($drive.Length)).ToUpperInvariant()
    $digest = [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($canonical))
    $mutexName = 'Global\OpenCodeGoAdapter-' + [Convert]::ToHexString($digest)
    $handle = [Threading.Mutex]::OpenExisting($mutexName)
    try {
        $local = $null
        if ([Threading.Mutex]::TryOpenExisting($mutexName.Replace('Global\', 'Local\'), [ref]$local)) {
            $local.Dispose()
            throw 'Unexpected session-local mutex'
        }
        $first.Kill()
        $first.WaitForExit()
        $recovered = Start-TestAdapter $cli $data $a
        Assert-TestHealth $recovered $a
        if ((Get-TestSnapshot $data) -cne $before) { throw 'Crash recovery changed healthy configuration' }
        $recovered.Kill()
        $recovered.WaitForExit()
    } finally { $handle.Dispose() }

    $security = [Security.AccessControl.MutexSecurity]::new()
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User
    $security.AddAccessRule([Security.AccessControl.MutexAccessRule]::new($sid, 'FullControl', 'Deny'))
    $created = $false
    $denied = [Threading.MutexAcl]::Create($false, $mutexName, [ref]$created, $security)
    try {
        if (!$created) { throw 'Expected a fresh mutex' }
        Assert-TestExit (Start-TestAdapter $cli $data $a) 3 'исключительный доступ'
        if ((Get-TestSnapshot $data) -cne $before) { throw 'Denied access changed configuration' }
    } finally { $denied.Dispose() }
    Write-Output 'Global mutex, abandoned owner, denied mutex rights OK'

    '{"Language":"en"}' | Set-Content "$data/settings.json" -Encoding utf8
    $english = Start-TestAdapter $cli $data $a
    Assert-TestHealth $english $a
    $before = Get-TestSnapshot $data
    Assert-TestExit (Start-TestAdapter $copy $data $b) 2 'already using'
    if ((Get-TestSnapshot $data) -cne $before) { throw 'English rejection changed configuration' }
    $english.Kill()
    $english.WaitForExit()
    '{' | Set-Content "$data/settings.json" -Encoding utf8
    $broken = Get-TestSnapshot $data
    Assert-TestExit (Start-TestAdapter $cli $data $a) 1 'настройки|settings'
    if ((Get-TestSnapshot $data) -cne $broken) { throw 'Broken settings overwritten' }
    Assert-TestExit (Start-TestAdapter $cli "$root/Setup" $b -Empty) 1 'пары ключей'
    $retry = Start-TestAdapter $cli "$root/Setup" $b
    Assert-TestHealth $retry $b
    Write-Output 'English rejection, corrupted settings and retry after interrupted setup OK'
} finally {
    foreach ($child in $children) {
        if (!$child.HasExited) { $child.Kill($true); $child.WaitForExit() }
        $child.Dispose()
    }
}
