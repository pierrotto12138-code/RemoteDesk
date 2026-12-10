# 发布一个 RemoteDesk 版本到 GitHub Releases，并生成更新清单 + 差量包
#
#   一条命令：构建 → 文件清单 → 差量包 → 更新清单 → 建 Release → 上传
#
#   用法：
#     powershell -ExecutionPolicy Bypass -File .\Publish-Release.ps1 -Version 0.4.5 -Notes "修了什么"
#     powershell -ExecutionPolicy Bypass -File .\Publish-Release.ps1 -Version 0.4.6 -Notes "..." -NoDelta
#
#   前置：gh auth login；仓库已存在。
#   应用默认更新源：https://github.com/<Owner>/<Repo>/releases/latest/download/update.json
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = "",
    [string]$MinSupported = "",
    [ValidateSet("dev", "beta", "stable")][string]$Channel = "dev",
    [string]$Owner = "pierrotto12138-code",
    [string]$Repo = "RemoteDesk",
    [switch]$Draft,
    [switch]$SkipBuild,
    [switch]$NoDelta,
    [switch]$DryRun,
    [int]$KeepReleases = 5,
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
Step "0/7" "前置检查"
if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw "找不到 gh CLI。" }
& gh auth status 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "gh 未登录，请先 gh auth login。" }
& gh repo view "$Owner/$Repo" --json name 2>&1 | Out-Null
if ($LASTEXITCODE -ne 0) { throw "仓库 $Owner/$Repo 不存在或无权访问。" }
& gh release view $tag -R "$Owner/$Repo" 2>&1 | Out-Null
if ($LASTEXITCODE -eq 0) { throw "已存在 $tag，请换版本号。" }
Write-Host "    仓库：$Owner/$Repo   目标：$tag（$Channel）"

# ───────────────────────── 1. 构建 ─────────────────────────
Step "1/7" "构建"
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

$appDir = if ($AppSource) { $AppSource } else { Join-Path $root "artifacts\winui" }
$engine = if ($EngineExe) { $EngineExe } else { Join-Path $root "artifacts\engine\RemoteDeskEngine.exe" }

# 应用程序集版本必须与发布版本一致（应用内"当前版本"读的就是它）
$appDll = Join-Path $appDir "RemoteDesk.dll"
if (Test-Path -LiteralPath $appDll) {
    $appVersion = (Get-Item -LiteralPath $appDll).VersionInfo.FileVersion
    Write-Host "    应用版本：$appVersion（目标 $Version）"
    if (-not $appVersion.StartsWith($Version)) { throw "应用程序集版本 $appVersion 与目标 $Version 不一致。" }
}
Write-Host "    安装包：$([math]::Round((Get-Item -LiteralPath $setup).Length / 1MB, 1)) MB"

# ───────────────────────── 2. 文件清单 ─────────────────────────
Step "2/7" "生成 files.json"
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
$filesPath = Join-Path $releaseDir "files-$Version.json"
[ordered]@{ version = $Version; channel = $Channel; createdAt = (Get-Date).ToString("o"); files = $files } |
    ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $filesPath -Encoding UTF8
Write-Host "    $($files.Count) 个文件"

# ───────────────────────── 3. 差量包 ─────────────────────────
Step "3/7" "生成差量包"
$deltaZip = $null
$deltaEntry = $null
$prevVersion = $null

