#requires -Version 7.0
[CmdletBinding()]
param([switch]$Offline)

$ErrorActionPreference = 'Stop'
Push-Location $PSScriptRoot
try {
    $project = 'OpenCodeGoAdapter/OpenCodeGoAdapter.csproj'
    $version = ([xml](Get-Content $project -Raw)).Project.PropertyGroup.Version | Where-Object { $_ }
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Unexpected release version' }
    $name = "OpenCodeGoAdapter-$version-win-x64"
    $output = Join-Path $PSScriptRoot "artifacts/$version/single-file"
    $work = Join-Path $output ([guid]::NewGuid().ToString('N'))
    $publish = Join-Path $work $name
    $extra = @()
    if ($Offline) {
        $extra = @('-p:NuGetAudit=false', '-p:EnableSingleFileAnalyzer=false', "--source", "$HOME/.nuget/packages")
    }

    dotnet publish $project -c Release -r win-x64 --self-contained false `
        -p:PublishSingleFile=true -p:IncludeSourceRevisionInInformationalVersion=false `
        --artifacts-path "$work/build" -o $publish -warnaserror @extra
    if ($LASTEXITCODE) { throw 'Publish failed' }

    $files = @('LICENSE.txt', 'OpenCodeGoAdapter.exe')
    if (Compare-Object $files (Get-ChildItem $publish -Force -Name)) { throw 'Unexpected publish contents' }
    if ((Get-Item "$publish/OpenCodeGoAdapter.exe").VersionInfo.ProductVersion -ne $version) {
        throw 'Unexpected executable version'
    }
    $license = Get-Content "$publish/LICENSE.txt" -Raw
    foreach ($source in 'LICENSE.md', 'THIRD-PARTY-NOTICES.md') {
        if (!$license.Contains((Get-Content $source -Raw).Trim())) { throw "Missing $source" }
    }
    $zip = "$work/$name.zip"
    Compress-Archive -LiteralPath $publish -DestinationPath $zip
    Expand-Archive -LiteralPath $zip -DestinationPath "$work/verify"
    foreach ($file in $files) {
        if ((Get-FileHash "$publish/$file").Hash -ne (Get-FileHash "$work/verify/$name/$file").Hash) {
            throw "Hash mismatch for $file"
        }
    }
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    Copy-Item $zip -Destination $output -Force
    "$hash  $name.zip" | Set-Content "$output/$name.zip.sha256" -Encoding ascii
    Write-Output "$output/$name.zip", $hash, "$work/verify/$name"
}
finally {
    Pop-Location
}
