# Builds a signed, installable Audio V package for other PCs.
#   .\package.ps1
# Output: dist\AudioV\ (copy this folder to the other PC and run Install.ps1) and dist\AudioV_<version>_x64.zip
#
# Needs signing\AudioV.pfx and signing\password.txt (created once; keep them private and do not ship them).
# The certificate subject must match the Publisher in Package.appxmanifest (CN=runni).
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

$msbuild = 'C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe'
$signtool = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin' -Recurse -Filter signtool.exe |
    Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName | Select-Object -Last 1
if (-not $signtool) { throw 'signtool.exe not found (install the Windows SDK).' }

$pfx = Join-Path $PSScriptRoot 'signing\AudioV.pfx'
$cer = Join-Path $PSScriptRoot 'signing\AudioV.cer'
$pwFile = Join-Path $PSScriptRoot 'signing\password.txt'
foreach ($f in $pfx, $cer, $pwFile) { if (-not (Test-Path $f)) { throw "Missing $f" } }
$password = (Get-Content $pwFile -Raw).Trim()

$version = ([xml](Get-Content 'Package.appxmanifest' -Raw)).Package.Identity.Version
Write-Host "Building Audio V $version (Release, x64)..."
& $msbuild XboxGameBarProject.csproj -restore -p:Configuration=Release -p:Platform=x64 -p:AppxBundle=Never `
    -p:UapAppxPackageBuildMode=SideloadOnly -v:minimal -nologo
if ($LASTEXITCODE -ne 0) { throw 'Release build failed.' }

$built = Join-Path $PSScriptRoot "AppPackages\XboxGameBarProject_${version}_x64_Test"
$msix = Join-Path $built "XboxGameBarProject_${version}_x64.msix"
if (-not (Test-Path $msix)) { throw "Package not found: $msix" }

$dist = Join-Path $PSScriptRoot 'dist\AudioV'
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
New-Item -ItemType Directory -Force (Join-Path $dist 'Dependencies') | Out-Null

$outMsix = Join-Path $dist "AudioV_${version}_x64.msix"
Copy-Item $msix $outMsix
Write-Host 'Signing...'
& $signtool.FullName sign /fd SHA256 /f $pfx /p $password $outMsix
if ($LASTEXITCODE -ne 0) { throw 'Signing failed.' }

Copy-Item $cer (Join-Path $dist 'AudioV.cer')
Copy-Item (Join-Path $built 'Dependencies\x64\*.appx') (Join-Path $dist 'Dependencies')
foreach ($f in 'Install.cmd', 'Install.ps1', 'Uninstall.cmd', 'Uninstall.ps1', 'README.txt') { Copy-Item (Join-Path $PSScriptRoot "installer\$f") $dist }

$zip = Join-Path $PSScriptRoot "dist\AudioV_${version}_x64.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path $dist -DestinationPath $zip
Write-Host "Done: $dist"
Write-Host "      $zip"