if (-not $NoDelta) {
    $others = & gh release list --repo "$Owner/$Repo" --limit 20 --json tagName | ConvertFrom-Json |
        Where-Object { $_.tagName -ne $tag }
    $prevTag = ($others | Select-Object -First 1).tagName
    if (-not $prevTag) {
        Write-Host "    没有上一版，跳过（首个版本只能全量）。"
    }
    else {
        $prevVersion = $prevTag.TrimStart('v', 'V')
        $tmp = Join-Path ([IO.Path]::GetTempPath()) ("rd-prev-" + [guid]::NewGuid().ToString("N"))
        New-Item -ItemType Directory -Force -Path $tmp | Out-Null
        & gh release download $prevTag --repo "$Owner/$Repo" --pattern "files-*.json" --dir $tmp --clobber 2>&1 | Out-Null
        $prevFile = Get-ChildItem $tmp -Filter "files-*.json" -ErrorAction SilentlyContinue | Select-Object -First 1
        $prevFiles = $null
        if ($prevFile) { $prevFiles = Get-Content -LiteralPath $prevFile.FullName -Raw | ConvertFrom-Json }
        Remove-Item -LiteralPath $tmp -Recurse -Force -ErrorAction SilentlyContinue

        if (-not $prevFiles) {
            Write-Host "    上一版 $prevTag 没有 files.json，跳过差量。"
        }
        else {
            $prevHashes = @{}
            foreach ($p in $prevFiles.files.PSObject.Properties) { $prevHashes[$p.Name] = $p.Value.sha256 }
            $changedKeys = @()
            foreach ($k in $files.Keys) {
                if (-not $prevHashes.ContainsKey($k) -or $prevHashes[$k] -ne $files[$k].sha256) { $changedKeys += $k }
            }
            $removedKeys = @($prevHashes.Keys | Where-Object { -not $files.Contains($_) })

            $deltaRoot = Join-Path $releaseDir ".delta-build-$Version"
            Remove-Item -LiteralPath $deltaRoot -Recurse -Force -ErrorAction SilentlyContinue
            $payloadDir = Join-Path $deltaRoot "payload"
            New-Item -ItemType Directory -Force -Path $payloadDir | Out-Null

            foreach ($k in $changedKeys) {
                $source = if ($k -eq "RemoteDeskEngine.exe") { $engine } else { Join-Path $appDir ($k -replace '/', '\') }
                $dest = Join-Path $payloadDir ($k -replace '/', '\')
                $destDir = Split-Path -Parent $dest
                if ($destDir -and -not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Force -Path $destDir | Out-Null }
                Copy-Item -LiteralPath $source -Destination $dest -Force
            }

            $changedMap = [ordered]@{}
            foreach ($k in $changedKeys) { $changedMap[$k] = $files[$k].sha256 }
            $allMap = [ordered]@{}
            foreach ($k in $files.Keys) { $allMap[$k] = $files[$k].sha256 }

            [ordered]@{
                from    = $prevVersion
                to      = $Version
                changed = $changedMap
                removed = $removedKeys
                all     = $allMap
            } | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $deltaRoot "delta.json") -Encoding UTF8

            $deltaName = "delta-$prevVersion-to-$Version.zip"
            $deltaZip = Join-Path $releaseDir $deltaName
            Remove-Item -LiteralPath $deltaZip -Force -ErrorAction SilentlyContinue
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            [IO.Compression.ZipFile]::CreateFromDirectory($deltaRoot, $deltaZip, [IO.Compression.CompressionLevel]::Optimal, $false)
            Remove-Item -LiteralPath $deltaRoot -Recurse -Force -ErrorAction SilentlyContinue

            $deltaHash = (Get-FileHash -LiteralPath $deltaZip -Algorithm SHA256).Hash.ToLower()
            $deltaSize = (Get-Item -LiteralPath $deltaZip).Length
            $deltaEntry = [ordered]@{ from = $prevVersion; url = "$assetBase/$deltaName"; sha256 = $deltaHash; size = $deltaSize }
            Write-Host ("    从 {0}：变更 {1} 个 / 删除 {2} 个 → 差量包 {3:N1} MB" -f $prevVersion, $changedKeys.Count, $removedKeys.Count, ($deltaSize / 1MB))
        }
    }
}

# ───────────────────────── 4. 更新清单 ─────────────────────────
Step "4/7" "生成 update.json"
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

    # 应用直接读取的三个字段
    installer     = "$assetBase/RemoteDesk-Setup-$Version.exe"
    sha256        = $setupHash

    uninstaller   = "$assetBase/RemoteDesk-Uninstall-$Version.exe"
    files         = "$assetBase/files-$Version.json"
    manifestUrl   = $manifestLatest
    deltas        = @()
}
if (-not [string]::IsNullOrWhiteSpace($MinSupported)) { $manifest.minSupported = $MinSupported }
if ($deltaEntry) { $manifest.deltas = @($deltaEntry) }
$manifestPath = Join-Path $releaseDir "update.json"
$manifest | ConvertTo-Json -Depth 6 | Set-Content -LiteralPath $manifestPath -Encoding UTF8

# ───────────────────────── 5. 建 Release ─────────────────────────
if ($DryRun) {
    Write-Host ""
    Write-Host "  [DryRun] 跳过创建 Release 与上传。"
    Write-Host "  全量    : $setup"
    if ($deltaZip) { Write-Host ("  差量    : {0}（{1:N2} MB）" -f $deltaZip, ((Get-Item $deltaZip).Length / 1MB)) }
    return
}

Step "5/7" "创建 GitHub Release $tag"
$notesText = if ([string]::IsNullOrWhiteSpace($Notes)) { "RemoteDesk $Version" } else { $Notes }
$notesFile = Join-Path $releaseDir "notes-$Version.md"
@"
# RemoteDesk $Version

渠道：$Channel
发布：$(Get-Date -Format "yyyy-MM-dd HH:mm")

$notesText
"@ | Set-Content -LiteralPath $notesFile -Encoding UTF8

$createArgs = @("release", "create", $tag, "--repo", "$Owner/$Repo",
    "--title", "RemoteDesk $Version", "--notes-file", $notesFile, "--latest")
if ($Draft) { $createArgs += "--draft" }
& gh @createArgs
if ($LASTEXITCODE -ne 0) { throw "创建 Release 失败。" }

# ───────────────────────── 6. 上传 ─────────────────────────
Step "6/7" "上传资产"
$assets = @($setup, $manifestPath, $filesPath, $notesFile)
if (Test-Path -LiteralPath $uninstaller) { $assets += $uninstaller }
if ($deltaZip -and (Test-Path -LiteralPath $deltaZip)) { $assets += $deltaZip }
foreach ($asset in $assets) {
    $name = [IO.Path]::GetFileName($asset)
    Write-Host "    ↑ $name ($([math]::Round((Get-Item -LiteralPath $asset).Length / 1MB, 2)) MB)"
    & gh release upload $tag $asset --repo "$Owner/$Repo" --clobber
    if ($LASTEXITCODE -ne 0) { throw "上传失败：$name" }
}

# ───────────────────────── 7. 收尾 ─────────────────────────
# 淘汰旧版本，避免 GitHub 上攒一堆
if (-not $Draft -and $KeepReleases -gt 0) {
    $all = & gh release list --repo "$Owner/$Repo" --limit 100 --json tagName,createdAt |
        ConvertFrom-Json | Sort-Object createdAt -Descending
    $stale = @($all | Select-Object -Skip $KeepReleases)
    foreach ($old in $stale) {
        Write-Host "    - 淘汰旧版本 $($old.tagName)"
        & gh release delete $old.tagName --repo "$Owner/$Repo" --yes --cleanup-tag 2>&1 | Out-Null
    }
}

Step "7/7" "完成"
$url = & gh release view $tag --repo "$Owner/$Repo" --json url --jq .url
Write-Host ""
Write-Host "  Release  : $url"
Write-Host "  全量     : $("$assetBase/RemoteDesk-Setup-$Version.exe")"
if ($deltaEntry) { Write-Host ("  差量     : {0}（{1:N1} MB，来自 {2}）" -f $deltaEntry.url, ($deltaEntry.size / 1MB), $deltaEntry.from) }
Write-Host "  更新清单 : $manifestLatest"
if ($Draft) { Write-Host ""; Write-Host "  当前是草稿，Publish 之后才会成为 latest。" }