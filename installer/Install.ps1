# Installs the Audio V Xbox Game Bar widget on this PC.
# Easiest: double-click Install.cmd. Or right-click this file and choose "Run with PowerShell".
# It needs administrator permission, because Windows only installs a package signed by a
# certificate this PC trusts. Everything it does is also written to Install.log next to this file.
param([switch]$DryRun)   # -DryRun: show what would happen, change nothing (for testing)
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $PSCommandPath
$log = Join-Path $here 'Install.log'
try { Start-Transcript -Path $log -Force | Out-Null } catch { }

function Pause-ForUser { try { Read-Host 'Press Enter to close' | Out-Null } catch { Start-Sleep 30 } }

try {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $isAdmin = ([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    $os = [Environment]::OSVersion.Version
    Write-Host "Audio V installer"
    Write-Host "  Running as: $($identity.Name)   Administrator: $isAdmin   Windows build: $($os.Build)   64-bit OS: $([Environment]::Is64BitOperatingSystem)"

    if (-not $isAdmin -and -not $DryRun) {
        Write-Host 'Not running as administrator, asking Windows for permission (look for a prompt or a blinking taskbar icon)...'
        try {
            Start-Process powershell -Verb RunAs -ArgumentList "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`""
            Write-Host 'An elevated window was opened. Continue there.'
        } catch {
            throw "Could not get administrator permission: $($_.Exception.Message)`nTry right-clicking Install.cmd and choosing 'Run as administrator'."
        }
        Pause-ForUser
        try { Stop-Transcript | Out-Null } catch { }
        exit
    }

    # Files that came from a download/zip can be marked as blocked; clear that.
    Get-ChildItem $here -Recurse -File | ForEach-Object { try { Unblock-File $_.FullName } catch { } }

    $package = Get-ChildItem $here -Filter 'AudioV_*.msix' | Select-Object -First 1
    $cert = Join-Path $here 'AudioV.cer'
    if (-not $package -or -not (Test-Path $cert)) {
        throw "AudioV_*.msix or AudioV.cer is missing from $here. Extract the whole zip first (do not run the script from inside the zip)."
    }
    Write-Host "  Package: $($package.Name)"

    # Likely blockers, reported before trying so the message is clear.
    if ($os.Build -lt 19041) { Write-Host "WARNING: this package needs Windows 10 version 2004 (build 19041) or newer; this PC is build $($os.Build)." -ForegroundColor Yellow }
    $policy = Get-ItemProperty 'HKLM:\SOFTWARE\Policies\Microsoft\Windows\Appx' -ErrorAction SilentlyContinue
    if ($policy -and $policy.AllowAllTrustedApps -eq 0) { Write-Host 'WARNING: a policy on this PC blocks installing apps outside the Microsoft Store (AllowAllTrustedApps = 0).' -ForegroundColor Yellow }
    $netfx = (Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -ErrorAction SilentlyContinue).Release
    if (-not $netfx -or $netfx -lt 528040) { Write-Host '  NOTE: .NET Framework 4.8 was not detected; the widget helper needs it. Install it from Windows Update.' -ForegroundColor Yellow }

    Write-Host 'Step 1/3: trusting the Audio V signing certificate on this PC...'
    if (-not $DryRun) { Import-Certificate -FilePath $cert -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null }

    Write-Host 'Step 2/3: collecting runtime dependencies...'
    # Only pass dependencies this PC doesn't already have. Updating a runtime that is already installed
    # means closing every app using it, and some of those (Gaming Services) restart themselves at once.
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    function Read-Identity($path) {
        $zip = [IO.Compression.ZipFile]::OpenRead($path)
        try {
            $reader = New-Object IO.StreamReader($zip.GetEntry('AppxManifest.xml').Open())
            ([xml]$reader.ReadToEnd()).Package.Identity
        } finally { $zip.Dispose() }
    }
    $dependencies = @()
    foreach ($file in Get-ChildItem (Join-Path $here 'Dependencies') -Filter '*.appx' -ErrorAction SilentlyContinue) {
        $id = Read-Identity $file.FullName
        $have = Get-AppxPackage -Name $id.Name -PackageTypeFilter Framework -ErrorAction SilentlyContinue |
            Where-Object { "$($_.Architecture)" -eq $id.ProcessorArchitecture -and [version]$_.Version -ge [version]$id.Version }
        if ($have) { Write-Host "  $($id.Name): already installed ($(@($have)[0].Version))" }
        else { Write-Host "  $($id.Name): will install $($id.Version)"; $dependencies += $file.FullName }
    }

    Write-Host 'Step 3/3: installing Audio V...'
    if (-not $DryRun) {
        $arguments = @{ Path = $package.FullName }
        if ($dependencies.Count -gt 0) { $arguments.DependencyPath = $dependencies }
        try { Add-AppxPackage @arguments }
        catch {
            # 0x80073D02: something using a runtime being updated is still running. Let Windows close it
            # for the moment of the install; it restarts by itself afterwards.
            if ($_.Exception.HResult -ne -2147009790 -and "$($_.Exception.Message)" -notmatch '80073D02') { throw }
            Write-Host '  Some running apps (for example Gaming Services) use a runtime being updated.' -ForegroundColor Yellow
            Write-Host '  Retrying and letting Windows close them briefly...' -ForegroundColor Yellow
            Add-AppxPackage @arguments -ForceApplicationShutdown
        }

        $installed = Get-AppxPackage -Name 'XboxGameBarProject.AudioV'
        if (-not $installed) { throw 'The install command finished, but Windows does not list Audio V as installed.' }
        Write-Host "  Installed: $($installed.PackageFullName)   Status: $($installed.Status)"
    }

    Write-Host ''
    Write-Host 'Done. Close Game Bar if it is open, press Win+G, open the Widget menu and choose "Audio V".' -ForegroundColor Green
    Write-Host '(If it is not in the list yet, sign out and back in, then try again.)'
} catch {
    Write-Host ''
    Write-Host "Installation failed: $($_.Exception.Message)" -ForegroundColor Red
    Write-Host "Details were saved to: $log"
    Write-Host 'See README.txt for troubleshooting, and send me this window or Install.log.'
}
try { Stop-Transcript | Out-Null } catch { }
Pause-ForUser
