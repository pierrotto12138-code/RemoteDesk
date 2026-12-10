param(
    [string]$OutputPath = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSCommandPath
if ([string]::IsNullOrWhiteSpace($OutputPath)) {
    $OutputPath = Join-Path $root "artifacts\engine\RemoteDeskEngine.exe"
}
$source = Join-Path $root "src\RemoteDeskEngine\RemoteDeskEngine.cs"
$csc = Join-Path $env:WINDIR "Microsoft.NET\Framework64\v4.0.30319\csc.exe"

if (-not (Test-Path -LiteralPath $source)) { throw "Engine source not found: $source" }
if (-not (Test-Path -LiteralPath $csc)) { throw "C# compiler not found: $csc" }

New-Item -ItemType Directory -Force -Path (Split-Path -Parent $OutputPath) | Out-Null
& $csc /nologo /target:exe /out:$OutputPath `
    /reference:System.ServiceProcess.dll `
    /reference:System.Web.Extensions.dll `
    /reference:System.Core.dll `
    $source

if ($LASTEXITCODE -ne 0) { throw "Engine build failed with exit code $LASTEXITCODE." }
Write-Host "Engine output: $OutputPath"

