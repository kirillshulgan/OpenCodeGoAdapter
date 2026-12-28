#requires -Version 7.0
# Verify both independent entry points without modifying the production ZIP.
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'Windows x64 is required.' }
Push-Location (Split-Path $PSScriptRoot)
try {
    $root = Join-Path $PWD ("artifacts/stage1/" + [guid]::NewGuid().ToString('N'))
    $stage = New-Item -ItemType Directory -Path "$root/preview"
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
    $files = @('AdapterCLI.exe', 'AdapterDesktop.exe', 'LICENSE.txt')
    $notices = [Collections.Generic.List[string]]::new()
    foreach ($source in 'LICENSE.md', 'THIRD-PARTY-NOTICES.md', 'src/Adapter.Desktop/NOTICES.md') {
        $notices.Add((Get-Content -LiteralPath $source -Raw))
    }
    foreach ($id in 'CLI', 'Desktop') {
        $project = "src/Adapter.$id"
        $out = Join-Path $root $id
        dotnet publish $project -c Release -r win-x64 --self-contained false -warnaserror -o $out `
            -p:PublishSingleFile=true -p:IncludeSourceRevisionInInformationalVersion=false
        if ($LASTEXITCODE) { throw "Publish failed for $id" }
        $exe = "Adapter$id.exe"
        $expected = Join-Path $out $exe
        $other = Get-ChildItem $out -Recurse -File | Where-Object {
            $_.Extension -ne '.pdb' -and $_.FullName -ne $expected -and
                !($id -eq 'CLI' -and $_.FullName -eq (Join-Path $out 'LICENSE.txt'))
        }
        if ($other) { throw "Unexpected runtime files in $out : $($other.Name)" }
        if ((Get-Item "$out/$exe").VersionInfo.ProductVersion -cne $version) { throw "Wrong version for $exe" }
        $subsystem = if ($id -eq 'CLI') { 'WindowsCui' } else { 'WindowsGui' }
        $reader = [System.Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($expected))
        try {
            if ($reader.PEHeaders.PEHeader.Subsystem.ToString() -ne $subsystem) {
                throw "Wrong PE subsystem for $exe"
            }
        } finally { $reader.Dispose() }
        Copy-Item -LiteralPath "$out/$exe" -Destination $stage.FullName

        $assets = Get-Content "$project/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
        $forbidden = if ($id -eq 'CLI') { 'WPF-UI|LiveCharts|SkiaSharp|WindowsDesktop' } else { 'Spectre\.Console' }
        if (($assets.libraries.Keys -match $forbidden) -or
            ($assets.project.frameworks.Values.frameworkReferences.Keys -match $forbidden)) {
            throw "Unexpected UI dependency for $id"
        }
        foreach ($package in $assets.libraries.Values) {
            if ($package.type -ne 'package' -or $package.path -like 'microsoft.net.illink.tasks/*') { continue }
            foreach ($file in ($package.files -match '^(LICENSE|COPYING|ThirdPartyNotices|THIRD-PARTY-NOTICES)\.(txt|md)$')) {
                $path = $assets.packageFolders.Keys | ForEach-Object { Join-Path $_ "$($package.path)/$file" } |
                    Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
                if (!$path) { throw "Missing $file in $($package.path)" }
                $notices.Add("$($package.path) / $file")
                $notices.Add((Get-Content -LiteralPath $path -Raw))
            }
        }
    }
    $license = $notices -join [Environment]::NewLine
    foreach ($notice in 'wpf-ui/', 'communitytoolkit.mvvm/', 'skiasharp.nativeassets.win32/',
             'harfbuzzsharp.nativeassets.win32/', 'opentk.redist.glfw/', 'LiveChartsCore', 'GLWpfControl') {
        if (!$license.Contains($notice)) { throw "Missing notice: $notice" }
    }
    $license | Set-Content "$stage/LICENSE.txt" -Encoding utf8
    $zip = "$root/Stage1-preview-win-x64.zip"
    Compress-Archive -LiteralPath $stage.FullName -DestinationPath $zip
    Expand-Archive -LiteralPath $zip -DestinationPath "$root/verify"
    $dir = "$root/verify/preview"
    if (Compare-Object $files (Get-ChildItem $dir -Force -Name)) { throw 'Unexpected ZIP contents' }
    foreach ($file in $files) {
        if ((Get-FileHash "$dir/$file").Hash -ne (Get-FileHash "$stage/$file").Hash) { throw "Corrupt $file" }
    }
    foreach ($id in 'CLI','Desktop') {
        $folder = New-Item -ItemType Directory -Path "$root/test-$id"
        $exe = "Adapter$id.exe"
        Copy-Item -LiteralPath "$dir/$exe" -Destination $folder.FullName
        $info = [Diagnostics.ProcessStartInfo]::new("$folder/$exe")
        $info.WorkingDirectory = $folder.FullName
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardError = $true
        $info.RedirectStandardOutput = $true
        $info.ArgumentList.Add('--self-test')
        $info.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = "$root/native-$id"
        $process = [Diagnostics.Process]::Start($info)
        try {
            $stderr = $process.StandardError.ReadToEndAsync()
            $stdout = $process.StandardOutput.ReadToEndAsync()
            if (!$process.WaitForExit(30000)) { $process.Kill($true); throw "Timeout for $exe" }
            if ($process.ExitCode -ne 0) { throw "$exe failed ($($process.ExitCode)) $($stderr.Result)" }
            if ($id -eq 'CLI' -and !$stdout.Result.Contains("OK  OpenCodeGoAdapter/$version")) {
                throw 'Missing CLI version or self-test output'
            }
            Write-Output "$exe v$version passed standalone self-test"
        } finally { $process.Dispose() }
    }
    $native = Get-ChildItem "$root/native-Desktop" -Recurse -File
    if (Compare-Object @('glfw3.dll','libHarfBuzzSharp.dll','libSkiaSharp.dll') $native.Name) {
        throw 'Review changed native dependencies and notices.'
    }
    if (Test-Path "$root/native-CLI") { throw 'Unexpected native extraction for CLI' }
    Get-ChildItem $dir -File | Select-Object Name, Length
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  Stage1-preview-win-x64.zip" | Set-Content "$zip.sha256" -Encoding ascii
    Write-Output $zip
    Write-Output $hash
} finally { Pop-Location }
