<#
.SYNOPSIS
  发一个 GitHub Release：构建便携版 → 打包 zip → 打 tag → gh release create（上传更新包）。

.DESCRIPTION
  前提：版本号已经改好并提交（src\OpticalBench.Core\Updates\AppVersion.cs 的 Current、csproj 的 <Version>），
  工作区干净。脚本会检查 AppVersion.Current 与 -Version 一致。
  资产命名固定：OpticalBench-win-x64-v<Version>.zip（更新模块按名字里的 win-x64 + .zip 挑包）。
  需要 gh 已登录且有 repo 权限。git 直连不通时请先处理代理。

  发版说明三选一（互斥）：
    -Notes "<文本>"      直接把这段文字作为发版说明（默认「光学平台 vX.Y.Z」），写入 dist\notes-vX.Y.Z.md。
    -NotesFile <路径>    用现成的 Markdown 文件作为发版说明（相对路径按仓库根目录解析）。
    -GenerateNotes      不提供说明文件，交给 gh release create --generate-notes 自动生成。

.EXAMPLE
  pwsh tools\release.ps1 -Version 1.0.0 -Notes "首个公开版本"

.EXAMPLE
  pwsh tools\release.ps1 -Version 1.0.0 -NotesFile docs\release-notes\v1.0.0.md

.EXAMPLE
  pwsh tools\release.ps1 -Version 1.0.0 -GenerateNotes
#>
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = '',
    [string]$NotesFile = '',
    [switch]$GenerateNotes,
    [string]$Repo = 'ZhangRuijie66/optical-bench-native',
    [switch]$SkipBuild,
    [switch]$SkipPush
)

$ErrorActionPreference = 'Stop'
if ($Version.StartsWith('v')) { $Version = $Version.Substring(1) }
$tag = "v$Version"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root

# 0) 发版说明来源：-Notes / -NotesFile / -GenerateNotes 互斥；都不传时保持原有行为。
if ($GenerateNotes -and ($Notes -or $NotesFile)) { throw '-GenerateNotes 不能与 -Notes / -NotesFile 同时使用' }
if ($NotesFile -and $Notes) { throw '-NotesFile 不能与 -Notes 同时使用' }
if ($NotesFile) {
    $notesCandidate = if ([System.IO.Path]::IsPathRooted($NotesFile)) { $NotesFile } else { Join-Path $root $NotesFile }
    if (-not (Test-Path -LiteralPath $notesCandidate -PathType Leaf)) { throw "找不到发版说明文件：$NotesFile" }
    $NotesFile = (Resolve-Path -LiteralPath $notesCandidate).Path
}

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
# 注：发版标签是带注解的（git tag -a），refs/tags/<tag> 本身是 tag 对象的哈希，要 ^{commit} 剥出来才能和 HEAD 比。
$existingTag = git rev-parse -q --verify "refs/tags/$tag^{commit}" 2>$null
if ($existingTag) {
    $head = git rev-parse HEAD
    if ($existingTag -ne $head) { throw "tag $tag 已存在且指向别的提交（$existingTag）；本地删掉它（git tag -d $tag）或换版本号。" }
} else { git tag -a $tag -m "v$Version" }
if (-not $SkipPush) {
    git push origin $tag
    if ($LASTEXITCODE -ne 0) { throw "git push $tag 失败" }
}

# 3) GitHub Release（带更新包）
if ($GenerateNotes) {
    # 由 GitHub 根据提交/PR 自动生成说明：不传 --notes-file，改传 --generate-notes。
    gh release create $tag $asset --repo $Repo --title "v$Version" --generate-notes
    if ($LASTEXITCODE -ne 0) { throw 'gh release create 失败' }
} else {
    if ($NotesFile) {
        $notesPath = $NotesFile
    } else {
        if (-not $Notes) { $Notes = "光学平台 v$Version" }
        $notesPath = Join-Path $dist ("notes-$tag.md")
        Set-Content -Path $notesPath -Value $Notes -Encoding UTF8
    }
    gh release create $tag $asset --repo $Repo --title "v$Version" --notes-file $notesPath
    if ($LASTEXITCODE -ne 0) { throw 'gh release create 失败' }
}

Write-Host "==> 已发布：https://github.com/$Repo/releases/tag/$tag"
