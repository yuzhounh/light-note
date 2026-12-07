param(
    [string]$SourceDirectory,
    [switch]$WaitForExit
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($SourceDirectory)) { $SourceDirectory = Join-Path $root 'artifacts\development\staged\win-x64' }
$source = [IO.Path]::GetFullPath($SourceDirectory)
$target = [IO.Path]::GetFullPath((Join-Path $root 'artifacts\development\current\win-x64'))
if (!$source.StartsWith($root + '\', [StringComparison]::OrdinalIgnoreCase) -or $source -eq $target -or
    $source.StartsWith($target + '\', [StringComparison]::OrdinalIgnoreCase) -or
    $target.StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw '源包必须位于原工作区，并与日用目录分开。'
}
$package = & (Join-Path $PSScriptRoot 'assert-daily-package.ps1') -PackageDirectory $source
$processes = @(Get-Process -Name LightNote -ErrorAction SilentlyContinue)
if ($processes.Count -and !$WaitForExit) { throw 'LightNote 仍在运行，请从托盘正常退出后再安装；不会强制结束进程。' }
foreach ($process in $processes) { $process.WaitForExit() }
if (@(Get-Process -Name LightNote -ErrorAction SilentlyContinue).Count) { throw '检测到新的 LightNote 进程，安装已取消。' }
$logDirectory = Join-Path $root 'tmp\Daily Update'
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
& robocopy $source $target /E /COPY:DAT /DCOPY:DAT /R:1 /W:1 /NP /NFL /NDL "/LOG:$(Join-Path $logDirectory 'Copy.log')" | Out-Null
$copyCode = $LASTEXITCODE
if ($copyCode -gt 7) { throw "程序复制失败：robocopy $copyCode" }
& (Join-Path $PSScriptRoot 'assert-daily-package.ps1') -PackageDirectory $target
[ordered]@{
    InstalledAt = [DateTimeOffset]::Now.ToString('o'); Source = $source; Target = $target
    Version = $package.Version; SelfContained = $true; CopyExitCode = $copyCode
    StartupAcceptance = 'pending'; StartedAutomatically = $false
    UserDataPath = Join-Path ([Environment]::GetFolderPath('UserProfile')) '.lightnote'
} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $logDirectory 'Install.json') -Encoding utf8
Write-Host '完整自包含包已复制；请按项目规则完成原桌面入口启动验收。未自动启动或改写用户数据。'
