#requires -Version 7.2
[CmdletBinding()]
param([string]$BaselineZip)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows x64 is required.' }
$repo = Split-Path $PSScriptRoot
$version = ([xml](Get-Content "$repo/Directory.Build.props" -Raw)).Project.PropertyGroup.Version
$name = "OpenCodeGoAdapter-$version-win-x64"
$root = (New-Item -ItemType Directory -Path "$repo/artifacts/stage5/$([guid]::NewGuid().ToString('N'))").FullName
Expand-Archive -LiteralPath "$repo/artifacts/$version/single-file/$name.zip" -DestinationPath $root
Copy-Item -LiteralPath "$root/$name/AdapterCLI.exe" -Destination $root
if ($BaselineZip) {
    if ((Get-FileHash -LiteralPath $BaselineZip).Hash -ne '880338f97a8b006d391ee61cde79a4d67da9a4a1be89081e4c5d4f617f958896') {
        throw 'Expected the verified stage 0 archive.'
    }
    Expand-Archive -LiteralPath $BaselineZip -DestinationPath "$root/baseline"
}
# The worker must own a private console before generating any input or Ctrl+C.
$worker = Join-Path $PSScriptRoot 'TerminalChecks/Run.ps1'
$process = Start-Process -FilePath "$PSHOME/pwsh.exe" -WindowStyle Hidden -WorkingDirectory $root -PassThru -ArgumentList @(
    '-NoLogo', '-NoProfile', '-NonInteractive', '-File', ('"' + $worker + '"'))
try {
    if (!$process.WaitForExit(90000)) { $process.Kill($true); throw 'Terminal test timeout' }
    Get-Content -LiteralPath "$root/result.txt"
    if ($process.ExitCode) { throw "Terminal test failed in $root" }
} finally { $process.Dispose() }
