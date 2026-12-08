[CmdletBinding()]
param([switch]$NoInstaller)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$project = Join-Path $repo 'src\Tostatronic.Cnc.App\Tostatronic.Cnc.App.csproj'
$tests = Join-Path $repo 'tests\Tostatronic.Cnc.Tests\Tostatronic.Cnc.Tests.csproj'
[xml]$projectXml = Get-Content -LiteralPath $project -Raw
$version = ($projectXml.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a three-part App Version.' }
$stamp = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8)
$out = Join-Path $repo "artifacts\localisation-preview\$stamp"
$pub = Join-Path $out 'publish'
New-Item -ItemType Directory -Path $out | Out-Null

# Tests must pass before producing any distributable.
& dotnet test $tests -c Release --logger 'console;verbosity=normal'
if ($LASTEXITCODE -ne 0) { throw "Tests failed ($LASTEXITCODE)." }
& dotnet publish $project -c Release -r win-x64 --self-contained true -o $pub
if ($LASTEXITCODE -ne 0) { throw "Publish failed ($LASTEXITCODE)." }
Copy-Item -LiteralPath (Join-Path $repo 'LICENSE') -Destination (Join-Path $pub 'LICENSE.txt')
$examples = Join-Path $pub 'Ejemplos'
New-Item -ItemType Directory -Path $examples | Out-Null
Copy-Item -LiteralPath (Join-Path $repo 'examples gcode') -Destination (Join-Path $examples 'G-code') -Recurse
Copy-Item -LiteralPath (Join-Path $repo 'examples gerber') -Destination (Join-Path $examples 'Gerber') -Recurse
$zip = Join-Path $out 'TostatronicCNC-Localisation-Preview-win-x64.zip'
Compress-Archive -Path (Join-Path $pub '*') -DestinationPath $zip

if (-not $NoInstaller) {
    $command = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    $iscc = if ($command) { $command.Source } else { $null }
    if (-not $iscc) {
        $candidates = @(
            (Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe')
            (Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6\ISCC.exe')
            (Join-Path $env:ProgramFiles 'Inno Setup 6\ISCC.exe')
        )
        $iscc = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
    if (-not $iscc) { throw 'Install Inno Setup 6 or re-run with -NoInstaller.' }
    & $iscc "/DAppVersion=$version" "/DPublishDir=$pub" "/DRepoDir=$repo" "/DOutDir=$out" (Join-Path $PSScriptRoot 'LocalisationPreview.iss')
    if ($LASTEXITCODE -ne 0) { throw "Installer build failed ($LASTEXITCODE)." }
}
Get-ChildItem -LiteralPath $out -File | Where-Object { $_.Extension -in '.zip', '.exe' } |
    ForEach-Object { '{0}  {1}' -f (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant(), $_.Name } |
    Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS.txt') -Encoding ascii
Write-Host "Preview outputs: $out"
