# Audio V

An Xbox Game Bar widget for Windows audio. It puts speaker and microphone volume, device
switching and a per-app volume mixer in one place, styled to match Game Bar's built-in Audio
widget.

<img src="docs/screenshot.png" alt="Audio V widget in Xbox Game Bar" width="280">

## Features

- **Speaker and microphone volume.** Click an icon to mute; a muted slider greys out. Clicking a
  muted slider unmutes and jumps to that volume.
- **Output and input device selectors** that change the Windows default device.
- **Per-app volume mixer** with app icons and a mute badge per app. Apps that play several
  streams, such as browser tabs, appear as one entry.
- **Pin apps to the top or bottom** of the mixer with the up/down arrows. The order is saved.
- **Instant updates.** Changes made anywhere in Windows (volume keys, the Windows mixer, a new
  app playing sound, a device plugged in) show up right away.
- **Idle when hidden.** It does no work while Game Bar is closed, unless the widget is pinned on
  screen.

## Requirements

- Windows 10 version 2004 (build 19041) or newer, or Windows 11, 64-bit
- Xbox Game Bar (built in to Windows; press <kbd>Win</kbd>+<kbd>G</kbd>)

## Install

Audio V isn't in the Microsoft Store. It's installed from a package signed with a self-made
certificate:

1. Build the package (see [Packaging](#packaging)), or get a built `AudioV_<version>_x64.zip`.
2. Extract the zip and double-click `Install.cmd`. Accept the administrator prompt.
   The installer adds `AudioV.cer` to the PC's Trusted People certificate store so Windows
   accepts the package, then installs it.
3. Press <kbd>Win</kbd>+<kbd>G</kbd>, open the Widget menu and choose **Audio V**.

`Uninstall.cmd` removes the widget and the certificate. The `installer/README.txt` shipped in the
zip has troubleshooting steps.

## Building from source

You need:

- Visual Studio with the **Universal Windows Platform development** workload
- The Windows SDK (10.0.26100)
- The .NET SDK (to build the helper, which targets .NET Framework 4.8)

Build and register a Debug copy for testing:

```powershell
.\build-and-deploy.ps1
```

The scripts use the Visual Studio 18 Community paths; edit the `$msbuild` and `$deploy` paths at
the top if your install is elsewhere. After redeploying, Game Bar shows "Something went wrong with
this widget"; click **Restart** on it.

### Packaging

```powershell
.\package.ps1
```

This makes a Release (.NET Native) build, signs it, and writes `dist\AudioV\` and
`dist\AudioV_<version>_x64.zip`. It needs `signing\AudioV.pfx`, `signing\password.txt` and
`signing\AudioV.cer`. The private key and password are not in this repository. To sign your own
build, create a self-signed code-signing certificate whose subject matches the `Publisher` in
`Package.appxmanifest`, and put those three files in `signing\`.

`run-wack.ps1` runs the Windows App Certification Kit on the package (as administrator). The
current build passes, with only a DPI-awareness warning.

## How it works

UWP apps can't use the Windows Core Audio APIs, so Audio V has two parts:

- **The widget** (`AudioWidget.xaml`, `MixerRow.xaml`, `Styles.xaml`), a UWP app registered with
  Game Bar through the `microsoft.gameBarUIExtension` extension in `Package.appxmanifest`.
- **A helper** (`AudioVHelper/`), a small .NET Framework program the widget starts through the
  `runFullTrust` capability. It runs as the current user (no administrator rights) and does the
  actual audio work over Core Audio COM interop.

They talk over an in-process App Service (`AudioBridge.cs`). The widget asks for a snapshot of
volumes, apps and devices; the helper subscribes to Windows audio notifications
(`AudioWatcher.cs`) and pings the widget when anything changes, with a slow poll as a safety net.
If the helper dies or hangs, the bridge starts a fresh one and retries.

Switching the default device uses `IPolicyConfig`, an undocumented but long-stable Windows
interface that other audio tools also use.

## Project history

[DEVLOG.md](DEVLOG.md) records how the widget was built, design decisions, and open items.
