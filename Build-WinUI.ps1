param(
    [string]$OutputDirectory = "",
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSCommandPath
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $root "artifacts\winui"
}
$project = Join-Path $root "src\RemoteDesk.WinUI\RemoteDesk.WinUI.csproj"
$nugetConfig = Join-Path $root "src\RemoteDesk.WinUI\NuGet.Config"
$packages = Join-Path $root ".tools\nuget-packages"
$localDotnet = Join-Path $root ".tools\dotnet\dotnet.exe"
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { "dotnet.exe" }

$env:NUGET_PACKAGES = $packages
$nativeBuild = Join-Path $root "artifacts\controller-build"
& cmake -S (Join-Path $root "src\RemoteDesk.Controller") -B $nativeBuild -G "Visual Studio 17 2022" -A x64
if ($LASTEXITCODE -ne 0) { throw "Controller configuration failed." }
& cmake --build $nativeBuild --config Release --parallel 4
if ($LASTEXITCODE -ne 0) { throw "Controller build failed." }
$assets = Join-Path $root "src\RemoteDesk.WinUI\obj\project.assets.json"
if (-not (Test-Path -LiteralPath $assets)) {
    & $dotnet restore $project --configfile $nugetConfig --packages $packages
    if ($LASTEXITCODE -ne 0) { throw "Restore failed with exit code $LASTEXITCODE." }
}

$buildArgs = @("build", $project, "-c", "Release", "-p:Platform=x64", "--no-restore")
if (-not [string]::IsNullOrWhiteSpace($Version)) { $buildArgs += "-p:Version=$Version" }
& $dotnet @buildArgs
if ($LASTEXITCODE -ne 0) { throw "WinUI build failed with exit code $LASTEXITCODE." }

$source = Join-Path $root "src\RemoteDesk.WinUI\bin\x64\Release\net9.0-windows10.0.26100.0\win-x64"
if (-not (Test-Path -LiteralPath $source)) { throw "WinUI output not found: $source" }
New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
Copy-Item (Join-Path $source "*") $OutputDirectory -Recurse -Force
Write-Host "WinUI output: $OutputDirectory"
