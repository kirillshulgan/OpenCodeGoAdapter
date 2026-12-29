#requires -Version 7.0
[CmdletBinding()]
param([switch]$Offline)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    if (!$IsWindows) { throw 'Windows x64 is required.' }
    $version = ([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version | Where-Object { $_ }
    if ($version -isnot [string] -or $version -cnotmatch '^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$') {
        throw 'Expected a single project version X.Y.Z'
    }
    $name = "OpenCodeGoAdapter-$version-win-x64"
    $output = Join-Path $PSScriptRoot "artifacts/$version/single-file"
    $work = Join-Path $output ([guid]::NewGuid().ToString('N'))
    $stage = New-Item -ItemType Directory -Path "$work/$name"
    $files = @('AdapterCLI.exe', 'AdapterDesktop.exe', 'LICENSE.txt')
    $graphs = @()
    $extra = @()
    if ($Offline) {
        $extra = @('-p:NuGetAudit=false', '-p:EnableSingleFileAnalyzer=false', "--source", "$HOME/.nuget/packages")
    }

    foreach ($id in 'CLI', 'Desktop') {
        $project = "src/Adapter.$id/Adapter.$id.csproj"
        $build = "$work/build-$id"
        $publish = "$work/publish-$id"
        $options = $extra
        if ($id -eq 'Desktop') {
            # Offline restore omits the single-file analyzer. Never rewrite the tracked lock file.
            $lock = Join-Path $work 'packages.lock.json'
            Copy-Item -LiteralPath 'src/Adapter.Desktop/packages.lock.json' -Destination $lock
            $options += "-p:AdapterDesktopLockFile=$lock"
        }
        dotnet publish $project -c Release -r win-x64 --self-contained false -warnaserror `
            -p:PublishSingleFile=true -p:IncludeSourceRevisionInInformationalVersion=false `
            -p:CopyOutputSymbolsToPublishDirectory=false --artifacts-path $build -o $publish @options
        if ($LASTEXITCODE) { throw "Publish failed for $id" }

        $exe = "Adapter$id.exe"
        $expected = @($exe)
        if ($id -eq 'CLI') { $expected += 'LICENSE.txt' }
        # Native SkiaSharp and HarfBuzzSharp symbols can accompany the Desktop binary.
        $actual = Get-ChildItem -LiteralPath $publish -Force |
            Where-Object { $_.PSIsContainer -or $_.Extension -ne '.pdb' } |
            Select-Object -ExpandProperty Name
        if (Compare-Object $expected $actual -CaseSensitive) { throw "Unexpected publish contents for $id : $actual" }
        $binary = Get-Item -LiteralPath "$publish/$exe"
        if ($binary.VersionInfo.ProductVersion -cne $version) { throw "Unexpected version for $exe" }
        Copy-Item -LiteralPath $binary.FullName -Destination $stage.FullName
        $graphs += Get-Content -LiteralPath "$build/obj/Adapter.$id/project.assets.json" -Raw |
            ConvertFrom-Json -AsHashtable
    }
    & "$PSScriptRoot/build/Write-PackageLicense.ps1" -Graphs $graphs -Destination "$stage/LICENSE.txt"
    if (Compare-Object $files (Get-ChildItem -LiteralPath $stage.FullName -Force -Name) -CaseSensitive) {
        throw 'Unexpected staging contents'
    }

    $zip = "$work/$name.zip"
    Compress-Archive -LiteralPath $stage.FullName -DestinationPath $zip
    $archive = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $entries = $files | ForEach-Object { "$name/$_" }
        if (Compare-Object $entries $archive.Entries.FullName -CaseSensitive) { throw 'Unexpected ZIP entries' }
    } finally { $archive.Dispose() }
    Expand-Archive -LiteralPath $zip -DestinationPath "$work/verify"
    foreach ($file in $files) {
        if ((Get-FileHash -LiteralPath "$stage/$file").Hash -ne (Get-FileHash -LiteralPath "$work/verify/$name/$file").Hash) {
            throw "Hash mismatch for $file"
        }
    }
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    $target = Join-Path $output "$name.zip"
    Copy-Item -LiteralPath $zip -Destination $target -Force
    "$hash  $name.zip" | Set-Content -LiteralPath "$target.sha256" -Encoding ascii
    Write-Output $target, $hash, (Join-Path $work "verify/$name")
}
finally {
    Pop-Location
}
