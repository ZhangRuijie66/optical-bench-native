<#
.SYNOPSIS
  发一个 GitHub Release：构建便携版 → 打包 zip → 打 tag → gh release create（上传更新包）。

.DESCRIPTION
  前提：版本号已经改好并提交（src\OpticalBench.Core\Updates\AppVersion.cs 的 Current、csproj 的 <Version>），
  工作区干净。脚本会检查 AppVersion.Current 与 -Version 一致。
  资产命名固定：OpticalBench-win-x64-v<Version>.zip（更新模块按名字里的 win-x64 + .zip 挑包）。
  需要 gh 已登录且有 repo 权限。git 直连不通时请先处理代理。

.EXAMPLE
  pwsh tools\release.ps1 -Version 1.0.0 -Notes "首个公开版本"
#>
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = '',
    [string]$Repo = 'ZhangRuijie66/optical-bench-native',
    [switch]$SkipBuild,
    [switch]$SkipPush
)

$ErrorActionPreference = 'Stop'
if ($Version.StartsWith('v')) { $Version = $Version.Substring(1) }
$tag = "v$Version"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# 0) 版本号一致性
$verSrc = Get-Content (Join-Path $root 'src\OpticalBench.Core\Updates\AppVersion.cs') -Raw -Encoding UTF8
$m = [regex]::Match($verSrc, 'Current\s*\{\s*get;\s*\}\s*=\s*new\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*\)')
if (-not $m.Success) { throw '读不到 AppVersion.Current' }
$cur = "$($m.Groups[1].Value).$($m.Groups[2].Value).$($m.Groups[3].Value)"
if ($cur -ne $Version) { throw "AppVersion.Current = $cur 与 -Version $Version 不一致：先把版本号改好再发版。" }

if (git status --porcelain) { throw '工作区不干净：先提交再发版。' }

# 1) 构建 + 打包
if (-not $SkipBuild) {
    & (Join-Path $PSScriptRoot 'publish.ps1') -Zip
    if ($LASTEXITCODE -ne 0) { throw 'publish.ps1 失败' }
}
$zip = Join-Path $root 'publish\OpticalBench-win-x64.zip'
if (-not (Test-Path $zip)) { throw "找不到 $zip（先跑 tools\publish.ps1 -Zip）" }

# 更新包必须带更新器（与 OpticalBench.App.exe 同级的 OpticalBench.Updater.exe），否则装好的 v1.0.0 无法自动更新。
Add-Type -AssemblyName System.IO.Compression.FileSystem
$za = [System.IO.Compression.ZipFile]::OpenRead($zip)
try {
    $names = $za.Entries | ForEach-Object { $_.FullName }
    if (-not ($names | Where-Object { $_ -eq 'OpticalBench.Updater.exe' })) {
        throw "更新包 $zip 里没有 OpticalBench.Updater.exe（publish.ps1 是否跑过最新版？）"
    }
    if (-not ($names | Where-Object { $_ -eq 'OpticalBench.App.exe' })) { throw "更新包 $zip 里没有 OpticalBench.App.exe" }
} finally { $za.Dispose() }
Write-Host '==> 更新包已含 OpticalBench.Updater.exe'

$dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Path $dist -Force | Out-Null
$asset = Join-Path $dist ("OpticalBench-win-x64-{0}.zip" -f $tag)
Copy-Item $zip $asset -Force
Write-Host ("==> 更新包：{0}（{1:N1} MB）" -f $asset, ((Get-Item $asset).Length / 1MB))

# 2) 推送 main + tag
if (-not $SkipPush) {
    git push origin main
    if ($LASTEXITCODE -ne 0) { throw 'git push main 失败' }
}
$existingTag = git rev-parse -q --verify "refs/tags/$tag" 2>$null
if ($existingTag) {
    $head = git rev-parse HEAD
    if ($existingTag -ne $head) { throw "tag $tag 已存在且指向别的提交（$existingTag）；本地删掉它（git tag -d $tag）或换版本号。" }
} else { git tag -a $tag -m "v$Version" }
if (-not $SkipPush) {
    git push origin $tag
    if ($LASTEXITCODE -ne 0) { throw "git push $tag 失败" }
}

# 3) GitHub Release（带更新包）
if (-not $Notes) { $Notes = "光学平台 v$Version" }
$notesFile = Join-Path $dist ("notes-$tag.md")
Set-Content -Path $notesFile -Value $Notes -Encoding UTF8
gh release create $tag $asset --repo $Repo --title "v$Version" --notes-file $notesFile
if ($LASTEXITCODE -ne 0) { throw 'gh release create 失败' }

Write-Host "==> 已发布：https://github.com/$Repo/releases/tag/$tag"
