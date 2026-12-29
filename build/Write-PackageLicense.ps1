#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][hashtable[]]$Graphs,
    [Parameter(Mandatory)][string]$Destination
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
$notices = [Collections.Generic.List[string]]::new()
foreach ($source in 'LICENSE.md', 'THIRD-PARTY-NOTICES.md', 'src/Adapter.Desktop/NOTICES.md') {
    $text = Get-Content -LiteralPath (Join-Path $repo $source) -Raw -Encoding utf8
    if ([string]::IsNullOrWhiteSpace($text)) { throw "Empty notice: $source" }
    $notices.Add($text)
}

# Both entry points reference Core and Server. Include each package file only once.
$seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
foreach ($assets in $Graphs) {
    foreach ($package in $assets.libraries.Values) {
        if ($package.type -ne 'package' -or $package.path -like 'microsoft.net.illink.tasks/*') { continue }
        foreach ($file in ($package.files -match '^(LICENSE|COPYING|ThirdPartyNotices|THIRD-PARTY-NOTICES)\.(txt|md)$')) {
            $relative = "$($package.path)/$file"
            if (!$seen.Add($relative)) { continue }
            $path = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ $relative } |
                Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
            if (!$path) { throw "Missing notice: $relative" }
            $text = Get-Content -LiteralPath $path -Raw -Encoding utf8
            if ([string]::IsNullOrWhiteSpace($text)) { throw "Empty notice: $relative" }
            $notices.Add("$($package.path) / $file")
            $notices.Add($text)
        }
    }
}
$license = $notices -join [Environment]::NewLine
foreach ($notice in 'Spectre.Console', 'system.security.cryptography.protecteddata/', 'wpf-ui/',
         'communitytoolkit.mvvm/', 'skiasharp.nativeassets.win32/', 'harfbuzzsharp.nativeassets.win32/',
         'opentk.redist.glfw/', 'LiveChartsCore', 'GLWpfControl') {
    if (!$license.Contains($notice)) { throw "Missing notice: $notice" }
}
Set-Content -LiteralPath $Destination -Value $license -Encoding utf8
