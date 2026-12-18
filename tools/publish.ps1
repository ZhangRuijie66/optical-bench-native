<#
.SYNOPSIS
  发布「光学平台」自包含便携版（免安装、无需 .NET 运行时与 Windows App SDK 框架包）。

.DESCRIPTION
  产物目录：publish\OpticalBench\（含 OpticalBench.App.exe，可整目录拷走运行）
  默认不创建桌面快捷方式；需要时显式加 -CreateShortcut。

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\publish.ps1
  powershell -ExecutionPolicy Bypass -File tools\publish.ps1 -CreateShortcut
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$Runtime = 'win-x64',
    [switch]$CreateShortcut,
    [switch]$Zip
)

$ErrorActionPreference = 'Stop'

# 本机 .NET SDK 10 安装在用户目录（系统 PATH 里的 dotnet 只有运行时）
$dotnet = Join-Path $env:USERPROFILE '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($cmd) { $dotnet = $cmd.Source }
}
if (-not $dotnet) { throw '找不到 dotnet SDK，请先安装 .NET SDK 10。' }

$root = Split-Path -Parent $PSScriptRoot
$proj = Join-Path $root 'src\OpticalBench.App\OpticalBench.App.csproj'
$updaterProj = Join-Path $root 'src\OpticalBench.Updater\OpticalBench.Updater.csproj'
$out = Join-Path $root 'publish\OpticalBench'
$updaterOut = Join-Path $root 'publish\OpticalBench.Updater'

Write-Host "==> 发布 $Configuration / $Runtime -> $out"
# 注意：不要传 -p:PublishReadyToRun=false —— 命令行全局属性会覆盖 csproj 里 Release 的 PublishReadyToRun=True，
# 导致发布包实际没有 R2R。让 csproj 的设置生效。
& $dotnet publish $proj `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishTrimmed=false `
    -o $out
if ($LASTEXITCODE -ne 0) { throw "发布失败（退出码 $LASTEXITCODE）" }

$exe = Join-Path $out 'OpticalBench.App.exe'
if (-not (Test-Path $exe)) { throw "未生成 $exe" }

# 自动更新器：控制台自包含，发布产物拷进 App 发布目录根（与 OpticalBench.App.exe 同级，文件名 OpticalBench.Updater.exe）
Write-Host "==> 发布更新器 $Configuration / $Runtime -> $updaterOut"
if (Test-Path $updaterOut) { Remove-Item -Recurse -Force $updaterOut }
& $dotnet publish $updaterProj `
    -c $Configuration `
    -r $Runtime `
    --self-contained true `
    -p:PublishTrimmed=false `
    -o $updaterOut
if ($LASTEXITCODE -ne 0) { throw "更新器发布失败（退出码 $LASTEXITCODE）" }

$updaterSrc = Join-Path $updaterOut 'OpticalBench.Updater.exe'
if (-not (Test-Path $updaterSrc)) { throw "未生成 $updaterSrc" }
# 更新器是单文件（见 OpticalBench.Updater.csproj 的 PublishSingleFile），只拷这一个 exe 到 App 发布目录根。
Copy-Item -Path $updaterSrc -Destination (Join-Path $out 'OpticalBench.Updater.exe') -Force
$updaterDst = Join-Path $out 'OpticalBench.Updater.exe'
if (-not (Test-Path $updaterDst)) { throw "更新器未进入发布目录：$updaterDst" }
Write-Host "==> 已放入更新器：$updaterDst"

$size = (Get-ChildItem -Recurse -File $out | Measure-Object Length -Sum)
Write-Host ("==> 完成：{0} 个文件，{1:N1} MB" -f $size.Count, ($size.Sum / 1MB))

if ($Zip) {
    $zipPath = Join-Path $root 'publish\OpticalBench-win-x64.zip'
    if (Test-Path $zipPath) { Remove-Item -Force $zipPath }
    Compress-Archive -Path (Join-Path $out '*') -DestinationPath $zipPath -CompressionLevel Optimal
    Write-Host ("==> 已打包：{0}（{1:N1} MB）" -f $zipPath, ((Get-Item $zipPath).Length / 1MB))
}

if ($CreateShortcut) {
    $lnk = Join-Path ([Environment]::GetFolderPath('Desktop')) '光学平台.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $sc = $shell.CreateShortcut($lnk)
    $sc.TargetPath = $exe
    $sc.WorkingDirectory = $out
    $sc.IconLocation = "$exe,0"
    $sc.Description = '光学平台 · 光路仿真'
    $sc.Save()
    Write-Host "==> 已创建桌面快捷方式：$lnk"
}
