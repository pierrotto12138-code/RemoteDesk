$repositories = [ordered]@{
    'crossdesk' = 'https://github.com/kunkundi/crossdesk.git'
    'crossdesk-server' = 'https://github.com/kunkundi/crossdesk-server.git'
    'sunshine' = 'https://github.com/SunshineStream/Sunshine.git'
    'moonlight-android' = 'https://github.com/moonlight-stream/moonlight-android.git'
    'osmium' = 'https://github.com/OsmiumRemote/Osmium.git'
}

$failures = @()
foreach ($name in $repositories.Keys) {
    $destination = Join-Path $PSScriptRoot $name
    if (Test-Path -LiteralPath (Join-Path $destination '.git')) {
        $commit = git -C $destination rev-parse --short HEAD
        if ($LASTEXITCODE -eq 0) {
            Write-Output "$name already exists at $commit"
            continue
        }
        $failures += $name
        continue
    }
    git -c credential.interactive=false clone --depth 1 --single-branch $repositories[$name] $destination
    if ($LASTEXITCODE -ne 0) {
        $failures += $name
    }
}

if ($failures.Count -ne 0) {
    throw "Unable to clone: $($failures -join ', ')"
}

