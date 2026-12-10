# 构建 RemoteDesk 安装包（单文件 exe + 内嵌 payload）与独立卸载程序
#
#   产出：
#     artifacts\release\RemoteDesk-Setup-<ver>.exe      安装包（内嵌 payload，双击即装）
#     artifacts\release\RemoteDesk-Uninstall-<ver>.exe  独立卸载程序（安装时也会被放进安装目录）
#     artifacts\release\RemoteDesk-<ver>-portable.zip   便携包（直接解压可用，不写注册表/服务）
#     artifacts\release\update.json                     应用内更新清单
#
#   示例：
#     powershell -ExecutionPolicy Bypass -File .\Build-Installer.ps1
#     powershell -ExecutionPolicy Bypass -File .\Build-Installer.ps1 -Version 0.4.1 -NoPortable
param(
    [string]$Version = "0.4.0",
    [string]$OutputDirectory = "",
    [string]$AppSource = "",
    [string]$CrossDeskSource = "D:\0_APP\CrossDesk",
    [string]$VCRedist = "",
    [string]$EngineExe = "",
    [switch]$NoPortable,
    [switch]$SkipCrossDesk
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSCommandPath
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = Join-Path $root "artifacts\release" }
if ([string]::IsNullOrWhiteSpace($AppSource)) { $AppSource = Join-Path $root "artifacts\winui" }
if ([string]::IsNullOrWhiteSpace($VCRedist)) { $VCRedist = Join-Path $root "artifacts\prereqs\vc_redist.x64.exe" }
if ([string]::IsNullOrWhiteSpace($EngineExe)) { $EngineExe = Join-Path $root "artifacts\engine\RemoteDeskEngine.exe" }

$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$sources = @(
    (Join-Path $root "installer\Program.cs"),
    (Join-Path $root "installer\Engine.cs"),
    (Join-Path $root "installer\Support.cs")
)
$manifest = Join-Path $root "installer\Install.manifest"
$icon = Join-Path $root "src\RemoteDesk.WinUI\Assets\app-icon.ico"

foreach ($file in @($csc, $manifest, $icon) + $sources) {
    if (-not (Test-Path -LiteralPath $file)) { throw "缺少构建输入：$file" }
}
if (-not (Test-Path -LiteralPath $AppSource)) { throw "缺少应用构建：$AppSource（先跑 Build-WinUI.ps1）" }
if (-not (Test-Path -LiteralPath (Join-Path $AppSource "RemoteDesk.exe"))) { throw "$AppSource 里没有 RemoteDesk.exe" }
if (-not $SkipCrossDesk -and -not (Test-Path -LiteralPath $CrossDeskSource)) { throw "缺少 CrossDesk 运行时：$CrossDeskSource" }

$packageRoot = Join-Path $root ("artifacts\package\build-" + [guid]::NewGuid().ToString("N"))
$payloadRoot = Join-Path $packageRoot "payload"
$payloadZip = Join-Path $packageRoot "payload.zip"
$obj = Join-Path $packageRoot "obj"
New-Item -ItemType Directory -Force -Path (Join-Path $payloadRoot "app"), (Join-Path $payloadRoot "crossdesk"), $obj | Out-Null
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

$commonArgs = @(
    "/nologo", "/target:winexe", "/platform:x64", "/langversion:5", "/optimize+",
    "/r:System.dll", "/r:System.Core.dll", "/r:System.Windows.Forms.dll", "/r:System.Drawing.dll",
    "/r:System.IO.Compression.dll", "/r:System.IO.Compression.FileSystem.dll", "/r:System.Runtime.Serialization.dll",
    "/win32icon:$icon", "/win32manifest:$manifest"
)

function New-AssemblyInfo([string]$path, [string]$file) {
    @"
using System.Reflection;
[assembly: AssemblyVersion("$Version.0")]
[assembly: AssemblyFileVersion("$Version.0")]
[assembly: AssemblyTitle("$file")]
[assembly: AssemblyProduct("RemoteDesk")]
[assembly: AssemblyCompany("RemoteDesk")]
"@ | Set-Content -LiteralPath $path -Encoding UTF8
}

