AUDIO V - Xbox Game Bar widget
================================

A Game Bar widget with speaker and microphone volume (click an icon to mute), output and
input device selectors, and a per-app volume mixer.

REQUIREMENTS
  - Windows 10 version 2004 (build 19041) or newer, or Windows 11, 64-bit (x64)
  - Xbox Game Bar (built in to Windows; press Win+G to check it opens)

INSTALL
  1. Copy this whole folder to the other PC (keep the files together).
  2. Double-click Install.cmd. (Alternative: right-click Install.ps1 > "Run with PowerShell".)
     Extract the zip first; do not run it from inside the zip.
  3. Accept the administrator prompt (it may blink on the taskbar instead of popping up).
     A window then shows each step and stays open; it also saves Install.log next to the files.
  4. Press Win+G, open the Widget menu and choose "Audio V".

WHY ADMINISTRATOR, AND WHAT IT CHANGES
  The package is signed with a self-made certificate (AudioV.cer), not one from a public
  authority, so Windows will not install it until that certificate is trusted. Install.ps1
  adds AudioV.cer to this PC's "Trusted People" store, which lets Windows install packages
  signed by it. It changes nothing else. Only run it if you trust where this folder came from.

UNINSTALL
  Double-click Uninstall.cmd (or right-click Uninstall.ps1 > "Run with PowerShell"). It removes the widget and
  takes the certificate back out of Trusted People.

TROUBLESHOOTING
  - "Add-AppxPackage" fails about dependencies: keep the Dependencies folder next to the
    installer and run Install.ps1 again.
  - No administrator prompt or the window closes at once: right-click Install.cmd and choose
    "Run as administrator", or open a PowerShell window in this folder and run
        powershell -ExecutionPolicy Bypass -File .\Install.ps1
  - Windows says apps can only come from the Microsoft Store: open Settings > Apps >
    Advanced app settings and choose where apps can be installed from, then run it again.
  - Audio V is missing from the Widget menu: close Game Bar and press Win+G again.
  - The widget shows "Something went wrong": click Restart on it.

NOTES
  - The widget starts a small helper (AudioVHelper.exe) to read and change audio settings.
    It runs only while the widget is open.
  - The package expires with its certificate (October 2031). Install a newer build before then.
