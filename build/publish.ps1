<#
Builds the installable package: dist\ManualStudio-<version>-win-x64\ (app\ + installer scripts) and the same as a .zip.
The .NET runtime is included, so target computers need nothing installed.

  powershell -ExecutionPolicy Bypass -File build\publish.ps1
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version
$name = "ManualStudio-$version-win-x64"
$dist = [IO.Path]::GetFullPath((Join-Path $root 'dist'))
$out = [IO.Path]::GetFullPath((Join-Path $dist $name))
$zip = [IO.Path]::GetFullPath((Join-Path $dist "$name.zip"))
$token = [Guid]::NewGuid().ToString('N')
$stage = [IO.Path]::GetFullPath((Join-Path $dist ('.' + $name + '.building-' + $token)))
$previous = [IO.Path]::GetFullPath((Join-Path $dist ('.' + $name + '.previous-' + $token)))
$zipBuilding = [IO.Path]::GetFullPath(($zip + '.building-' + $token))

function Assert-DistChild([string]$Path) {
    $full = [IO.Path]::GetFullPath($Path)
    $parent = [IO.Path]::GetFullPath((Split-Path $full -Parent)).TrimEnd('\')
    if ($parent -ne $dist.TrimEnd('\')) { throw "Refusing to operate outside dist: $full" }
}
foreach ($path in $out, $zip, $stage, $previous, $zipBuilding) { Assert-DistChild $path }

New-Item -ItemType Directory -Force $dist | Out-Null
$stagePublished = $false

try {
    dotnet publish (Join-Path $root 'src\ManualStudio.Desktop') -c Release -r win-x64 --self-contained true -o (Join-Path $stage 'app') --nologo
    if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed' }

    # Self-contained runtime redistribution notices must travel with the actual runtime version.
    $config = Get-Content -LiteralPath (Join-Path $stage 'app\ManualStudio.runtimeconfig.json') -Raw | ConvertFrom-Json
    $runtimeVersion = ($config.runtimeOptions.includedFrameworks | Where-Object name -eq 'Microsoft.NETCore.App').version
    if (-not $runtimeVersion) { throw 'The published package is not self-contained.' }
    $packageLocation = (& dotnet nuget locals global-packages --list) -join [Environment]::NewLine
    if ($LASTEXITCODE -ne 0 -or $packageLocation -notmatch 'global-packages:\s*(.+)') { throw 'Cannot locate the runtime package notices.' }
    $runtimePackage = Join-Path $Matches[1].Trim() ('microsoft.netcore.app.runtime.win-x64\' + $runtimeVersion)
    $notices = Join-Path $stage 'app\licenses\dotnet-runtime'
    New-Item -ItemType Directory -Force $notices | Out-Null
    foreach ($notice in 'LICENSE.TXT', 'THIRD-PARTY-NOTICES.TXT') {
        $original = Join-Path $runtimePackage $notice
        if (-not (Test-Path -LiteralPath $original)) { throw "Missing runtime notice: $original" }
        Copy-Item -LiteralPath $original -Destination (Join-Path $notices $notice)
    }

    # Windows PowerShell 5 reads scripts without a BOM in the ANSI code page, which garbles Chinese: write them as UTF-8 with BOM.
    # (This script itself must stay ASCII for the same reason.)
    $utf8Bom = New-Object System.Text.UTF8Encoding $true
    foreach ($file in Get-ChildItem (Join-Path $PSScriptRoot 'installer') -File) {
        $text = [System.IO.File]::ReadAllText($file.FullName, [System.Text.Encoding]::UTF8).Replace('{version}', $version)
        if ($file.Extension -eq '.cmd') {
            [System.IO.File]::WriteAllText((Join-Path $stage $file.Name), $text, [System.Text.Encoding]::ASCII)
        } else {
            [System.IO.File]::WriteAllText((Join-Path $stage $file.Name), $text, $utf8Bom)
        }
    }

    if (Test-Path $out) { Move-Item -LiteralPath $out -Destination $previous }
    try {
        Move-Item -LiteralPath $stage -Destination $out
        $stagePublished = $true
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [System.IO.Compression.ZipFile]::CreateFromDirectory($out, $zipBuilding, [System.IO.Compression.CompressionLevel]::Optimal, $true)
        Move-Item -LiteralPath $zipBuilding -Destination $zip -Force
    } catch {
        if ($stagePublished -and (Test-Path $out)) {
            Assert-DistChild $out
            Remove-Item -LiteralPath $out -Recurse -Force
        }
        if (Test-Path $previous) { Move-Item -LiteralPath $previous -Destination $out }
        throw
    }
    if (Test-Path $previous) {
        try {
            Assert-DistChild $previous
            Remove-Item -LiteralPath $previous -Recurse -Force
        }
        catch { Write-Warning "Previous package directory was not removed: $previous" }
    }
} finally {
    if (Test-Path $stage) {
        Assert-DistChild $stage
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
    if (Test-Path $zipBuilding) {
        Assert-DistChild $zipBuilding
        Remove-Item -LiteralPath $zipBuilding -Force
    }
}

$appSize = (Get-ChildItem (Join-Path $out 'app') -Recurse -File | Measure-Object Length -Sum).Sum / 1MB
Write-Host ("Done: {0} (app {1:N0} MB, zip {2:N0} MB)" -f $zip, $appSize, ((Get-Item $zip).Length / 1MB))
