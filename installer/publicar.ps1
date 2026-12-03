# Genera el instalador de Tostatronic PCB CNC y el XML de actualizacion; con -Publicar los sube a GitHub Releases.
#   .\installer\publicar.ps1                 -> solo genera artifacts\TostatronicCNC-Setup.exe y tostatronic-cnc.xml
#   .\installer\publicar.ps1 -Publicar       -> ademas crea el release vX.Y.Z en GitHub (requiere gh con sesion)
#   .\installer\publicar.ps1 -Publicar -Notas "Que cambio en esta version"
# La version sale de <Version> en src\Tostatronic.Cnc.App\Tostatronic.Cnc.App.csproj. Guia: docs\instalador.md
param([switch]$Publicar, [string]$Notas = "")
$ErrorActionPreference = "Stop"

$repo = Split-Path -Parent $PSScriptRoot
$csproj = Join-Path $repo "src\Tostatronic.Cnc.App\Tostatronic.Cnc.App.csproj"
$slug = "jorgeAlvaradoBeep/CNC-Software-By-Tostatronic"
$art = Join-Path $repo "artifacts"
$pub = Join-Path $art "publish"

$m = [regex]::Match((Get-Content $csproj -Raw), "<Version>(\d+\.\d+\.\d+)</Version>")
if (-not $m.Success) { throw "No encontre <Version>x.y.z</Version> en el csproj." }
$version = $m.Groups[1].Value
$tag = "v$version"
Write-Host "Version $version"

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw "Falta Inno Setup 6:  winget install JRSoftware.InnoSetup" }

if (Test-Path $pub) { Remove-Item -Recurse -Force $pub }
# Autocontenido: quien lo instala no necesita tener .NET.
dotnet publish $csproj -c Release -r win-x64 --self-contained true -o $pub -nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Fallo dotnet publish." }

& $iscc /Qp "/DAppVersion=$version" "/DPublishDir=$pub" "/DRepoDir=$repo" "/DOutDir=$art" (Join-Path $PSScriptRoot "TostatronicCNC.iss")
if ($LASTEXITCODE -ne 0) { throw "Fallo Inno Setup." }

$setup = Join-Path $art "TostatronicCNC-Setup.exe"
$hash = (Get-FileHash $setup -Algorithm SHA256).Hash
$xml = Join-Path $art "tostatronic-cnc.xml"
$content = @"
<?xml version="1.0" encoding="UTF-8"?>
<item>
  <version>$version.0</version>
  <url>https://github.com/$slug/releases/download/$tag/TostatronicCNC-Setup.exe</url>
  <changelog>https://github.com/$slug/releases/tag/$tag</changelog>
  <mandatory>false</mandatory>
  <args>/SILENT /SUPPRESSMSGBOXES</args>
  <checksum algorithm="SHA256">$hash</checksum>
</item>
"@
[System.IO.File]::WriteAllText($xml, $content, (New-Object System.Text.UTF8Encoding $false))
Write-Host ("Instalador: {0} ({1:N1} MB)" -f $setup, ((Get-Item $setup).Length / 1MB))
Write-Host "SHA-256:    $hash"

if ($Publicar) {
    if (-not $Notas) { $Notas = "Tostatronic PCB CNC $version. Descarga TostatronicCNC-Setup.exe e instalalo; las siguientes versiones llegan solas al abrir el programa." }
    gh release create $tag $setup $xml --repo $slug --title "Tostatronic PCB CNC $version" --notes $Notas --latest
    if ($LASTEXITCODE -ne 0) { throw "Fallo gh release create." }
    Write-Host "Publicado: https://github.com/$slug/releases/tag/$tag"
} else {
    Write-Host "No se publico nada. Para subirlo a GitHub Releases: .\installer\publicar.ps1 -Publicar"
}
