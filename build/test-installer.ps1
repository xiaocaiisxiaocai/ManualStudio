<#
Runs an isolated installer smoke test. It creates no shortcuts or registry entries and never touches the user's installed
ManualStudio or data folder. Use either an already published package or a built Desktop output directory.

  powershell -ExecutionPolicy Bypass -File build\test-installer.ps1 -PackageRoot dist\ManualStudio-1.1.1-win-x64
  powershell -ExecutionPolicy Bypass -File build\test-installer.ps1 -AppRoot src\ManualStudio.Desktop\bin\Debug\net10.0\win-x64
#>
param(
    [string]$PackageRoot,
    [string]$AppRoot
)
$ErrorActionPreference = 'Stop'
if ([string]::IsNullOrWhiteSpace($PackageRoot) -eq [string]::IsNullOrWhiteSpace($AppRoot)) {
    throw '请只指定 PackageRoot 或 AppRoot 其中一个。'
}

$projectRoot = Split-Path $PSScriptRoot -Parent
$sandboxRoot = Join-Path $projectRoot 'out'
$sandbox = [IO.Path]::GetFullPath((Join-Path $sandboxRoot ('installer-smoke-' + [Guid]::NewGuid().ToString('N'))))
if ([IO.Path]::GetFullPath((Split-Path $sandbox -Parent)).TrimEnd('\') -ne [IO.Path]::GetFullPath($sandboxRoot).TrimEnd('\')) {
    throw '隔离测试目录不在当前项目的 out 目录内。'
}

try {
    New-Item -ItemType Directory -Force $sandboxRoot | Out-Null
    New-Item -ItemType Directory $sandbox | Out-Null
    if (-not [string]::IsNullOrWhiteSpace($AppRoot)) {
        $builtApp = [IO.Path]::GetFullPath($AppRoot)
        if (-not (Test-Path (Join-Path $builtApp 'ManualStudio.exe'))) { throw 'AppRoot 中找不到 ManualStudio.exe。' }
        $package = Join-Path $sandbox 'package'
        $packageApp = Join-Path $package 'app'
        New-Item -ItemType Directory -Force $packageApp | Out-Null
        Get-ChildItem $builtApp -Force | Copy-Item -Destination $packageApp -Recurse -Force
        $utf8Bom = New-Object System.Text.UTF8Encoding $true
        foreach ($name in 'install.ps1', 'uninstall.ps1') {
            $sourceScript = Join-Path $PSScriptRoot ('installer\' + $name)
            $text = [IO.File]::ReadAllText($sourceScript, [Text.Encoding]::UTF8)
            [IO.File]::WriteAllText((Join-Path $package $name), $text, $utf8Bom)
        }
    } else {
        $package = [IO.Path]::GetFullPath($PackageRoot)
    }
    $install = Join-Path $package 'install.ps1'
    if (-not (Test-Path (Join-Path $package 'app\ManualStudio.exe')) -or -not (Test-Path $install)) {
        throw '指定目录不是完整的 ManualStudio 发布包。'
    }

    $foreign = Join-Path $sandbox 'foreign'
    New-Item -ItemType Directory $foreign | Out-Null
    Set-Content -LiteralPath (Join-Path $foreign 'keep.txt') -Value 'keep' -Encoding Ascii
    try {
        $ErrorActionPreference = 'Continue'
        & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $install -Target $foreign -NoShortcuts -NoRegistry -Quiet 2>$null
        $foreignExitCode = $LASTEXITCODE
    } finally {
        $ErrorActionPreference = 'Stop'
    }
    if ($foreignExitCode -eq 0 -or -not (Test-Path (Join-Path $foreign 'keep.txt'))) {
        throw '安装程序没有拒绝已有的非 ManualStudio 目录。'
    }

    $target = Join-Path $sandbox 'installed'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $install -Target $target -NoShortcuts -NoRegistry -Quiet
    if ($LASTEXITCODE -ne 0) { throw "隔离安装失败，退出码 $LASTEXITCODE。" }
    if (-not (Test-Path (Join-Path $target 'ManualStudio.exe')) -or -not (Test-Path (Join-Path $target 'uninstall.ps1'))) {
        throw '隔离安装后的文件不完整。'
    }

    $marker = Join-Path $target 'upgrade-marker.txt'
    Set-Content -LiteralPath $marker -Value 'old-version' -Encoding Ascii
    if (-not [string]::IsNullOrWhiteSpace($AppRoot)) {
        $lockedSource = Join-Path $package 'app\ManualStudio.dll'
        if (-not (Test-Path $lockedSource)) { throw '隔离包中找不到用于复制失败测试的 ManualStudio.dll。' }
        $sourceLock = [IO.File]::Open($lockedSource, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
        $copyFailureExitCode = 0
        try {
            $ErrorActionPreference = 'Continue'
            try {
                & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $install -Target $target -NoShortcuts -NoRegistry -Quiet 2>$null
                $copyFailureExitCode = $LASTEXITCODE
            } catch {
                $copyFailureExitCode = 1
            }
        } finally {
            $ErrorActionPreference = 'Stop'
            $sourceLock.Dispose()
        }
        if ($copyFailureExitCode -eq 0) { throw '锁定安装源文件后，升级没有按预期失败。' }
        if (-not (Test-Path $marker)) { throw '复制失败后旧安装目录被改动。' }
        if (Get-ChildItem $sandbox -Directory -Filter '.installed.installing-*') { throw '复制失败后残留安装暂存目录。' }
        if (Get-ChildItem $sandbox -Directory -Filter '.installed.previous-*') { throw '复制失败后残留旧版本暂存目录。' }
    }
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File $install -Target $target -NoShortcuts -NoRegistry -Quiet
    if ($LASTEXITCODE -ne 0) { throw "隔离升级失败，退出码 $LASTEXITCODE。" }
    if (Test-Path $marker) { throw '升级没有完整替换旧程序目录。' }

    # Locked-file uninstall failure must preserve both .manualstudio-install and uninstall.ps1 so retry succeeds.
    $lockedUninstall = Join-Path $target 'locked-uninstall.tmp'
    Set-Content -LiteralPath $lockedUninstall -Value 'busy' -Encoding Ascii
    $uninstallLock = [IO.File]::Open($lockedUninstall, [IO.FileMode]::Open, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $lockedUninstallCode = 0
    try {
        $ErrorActionPreference = 'Continue'
        try {
            & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $target 'uninstall.ps1') -NoShortcuts -NoRegistry -Quiet 2>$null
            $lockedUninstallCode = $LASTEXITCODE
        } catch {
            $lockedUninstallCode = 1
        }
    } finally {
        $ErrorActionPreference = 'Stop'
        $uninstallLock.Dispose()
    }
    if ($lockedUninstallCode -eq 0) { throw '文件被占用时卸载没有按预期失败。' }
    if (-not (Test-Path -LiteralPath (Join-Path $target '.manualstudio-install'))) { throw '卸载失败后丢失了 .manualstudio-install 标记文件。' }
    if (-not (Test-Path -LiteralPath (Join-Path $target 'uninstall.ps1'))) { throw '卸载失败后丢失了 uninstall.ps1，导致无法重试卸载。' }

    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $target 'uninstall.ps1') -NoShortcuts -NoRegistry -Quiet
    if ($LASTEXITCODE -ne 0) { throw "隔离卸载失败，退出码 $LASTEXITCODE。" }
    if (Test-Path $target) { throw '隔离卸载后程序目录仍然存在。' }
    Write-Host 'Installer smoke test passed.'
} finally {
    if (Test-Path $sandbox) {
        $resolved = [IO.Path]::GetFullPath($sandbox)
        if ([IO.Path]::GetFullPath((Split-Path $resolved -Parent)).TrimEnd('\') -ne [IO.Path]::GetFullPath($sandboxRoot).TrimEnd('\')) {
            throw '拒绝清理不在当前项目 out 目录内的路径。'
        }
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