try {
    Write-Host "== 1/5 组装 payload =="
    Copy-Item (Join-Path $AppSource "*") (Join-Path $payloadRoot "app") -Recurse -Force
    if (Test-Path -LiteralPath $EngineExe) { Copy-Item $EngineExe (Join-Path $payloadRoot "app\RemoteDeskEngine.exe") -Force }
    else { Write-Warning "缺少引擎：$EngineExe" }
    if (Test-Path -LiteralPath $VCRedist) {
        Copy-Item $VCRedist (Join-Path $payloadRoot "vc_redist.x64.exe") -Force
        Write-Host "   已包含 VC++ 运行库"
    }
    if (-not $SkipCrossDesk) {
        $names = @("CrossDesk.exe", "crossdesk_service.exe", "crossdesk_session_helper.exe",
            "crossdesk_privacy_cursor_helper.exe", "crossdesk_privacy_window.dll", "slint_cpp.dll", "wgc_plugin.dll")
        foreach ($name in $names) {
            $source = Join-Path $CrossDeskSource $name
            if (Test-Path -LiteralPath $source) { Copy-Item -LiteralPath $source -Destination (Join-Path $payloadRoot "crossdesk") -Force }
            else { Write-Warning "缺少 CrossDesk 文件：$name" }
        }
        $driver = Join-Path $CrossDeskSource "usbmmidd_v2"
        if (Test-Path -LiteralPath $driver) { Copy-Item -LiteralPath $driver -Destination (Join-Path $payloadRoot "crossdesk") -Recurse -Force }
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($payloadRoot, $payloadZip, [IO.Compression.CompressionLevel]::Optimal, $false)
    $payloadMb = [math]::Round((Get-Item -LiteralPath $payloadZip).Length / 1MB, 1)
    Write-Host "   payload.zip = $payloadMb MB"

    Write-Host "== 2/5 编译卸载程序 =="
    New-AssemblyInfo (Join-Path $obj "Uninstall.AssemblyInfo.cs") "RemoteDesk Uninstall"
    $uninstaller = Join-Path $OutputDirectory "RemoteDesk-Uninstall-$Version.exe"
    & $csc @commonArgs "/out:$uninstaller" (Join-Path $obj "Uninstall.AssemblyInfo.cs") @sources
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $uninstaller)) { throw "卸载程序编译失败。" }

    Write-Host "== 3/5 编译安装程序 =="
    New-AssemblyInfo (Join-Path $obj "Setup.AssemblyInfo.cs") "RemoteDesk Setup"
    $setup = Join-Path $OutputDirectory "RemoteDesk-Setup-$Version.exe"
    & $csc @commonArgs "/out:$setup" "/resource:$payloadZip,payload.zip" "/resource:$uninstaller,uninstaller.exe" `
        (Join-Path $obj "Setup.AssemblyInfo.cs") @sources
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $setup)) { throw "安装程序编译失败。" }

    Write-Host "== 4/5 便携包 =="
    if (-not $NoPortable) {
        Copy-Item -LiteralPath $payloadZip -Destination (Join-Path $OutputDirectory "RemoteDesk-$Version-portable.zip") -Force
    }

    Write-Host "== 5/5 更新清单 =="
    $hash = (Get-FileHash -LiteralPath $setup -Algorithm SHA256).Hash
    [ordered]@{
        version   = $Version
        installer = [IO.Path]::GetFileName($setup)
        sha256    = $hash
        notes     = "RemoteDesk $Version"
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $OutputDirectory "update.json") -Encoding UTF8

    Write-Host ""
    Write-Host "Setup     : $setup  ($([math]::Round((Get-Item -LiteralPath $setup).Length / 1MB, 1)) MB)"
    Write-Host "Uninstall : $uninstaller"
    Write-Host "SHA256    : $hash"
}
finally {
    $resolved = [IO.Path]::GetFullPath($packageRoot)
    $parent = [IO.Path]::GetFullPath((Join-Path $root "artifacts\package"))
    if ((Split-Path -Parent $resolved) -eq $parent -and (Split-Path -Leaf $resolved) -match '^build-[0-9a-f]{32}$' -and (Test-Path -LiteralPath $resolved)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force -ErrorAction SilentlyContinue
    }
}
