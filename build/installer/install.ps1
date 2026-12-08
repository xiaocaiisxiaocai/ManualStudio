<#
ManualStudio 安装脚本：安装到当前用户，不需要管理员权限。
数据（数据库、图片、导出文件、日志）在 %LOCALAPPDATA%\ManualStudio，安装、升级、卸载都不会动它。

用法：双击「安装.cmd」；或
  powershell -ExecutionPolicy Bypass -File install.ps1 [-Target 目录] [-NoShortcuts] [-NoRegistry] [-Quiet]
#>
param(
    [string]$Target = (Join-Path $env:LOCALAPPDATA 'Programs\ManualStudio'),
    [switch]$NoShortcuts,
    [switch]$NoRegistry,
    [switch]$Quiet
)
$ErrorActionPreference = 'Stop'

$source = Join-Path $PSScriptRoot 'app'
$Target = [IO.Path]::GetFullPath($Target)
$targetRoot = [IO.Path]::GetPathRoot($Target)
if ($Target.TrimEnd('\', '/') -eq $targetRoot.TrimEnd('\', '/')) { throw '安装位置不能是磁盘根目录。' }
$Target = $Target.TrimEnd('\', '/')
$pkgRoot = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\', '/')
$srcRoot = [IO.Path]::GetFullPath($source).TrimEnd('\', '/')
if ($Target -eq $pkgRoot -or $Target -eq $srcRoot `
    -or $Target.StartsWith($pkgRoot + '\', [StringComparison]::OrdinalIgnoreCase) `
    -or $pkgRoot.StartsWith($Target + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw '安装位置不能是安装包目录，也不能与安装包目录互相嵌套。'
}
$exe = Join-Path $Target 'ManualStudio.exe'
if (-not (Test-Path -LiteralPath (Join-Path $source 'ManualStudio.exe'))) {
    throw '找不到程序文件 app\ManualStudio.exe。请先把安装包完整解压，再运行「安装.cmd」。'
}
$version = (Get-Item -LiteralPath (Join-Path $source 'ManualStudio.exe')).VersionInfo.ProductVersion
Write-Host "安装 ManualStudio $version"
Write-Host "安装位置：$Target"
if (Test-Path -LiteralPath $Target) {
    $isCurrentInstall = Test-Path -LiteralPath (Join-Path $Target '.manualstudio-install')
    $isLegacyInstall = (Test-Path -LiteralPath (Join-Path $Target 'ManualStudio.exe')) -and (Test-Path -LiteralPath (Join-Path $Target 'uninstall.ps1'))
    if (-not $isCurrentInstall -and -not $isLegacyInstall) {
        throw '安装位置已存在且不是 ManualStudio 安装目录。请选择其他目录，或先手动移走其中的文件。'
    }
}

function Get-Running {
    $procs = Get-Process ManualStudio -ErrorAction SilentlyContinue
    if (-not $procs) { return @() }
    return @($procs | Where-Object {
        $p = $null
        try { $p = $_.Path } catch {}
        if ($p) { $p -eq $exe } else { $true }
    })
}
if (Get-Running) {
    if ($Quiet) { throw 'ManualStudio 正在运行，请先关闭。' }
    Read-Host 'ManualStudio 正在运行。请先保存并关闭它，然后按回车继续' | Out-Null
    if (Get-Running) { throw 'ManualStudio 仍在运行，安装已取消。' }
}

# Prepare the complete new version beside the target, then swap directories. A copy failure leaves the old version untouched.
$parent = Split-Path $Target -Parent
$leaf = Split-Path $Target -Leaf
$token = [Guid]::NewGuid().ToString('N')
$staging = Join-Path $parent ('.' + $leaf + '.installing-' + $token)
$previous = Join-Path $parent ('.' + $leaf + '.previous-' + $token)
$hadPrevious = Test-Path -LiteralPath $Target
function Assert-DirectChild([string]$Path, [string]$ExpectedParent) {
    $full = [IO.Path]::GetFullPath($Path)
    $fullParent = [IO.Path]::GetFullPath((Split-Path $full -Parent)).TrimEnd('\')
    $expected = [IO.Path]::GetFullPath($ExpectedParent).TrimEnd('\')
    if ($fullParent -ne $expected) { throw "拒绝操作不在安装位置同级的暂存目录：$full" }
}
Assert-DirectChild $staging $parent
Assert-DirectChild $previous $parent
New-Item -ItemType Directory -Force $parent | Out-Null
try {
    New-Item -ItemType Directory $staging | Out-Null
    Get-ChildItem -LiteralPath $source -Force | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $staging -Recurse -Force }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'uninstall.ps1') -Destination $staging -Force
    [IO.File]::WriteAllText((Join-Path $staging '.manualstudio-install'), $version, [Text.Encoding]::ASCII)
    if (-not (Test-Path -LiteralPath (Join-Path $staging 'ManualStudio.exe'))) { throw '暂存安装文件不完整。' }
    if ($hadPrevious) { Move-Item -LiteralPath $Target -Destination $previous }
    try {
        Move-Item -LiteralPath $staging -Destination $Target
    } catch {
        if ($hadPrevious -and (Test-Path -LiteralPath $previous) -and -not (Test-Path -LiteralPath $Target)) {
            Move-Item -LiteralPath $previous -Destination $Target
        }
        throw
    }
    if (Test-Path -LiteralPath $previous) {
        try {
            Assert-DirectChild $previous $parent
            Remove-Item -LiteralPath $previous -Recurse -Force
        }
        catch { Write-Warning "旧版本暂存目录未能删除：$previous" }
    }
} catch {
    if (Test-Path -LiteralPath $staging) {
        Assert-DirectChild $staging $parent
        Remove-Item -LiteralPath $staging -Recurse -Force
    }
    throw
}

if (-not $NoShortcuts) {
    $shell = New-Object -ComObject WScript.Shell
    foreach ($folder in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
        if ([string]::IsNullOrWhiteSpace($folder)) { continue }
        try {
            $link = $shell.CreateShortcut((Join-Path $folder 'ManualStudio 操作手册.lnk'))
            $link.TargetPath = $exe
            $link.WorkingDirectory = $Target
            $link.IconLocation = "$exe,0"
            $link.Description = 'ManualStudio 操作手册组装'
            $link.Save()
        } catch {
            Write-Warning "无法在 $folder 创建快捷方式：$($_.Exception.Message)"
        }
    }
    Write-Host '已在开始菜单和桌面建立快捷方式。'
}

if (-not $NoRegistry) {
    # Listed in Windows Settings > Apps, for uninstalling.
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\ManualStudio'
    New-Item -Path $key -Force | Out-Null
    $sizeKb = [int]((Get-ChildItem -LiteralPath $Target -Recurse -File | Measure-Object Length -Sum).Sum / 1KB)
    New-ItemProperty $key -Name DisplayName -Value 'ManualStudio 操作手册组装' -Force | Out-Null
    New-ItemProperty $key -Name DisplayVersion -Value $version -Force | Out-Null
    New-ItemProperty $key -Name Publisher -Value 'ManualStudio' -Force | Out-Null
    New-ItemProperty $key -Name InstallLocation -Value $Target -Force | Out-Null
    New-ItemProperty $key -Name DisplayIcon -Value "$exe,0" -Force | Out-Null
    New-ItemProperty $key -Name UninstallString -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$Target\uninstall.ps1`"" -Force | Out-Null
    New-ItemProperty $key -Name EstimatedSize -Value $sizeKb -PropertyType DWord -Force | Out-Null
    New-ItemProperty $key -Name NoModify -Value 1 -PropertyType DWord -Force | Out-Null
    New-ItemProperty $key -Name NoRepair -Value 1 -PropertyType DWord -Force | Out-Null
}

Write-Host ''
Write-Host '安装完成。'
Write-Host '数据（手册、模块库、日志）保存在 %LOCALAPPDATA%\ManualStudio，升级或卸载都不会删除。'
if (-not $Quiet) {
    if ((Read-Host '现在启动 ManualStudio 吗？(Y/N)') -match '^[Yy]') { Start-Process $exe }
}
