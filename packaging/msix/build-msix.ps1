<#
  Builds the Microsoft Store package (MSIX) from a published Windows payload.

    pwsh packaging/msix/build-msix.ps1 -PayloadDir publish/win-x64 -Version 1.8.1 `
      -IdentityName <Package/Identity/Name> -Publisher <Package/Identity/Publisher> `
      -PublisherDisplayName <Package/Properties/PublisherDisplayName>

  The three identity values come from Partner Center > the app > Product identity.
  The payload must be the CI one (ffmpeg included), like the Setup.exe. The output is
  unsigned on purpose: the Store signs it after certification.
#>
param(
  [Parameter(Mandatory)] [string] $PayloadDir,
  [Parameter(Mandatory)] [string] $Version,
  [Parameter(Mandatory)] [string] $IdentityName,
  [Parameter(Mandatory)] [string] $Publisher,
  [Parameter(Mandatory)] [string] $PublisherDisplayName,
  [string] $OutFile = "packaged/Noctis-windows-x64.msix"
)
$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must be major.minor.patch, got '$Version'" }
if (-not (Test-Path (Join-Path $PayloadDir 'Noctis.exe'))) { throw "Noctis.exe not found in '$PayloadDir'" }
if (-not (Test-Path (Join-Path $PayloadDir 'ffmpeg.exe'))) { throw "ffmpeg.exe not found in '$PayloadDir': use the CI payload, not a local publish" }

$makeappx = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\makeappx.exe" -ErrorAction SilentlyContinue |
  Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1
if (-not $makeappx) { throw "makeappx.exe not found: install the Windows SDK" }

$stage = Join-Path ([IO.Path]::GetTempPath()) ("noctis-msix-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force $stage | Out-Null
try {
  Copy-Item (Join-Path $PayloadDir '*') $stage -Recurse -Force
  Get-ChildItem $stage -Recurse -Filter *.pdb | Remove-Item -Force
  Copy-Item (Join-Path $PSScriptRoot 'Assets') (Join-Path $stage 'Assets') -Recurse -Force

  # The Store requires a four-part version whose last part is 0.
  $esc = { param($v) [Security.SecurityElement]::Escape($v) }
  $manifest = (Get-Content (Join-Path $PSScriptRoot 'AppxManifest.xml') -Raw).
    Replace('{{IdentityName}}', (& $esc $IdentityName)).
    Replace('{{Publisher}}', (& $esc $Publisher)).
    Replace('{{PublisherDisplayName}}', (& $esc $PublisherDisplayName)).
    Replace('{{Version}}', "$Version.0")
  [IO.File]::WriteAllText((Join-Path $stage 'AppxManifest.xml'), $manifest, [Text.UTF8Encoding]::new($false))

  $out = [IO.Path]::GetFullPath($OutFile)
  New-Item -ItemType Directory -Force (Split-Path $out) | Out-Null
  & $makeappx.FullName pack /d $stage /p $out /o | Select-Object -Last 3
  if ($LASTEXITCODE -ne 0) { throw "makeappx failed with $LASTEXITCODE" }
  Write-Host "Built $out"
}
finally {
  Remove-Item $stage -Recurse -Force -ErrorAction SilentlyContinue
}
