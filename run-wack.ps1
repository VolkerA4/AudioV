# Runs the Windows App Certification Kit on the Release package in dist\ (build it first with package.ps1).
# Must run as administrator. The kit installs the package to test it, so this script first removes the
# Debug registration (run build-and-deploy.ps1 afterwards to get it back) and trusts signing\AudioV.cer.
# The report is written to wack\report.xml.

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$appcert = 'C:\Program Files (x86)\Windows Kits\10\App Certification Kit\appcert.exe'
$msix = Join-Path $root 'dist\AudioV\AudioV_1.0.0.0_x64.msix'
$cert = Join-Path $root 'signing\AudioV.cer'
$outDir = Join-Path $root 'wack'
$report = Join-Path $outDir 'report.xml'

try {
    foreach ($f in $appcert, $msix, $cert) { if (-not (Test-Path $f)) { throw "Missing $f" } }
    New-Item -ItemType Directory -Force $outDir | Out-Null
    if (Test-Path $report) { Remove-Item $report }

    Write-Host 'Removing the Debug registration of Audio V...'
    Get-AppxPackage XboxGameBarProject.AudioV | Remove-AppxPackage

    Write-Host 'Trusting the Audio V signing certificate...'
    Import-Certificate -FilePath $cert -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null

    Write-Host 'Running the certification tests (this takes a few minutes)...'
    & $appcert reset | Out-Null
    & $appcert test -appxpackagepath $msix -reportoutputpath $report
    Write-Host ''
    Write-Host "Finished. Report: $report"
}
catch {
    Write-Host "FAILED: $($_.Exception.Message)" -ForegroundColor Red
}
Read-Host 'Press Enter to close'
