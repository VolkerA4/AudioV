# Audio V — development log

A custom Xbox Game Bar widget (UWP, C# + XAML, Game Bar SDK 7.3) that controls speaker and
microphone volume, the default input/output devices, and per-app volume.

## Architecture

- **Widget (UWP):** `AudioWidget.xaml/.cs`, `MixerRow.xaml/.cs`, `Styles.xaml`, `Converters.cs`.
  Registered with Game Bar through the `microsoft.gameBarUIExtension` app extension in
  `Package.appxmanifest` (`Type="Standard"`, 316 x 560 default size).
- **Helper (full trust, net48):** `AudioVHelper/`. UWP apps can't use the Core Audio COM APIs, so the
  widget launches this helper with `FullTrustProcessLauncher`. The helper connects back over the
  in-process AppService `AudioVService` and answers requests (`get`, `setVolume`, `setMute`,
  `listDevices`, `setDefault`, `listSessions`, `setSession`, `muteSession`, `getIcon`).
- **Bridge:** `AudioBridge.cs` owns the AppService connection, launches the helper on demand and
  heals itself when the helper dies or hangs.

## Building

- `build-and-deploy.ps1`: Debug x64 build, registers `bin\x64\Debug\AppX` for testing. After a
  redeploy, Game Bar shows "Something went wrong with this widget"; click Restart.
- `package.ps1`: Release (.NET Native) build, signed with `signing\AudioV.pfx`, output to `dist\`.
  The `.pfx` and `password.txt` are not in the repo; without them, packaging fails.
- `installer\`: scripts shipped in the zip for installing on another PC (trusts `AudioV.cer`, then
  installs the `.msix`).

## History

### Starter widget
- Created the UWP project and Game Bar widget registration. Fixed manifest `Type` and the register
  path so the widget showed up in the Game Bar widget menu.

### Volume controls
- Speaker and mic rows: icon, 0–100 value, slider. Clicking an icon toggles mute; muted shows a
  muted glyph and greys the slider.
- Sliders restyled to match the built-in Game Bar Audio widget: thumb hidden until hover (also on a
  muted slider), fill reaches the end at 100, rounded ends.
- Clicking a muted slider unmutes and jumps to the clicked value.
- Polling every 500 ms keeps the widget in sync with changes made elsewhere.

### Devices and mixer
- Output then Input device selectors (set the Windows default device for all roles).
- Per-app volume mixer: sessions grouped per program, app icons with a mute badge, System Sounds.
- Up/down arrows to pin apps to the top or bottom; the order is saved in local settings.

### Styling
- Colors sampled from the built-in Audio widget (background `#25282C`, hover `#3A3E45`, track
  `#484B4E`, text at 90% white).
- Rounded hover highlights, custom device popup (rounded, widget background, grey highlight, blue
  selection bar), custom thin scroll bar that widens on hover.
- Width 316 px to match the Performance widget; white speaker icon for the app.

### Packaging
- Self-signed certificate, signed Release package and installer scripts in `dist\` (installing on a
  second PC is still being debugged).

### CPU use
- Polling pauses when the widget isn't visible (Game Bar closed and widget not pinned), using
  `XboxGameBarWidget.Visible`/`VisibleChanged`. 0% CPU while hidden.

### Helper self-recovery (2026-12-12)
- Fixed the occasional "Helper: Failure" that left the widget dead. The bridge discards a dead or
  hung connection (4 s request timeout), relaunches the helper and retries once; a click on a failed
  widget forces a fresh helper. The helper kills older copies of itself and retries its connection.
- Verified: killed helper recovers in ~1 s, frozen helper replaced in ~4.6 s.

### Polish (2026-12-12)
- Mixer app icons no longer turn grey after switching output devices (icons are re-fetched for
  re-created rows, and the helper no longer caches a missing icon).
- Device popup: blue selection bar moved to the right; selector border hidden while the popup is
  open; popup shifted 1 physical px left (`Margin="-0.3,..."`) and row text padding adjusted so the
  text lines up with the selector. Note: the popup is clipped to its own window and the ComboBox
  sets its width, so `Width`/`MinWidth`, `Popup.HorizontalOffset` and large negative margins have no
  visible effect.

### Lighter polling (2026-12-12)
- Each poll is now one `snapshot` request to the helper (speakers, mic, app list, and both device
  lists every 4th poll) instead of three to five separate requests. Each part carries its own
  ok/error, so one failing part doesn't blank the others.
- Missing app icons are no longer requested on every poll: System Sounds and apps without a known
  program path are skipped, and other apps get at most 3 attempts.
- Helper endpoint errors are returned per call instead of through a shared `LastError` field, which
  could mix up errors between overlapping requests.

### Change notifications instead of polling (2026-12-12)
- New `AudioVHelper/AudioWatcher.cs` subscribes to Windows audio notifications: default speaker and
  mic volume/mute, device added/removed/default changed, new audio sessions, and per-session
  volume/mute/state. On any change the helper sends the widget a `changed` ping (coalesced over
  30 ms, flagged when devices changed) and the widget refreshes with one snapshot.
- Changes the helper makes itself are tagged with `CoreAudio.OwnChange` and ignored, so dragging a
  slider doesn't trigger refreshes.
- Polling is now a 5 s safety net. Pings are ignored while the widget is hidden.
- Measured with Game Bar open: external mic change, volume key and a new app's sound all showed in
  the widget within 0.4-0.7 s; idle CPU for widget + helper dropped from 0.27 to 0.06 CPU-seconds
  per 20 s.

## Open items

- Installing on a second PC (needs testing with the new `Install.cmd`).
- Not yet tested with notifications: another app changing a per-app volume, unplugging a device,
  changing the default device from Windows settings.
- Review suggestions not yet done: the shared "seen apps" set in `AudioSessions`; prune the saved
  mixer order; skip the extra request when toggling mute.
