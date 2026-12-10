# 发布一个 RemoteDesk 版本到 GitHub Releases，并生成更新清单
#
#   一条命令：构建 → 算清单 → 建 Release → 传包 → 生成 update.json
#
#   用法：
#     powershell -ExecutionPolicy Bypass -File .\Publish-Release.ps1 -Version 0.4.4 -Notes "修复托盘图标闪烁"
#     powershell -ExecutionPolicy Bypass -File .\Publish-Release.ps1 -Version 0.4.5 -Notes "..." -Draft
#
#   前置：gh auth login（已登录即可）；仓库需已存在（-Owner/-Repo）。
#   应用里的默认更新源：https://github.com/<Owner>/<Repo>/releases/latest/download/update.json
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = "",
    [ValidateSet("dev", "beta", "stable")][string]$Channel = "dev",
    [string]$Owner = "pierrotto12138-code",
    [string]$Repo = "RemoteDesk",
    [switch]$Draft,
    [switch]$SkipBuild,
    [string]$AppSource = "",
    [string]$CrossDeskSource = "D:\0_APP\CrossDesk",
    [string]$VCRedist = "",
    [string]$EngineExe = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSCommandPath
Set-Location $root

$releaseDir = Join-Path $root "artifacts\release"
$tag = "v$Version"
$assetBase = "https://github.com/$Owner/$Repo/releases/download/$tag"
$manifestLatest = "https://github.com/$Owner/$Repo/releases/latest/download/update.json"

function Step($n, $text) { Write-Host ""; Write-Host "== $n $text" }

# ───────────────────────── 0. 前置检查 ─────────────────────────
Step "0/6" "前置检查"
$gh = Get-Command gh -ErrorAction SilentlyContinue
if (-not $gh) { throw "找不到 gh CLI，请先安装 GitHub CLI。" }
& gh auth status 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "gh 未登录，请先运行 gh auth login。" }
$whoami = (& gh api user --jq .login 2>$null)
Write-Host "    GitHub 账号：$whoami"
& gh repo view "$Owner/$Repo" --json name 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "仓库 $Owner/$Repo 不存在或无权访问，请先创建。" }
& gh release view $tag -R "$Owner/$Repo" 2>&1 | Out-Null
if ($LASTEXITCODE -eq 0) { throw "已存在 $tag，请换一个版本号（或先在 GitHub 上删除该 Release）。" }
Write-Host "    目标：$Owner/$Repo @ $tag（$Channel）"

# ───────────────────────── 1. 构建 ─────────────────────────
Step "1/6" "构建"
if (-not $SkipBuild) {
    & (Join-Path $root "Build-WinUI.ps1") -Version $Version | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "应用构建失败。" }
    & (Join-Path $root "Build-Engine.ps1") | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "引擎构建失败。" }
    $buildArgs = @{ Version = $Version; OutputDirectory = $releaseDir; NoPortable = $true }
    if ($AppSource) { $buildArgs.AppSource = $AppSource }
    if ($CrossDeskSource) { $buildArgs.CrossDeskSource = $CrossDeskSource }
    if ($VCRedist) { $buildArgs.VCRedist = $VCRedist }
    if ($EngineExe) { $buildArgs.EngineExe = $EngineExe }
    & (Join-Path $root "Build-Installer.ps1") @buildArgs | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "安装包构建失败。" }
}
$setup = Join-Path $releaseDir "RemoteDesk-Setup-$Version.exe"
$uninstaller = Join-Path $releaseDir "RemoteDesk-Uninstall-$Version.exe"
if (-not (Test-Path -LiteralPath $setup)) { throw "缺少安装包：$setup" }
# 应用程序集版本必须与发布版本一致（应用内"当前版本"读的就是它）
$checkDir = if ($AppSource) { $AppSource } else { Join-Path $root "artifacts\winui" }
$appDll = Join-Path $checkDir "RemoteDesk.dll"
if (Test-Path -LiteralPath $appDll) {
    $appVersion = (Get-Item -LiteralPath $appDll).VersionInfo.FileVersion
    Write-Host "    应用版本：$appVersion（目标 $Version）"
    if (-not $appVersion.StartsWith($Version)) { throw "应用程序集版本 $appVersion 与目标版本 $Version 不一致，检查 Build-WinUI.ps1 -Version。" }
}
$setupMb = [math]::Round((Get-Item -LiteralPath $setup).Length / 1MB, 1)
Write-Host "    安装包：$setupMb MB"

