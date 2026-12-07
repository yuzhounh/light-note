param(
    [string]$Configuration = 'Debug',
    [switch]$InstallDaily
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $projectRoot 'src\LightNote.App\LightNote.App.csproj'
$editorDirectory = Join-Path $projectRoot 'editor'
$stagingDirectory = Join-Path $projectRoot 'artifacts\development\staged\win-x64'
Push-Location $editorDirectory
try {
    npm run build
    if ($LASTEXITCODE -ne 0) { throw "编辑器构建失败：$LASTEXITCODE" }
}
finally { Pop-Location }
dotnet publish $projectPath --configuration $Configuration --runtime win-x64 --self-contained true `
    -p:WindowsAppSDKSelfContained=true --output $stagingDirectory
if ($LASTEXITCODE -ne 0) { throw "自包含发布失败：$LASTEXITCODE" }
& (Join-Path $PSScriptRoot 'assert-daily-package.ps1') -PackageDirectory $stagingDirectory
if ($InstallDaily) {
    & (Join-Path $PSScriptRoot 'install-daily-update.ps1') -SourceDirectory $stagingDirectory
}
Write-Host "自包含日用包已生成：$stagingDirectory"
