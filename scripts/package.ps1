$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$name = 'com.rkfsociety.deckpulse.sdPlugin'
$manifest = Get-Content -LiteralPath (Join-Path $root "$name/manifest.json") -Raw -Encoding utf8 | ConvertFrom-Json
$version = $manifest.Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version' }
$publish = Join-Path $root 'publish'
& dotnet restore (Join-Path $root 'DeckPulse.csproj') --configfile (Join-Path $root 'NuGet.Config') -p:NuGetAudit=false --nologo
if ($LASTEXITCODE -ne 0) { throw 'Restore failed' }
& dotnet publish (Join-Path $root 'DeckPulse.csproj') -c Release --no-restore --self-contained false -p:Version=$version -o $publish --nologo
if ($LASTEXITCODE -ne 0) { throw 'Publish failed' }
$preview = Join-Path $root 'preview'
$p = Start-Process -FilePath (Join-Path $publish 'DeckPulse.exe') -ArgumentList @('--self-test', ('"' + $preview + '"')) -Wait -PassThru -WindowStyle Hidden
if ($p.ExitCode -ne 0) { throw "Self-test failed: $($p.ExitCode)" }
$artifacts = Join-Path $root 'artifacts'
New-Item -ItemType Directory -Path $artifacts -Force | Out-Null
$staging = Join-Path $artifacts ([guid]::NewGuid().ToString())
$plugin = Join-Path $staging $name
New-Item -ItemType Directory -Path (Join-Path $plugin 'plugin') -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $root "$name/manifest.json") -Destination $plugin
Copy-Item -LiteralPath (Join-Path $root "$name/images") -Destination $plugin -Recurse
# Начальные изображения совпадают с серым состоянием живых карточек; бинарники генерируются самопроверкой.
foreach($img in @('codex-limit-default.png','limits-codex-default.png','limits-gemini-default.png','limits-claude-default.png')) {
    Copy-Item -LiteralPath (Join-Path $preview $img) -Destination (Join-Path $plugin 'images')
}
foreach($file in @('DeckPulse.exe','DeckPulse.dll','DeckPulse.deps.json','DeckPulse.runtimeconfig.json')) { Copy-Item -LiteralPath (Join-Path $publish $file) -Destination (Join-Path $plugin 'plugin') }
$zip = Join-Path $artifacts "$name.zip"
Compress-Archive -LiteralPath $plugin -DestinationPath $zip -Force
$asset = Join-Path $artifacts $name
Move-Item -LiteralPath $zip -Destination $asset -Force
$hash = (Get-FileHash -LiteralPath $asset -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$asset.sha256" -Value "$hash  $name" -Encoding ascii
Write-Output "Built $version : $asset"