# ───────────────────────── 2. 生成文件清单 ─────────────────────────
Step "2/6" "生成 files.json（逐文件 SHA256）"
# payload 内容 = 安装包里解出来的 app 目录；这里以 artifacts\winui + 引擎为准
$appDir = if ($AppSource) { $AppSource } else { Join-Path $root "artifacts\winui" }
$engine = if ($EngineExe) { $EngineExe } else { Join-Path $root "artifacts\engine\RemoteDeskEngine.exe" }
$files = [ordered]@{}
Get-ChildItem $appDir -Recurse -File | ForEach-Object {
    $rel = [IO.Path]::GetRelativePath($appDir, $_.FullName).Replace('\', '/')
    $files[$rel] = @{ sha256 = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLower(); size = $_.Length }
}
if (Test-Path -LiteralPath $engine) {
    $files["RemoteDeskEngine.exe"] = @{
        sha256 = (Get-FileHash -LiteralPath $engine -Algorithm SHA256).Hash.ToLower()
        size   = (Get-Item -LiteralPath $engine).Length
    }
}
$filesJson = [ordered]@{
    version = $Version
    channel = $Channel
    createdAt = (Get-Date).ToString("o")
    files = $files
} | ConvertTo-Json -Depth 6
$filesPath = Join-Path $releaseDir "files-$Version.json"
Set-Content -LiteralPath $filesPath -Value $filesJson -Encoding UTF8
Write-Host "    $($files.Count) 个文件"

# ───────────────────────── 3. 生成 update.json ─────────────────────────
Step "3/6" "生成 update.json"
$setupHash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash.ToLower()
$manifest = [ordered]@{
    schema        = 2
    version       = $Version
    channel       = $Channel
    publishedAt   = (Get-Date).ToString("o")
    notes         = $Notes
    installerName = [IO.Path]::GetFileName($setup)
    setupSha256   = $setupHash
    setupSize     = (Get-Item -LiteralPath $setup).Length

    # 应用直接读取的字段（UpdateService 用这三个）
    installer     = "$assetBase/RemoteDesk-Setup-$Version.exe"
    sha256        = $setupHash

    uninstaller   = "$assetBase/RemoteDesk-Uninstall-$Version.exe"
    files         = "$assetBase/files-$Version.json"
    manifestUrl   = $manifestLatest
}
$manifestPath = Join-Path $releaseDir "update.json"
$manifest | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $manifestPath -Encoding UTF8
Write-Host "    应用默认更新源：$manifestLatest"

# ───────────────────────── 4. 建 Release ─────────────────────────
Step "4/6" "创建 GitHub Release $tag"
$notesText = if ([string]::IsNullOrWhiteSpace($Notes)) { "RemoteDesk $Version" } else { $Notes }
$notesFile = Join-Path $releaseDir "notes-$Version.md"
@"
# RemoteDesk $Version

渠道：$Channel
发布：$(Get-Date -Format "yyyy-MM-dd HH:mm")

$notesText
"@ | Set-Content -LiteralPath $notesFile -Encoding UTF8

$createArgs = @("release", "create", $tag,
    "--repo", "$Owner/$Repo",
    "--title", "RemoteDesk $Version",
    "--notes-file", $notesFile,
    "--latest")
if ($Draft) { $createArgs += "--draft" }
& gh @createArgs
if ($LASTEXITCODE -ne 0) { throw "创建 Release 失败。" }

# ───────────────────────── 5. 上传资产 ─────────────────────────
Step "5/6" "上传资产"
$assets = @($setup, $manifestPath, $filesPath, $notesFile)
if (Test-Path -LiteralPath $uninstaller) { $assets += $uninstaller }
foreach ($asset in $assets) {
    $name = [IO.Path]::GetFileName($asset)
    Write-Host "    ↑ $name ($([math]::Round((Get-Item -LiteralPath $asset).Length / 1MB, 1)) MB)"
    & gh release upload $tag $asset --repo "$Owner/$Repo" --clobber
    if ($LASTEXITCODE -ne 0) { throw "上传失败：$name" }
}

# ───────────────────────── 6. 收尾 ─────────────────────────
Step "6/6" "完成"
$url = & gh release view $tag --repo "$Owner/$Repo" --json url --jq .url
Write-Host ""
Write-Host "  Release   : $url"
Write-Host "  安装包    : $assetBase/RemoteDesk-Setup-$Version.exe  ($setupMb MB)"
Write-Host "  更新清单  : $manifestLatest"
Write-Host "  应用设置里填上面这个更新清单地址即可。"
if ($Draft) { Write-Host ""; Write-Host "  当前是草稿，确认后在 GitHub 上 Publish 才会变成 latest。" }