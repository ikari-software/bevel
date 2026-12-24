# Known Issues

An entry with a bead id is an open bug. The others are limits of this version.

## All systems

- **bevel-xpfl** — Two-row taskbar: tray icons can be taller than the available
  row height.

## macOS

- **bevel-yv2m** — macOS Zoom ignores the Bevel taskbar height (windows can
  slide underneath it).
- **bevel-qcd9** — The tray self-test does not re-verify live capture if Screen
  Recording is granted mid-session (restart Bevel to pick it up).
- **bevel-yduf** — The tray mirrors the correct items but sometimes fails to
  render their icons.
- An app window with the same place and the same title as another one cannot
  always be told apart. Close and Minimize then report an error and do nothing.

## Windows

- Bevel does not show the notification icons of other programs. They stay in
  the Windows taskbar, so hiding that taskbar hides them too.
- Bevel cannot be set as the Windows shell.
- `bevel://` links do not work. Use `bevelctl`.
- The installer is not signed, so SmartScreen warns about it.

## Linux (preview)

- The taskbar cannot show open windows or tray icons, so commands for windows
  have nothing to work on.
- Programs do not have their own icons, and pictures have no previews.
- Log Off, Lock, Restart and Shut down need systemd.
- `bevel://` links do not work. Use `bevelctl`.
- Only the AppImage updates itself.

## Internal / test-only

- **bevel-79r** — WindowSpawner close-enumeration test is flaky (test
  hardening, not user-visible).

---

Not a bug? Check the [user guide](guide.md) or file an issue on GitHub.
