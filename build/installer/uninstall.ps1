<#
ManualStudio 卸载脚本（安装时复制到程序文件夹，由 Windows「设置 → 应用」调用）。
只删除程序文件、快捷方式和应用列表中的登记；数据文件夹 %LOCALAPPDATA%\ManualStudio 保留。
#>
param(
    [switch]$NoShortcuts,
    [switch]$NoRegistry,
    [switch]$Quiet
)
$ErrorActionPreference = 'Stop'

$target = $PSScriptRoot
$target = [IO.Path]::GetFullPath($target)
$targetRoot = [IO.Path]::GetPathRoot($target)
if ($target.TrimEnd('\', '/') -eq $targetRoot.TrimEnd('\', '/')) { throw '卸载目录不能是磁盘根目录。' }
$marker = Join-Path $target '.manualstudio-install'
if (-not (Test-Path -LiteralPath $marker)) { throw '当前目录不是由 ManualStudio 安装程序建立的目录，已拒绝删除。' }
$exe = Join-Path $target 'ManualStudio.exe'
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
    if (Get-Running) {
        throw 'ManualStudio 仍在运行，卸载已取消。'
    }
}

# PowerShell has already read this script, so its folder can be removed.
# Keep .manualstudio-install and uninstall.ps1 until other files are gone so a locked file never bricks retry/reinstall.
Set-Location $env:TEMP
[Environment]::CurrentDirectory = $env:TEMP
Get-ChildItem -LiteralPath $target -Force | Where-Object { $_.Name -notin '.manualstudio-install', 'uninstall.ps1' } | Remove-Item -Recurse -Force
Remove-Item -LiteralPath $target -Recurse -Force

if (-not $NoShortcuts) {
    foreach ($folder in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
        if ([string]::IsNullOrWhiteSpace($folder)) { continue }
        $link = Join-Path $folder 'ManualStudio 操作手册.lnk'
        if (Test-Path -LiteralPath $link) { Remove-Item -LiteralPath $link -Force }
    }
}
if (-not $NoRegistry) {
    $key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\ManualStudio'
    if (Test-Path -LiteralPath $key) { Remove-Item -LiteralPath $key -Recurse -Force }
}

$data = Join-Path $env:LOCALAPPDATA 'ManualStudio'
Write-Host 'ManualStudio 已卸载。'
Write-Host "数据仍保留在 $data（手册、模块库、日志）。确定不再需要时，可以手动删除这个文件夹。"
if (-not $Quiet) { Read-Host '按回车关闭' | Out-Null }
