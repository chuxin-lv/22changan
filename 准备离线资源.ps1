param([string]$AssetsSource)
$ErrorActionPreference = 'Stop'
$packageDir = Join-Path $PSScriptRoot 'Assets\Packages'
$manifest = Get-Content -LiteralPath (Join-Path $packageDir 'manifest.json') -Encoding utf8 -Raw | ConvertFrom-Json
$package = @($manifest.packages)
if ($package.Count -ne 1 -or $package[0].version -ne '0.2.32-hud-release') {
    throw 'Expected the audited offline package manifest.'
}
$entry = $package[0]
if ([IO.Path]::GetFileName($entry.filename) -ne $entry.filename) { throw 'Invalid package filename.' }
$target = Join-Path $packageDir $entry.filename
if (Test-Path -LiteralPath $target) {
    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $entry.sha256) {
        throw 'Offline APK SHA-256 mismatch. Inspect the existing APK before retrying.'
    }
    return
}
$temporary = Join-Path $packageDir ([guid]::NewGuid().ToString('N') + '.tmp')
try {
    if ($AssetsSource) {
        Copy-Item -LiteralPath (Join-Path $AssetsSource ('Packages\' + $entry.filename)) -Destination $temporary
    } else {
        $url = 'https://gitee.com/jiuyueji/diplay_changan/releases/download/v0.2.32/dica-release.apk'
        & curl.exe --fail --location --proto '=https' --proto-redir '=https' --max-time 90 --retry 1 --output $temporary $url
        if ($LASTEXITCODE -ne 0) { throw 'Could not download the offline APK from the official release.' }
    }
    if ((Get-FileHash -LiteralPath $temporary -Algorithm SHA256).Hash -ne $entry.sha256 -or
        (Get-Item -LiteralPath $temporary).Length -ne $entry.size) {
        throw 'Offline APK checksum or size mismatch.'
    }
    Move-Item -LiteralPath $temporary -Destination $target
} finally {
    if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary }
}
