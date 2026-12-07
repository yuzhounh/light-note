param([Parameter(Mandatory = $true)][string]$PackageDirectory)
$ErrorActionPreference = 'Stop'
$package = [IO.Path]::GetFullPath($PackageDirectory)
$required = @('LightNote.exe', 'LightNote.dll', 'LightNote.deps.json', 'LightNote.runtimeconfig.json',
    'hostfxr.dll', 'hostpolicy.dll', 'coreclr.dll', 'System.Private.CoreLib.dll', 'PresentationFramework.dll', 'Editor\index.html')
foreach ($file in $required) {
    if (!(Test-Path -LiteralPath (Join-Path $package $file) -PathType Leaf)) { throw "日用包不完整，缺少 ${file}：$package" }
}
$runtime = (Get-Content -LiteralPath (Join-Path $package 'LightNote.runtimeconfig.json') -Raw | ConvertFrom-Json).runtimeOptions
if ($runtime.framework -or $runtime.frameworks) {
    throw '拒绝安装依赖外部 .NET 的构建。请使用 dotnet publish -r win-x64 --self-contained true；不能复制普通 bin/Debug 或 bin/Release 输出。'
}
$included = @($runtime.includedFrameworks | ForEach-Object { $_.name })
foreach ($framework in @('Microsoft.NETCore.App', 'Microsoft.WindowsDesktop.App')) {
    if ($framework -notin $included) { throw "自包含日用包未声明包含 $framework。" }
}
$deps = Get-Content -LiteralPath (Join-Path $package 'LightNote.deps.json') -Raw | ConvertFrom-Json
if ($deps.runtimeTarget.name -notlike '*/win-x64') { throw '日用包必须为 win-x64。' }
if (@($deps.libraries.PSObject.Properties.Name | Where-Object { $_ -like 'AngleSharp/*' }).Count) {
    foreach ($file in @('AngleSharp.dll', 'Third Party Notices\AngleSharp License.txt')) {
        if (!(Test-Path -LiteralPath (Join-Path $package $file) -PathType Leaf)) { throw "日用包缺少 HTML 解析器或许可声明：$file" }
    }
}
[pscustomobject]@{ Package = $package; Version = (Get-Item -LiteralPath (Join-Path $package 'LightNote.exe')).VersionInfo.FileVersion; SelfContained = $true }
