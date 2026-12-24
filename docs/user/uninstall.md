# Uninstalling Bevel

- [macOS](#macos)
- [Windows](#windows)
- [Linux](#linux)

## macOS

Bevel has a built-in uninstaller.

```bash
/Applications/Bevel.app/Contents/MacOS/Bevel --uninstall
```

This will, in order:

1. **Stop the running shell** (SIGTERM the launcher — never SIGKILL, which can
   strand the Dock). If it does not quit, nothing else is removed.
2. **Restore the macOS Dock** autohide value Bevel captured at launch.
3. **Remove Bevel from Login Items.**
4. **Deregister `bevel://` and folder-viewer** LaunchServices handlers
   (`lsregister -u`).
5. **Reset TCC permissions** for both Bevel and its helper
   (`tccutil reset All`).
6. **Delete config and runtime data:** `~/.config/bevel`, `~/.bevel`, and the
   runtime dirs and diagnostic logs in `$TMPDIR` (sockets, tokens, icon pool).
7. **Delete downloaded updates**, the updater's log, unpacked libraries in `~/.net`,
   and the preferences files that macOS keeps for Bevel and its helper.

The app bundle itself is **never deleted** — drag `/Applications/Bevel.app` to
the Trash afterwards. Crash logs stay in `~/Library/Logs/Bevel`; delete that
folder too if you do not need them.

### Options

| Flag | Effect |
|---|---|
| `--dry-run` | Print the full plan without changing anything. |
| `--keep-settings` | Skip deleting `~/.config/bevel` (keeps your settings for a future reinstall). |

Example dry run:

```bash
/Applications/Bevel.app/Contents/MacOS/Bevel --uninstall --dry-run
```

### Manual cleanup (if you used `--keep-settings`)

```bash
rm -rf ~/.config/bevel ~/.bevel
```

## Windows

1. Exit Bevel with **Start ▸ Shut Down ▸ Quit Bevel**. This also brings back the
   Windows taskbar if Bevel had hidden it.
2. Open Windows **Settings ▸ Apps ▸ Installed apps** and uninstall **Bevel
   Desktop**. This also removes Bevel's sign-in entries and its restore shortcut
   in the Start menu.
3. To remove your settings and logs too, delete `%USERPROFILE%\.config\bevel`
   and `%LOCALAPPDATA%\bevel`.

For the portable copy, run this in its folder, then delete the folder:

```powershell
.\Bevel.App.exe --uninstall
```

It quits Bevel, brings back the Windows taskbar, and removes the sign-in entries,
settings and logs. It takes the same [options](#options) as on macOS.

If the Windows taskbar is missing afterwards, start Bevel once more and exit it
as in step 1.

## Linux

1. Run Bevel with `--uninstall`: the AppImage, or `Bevel.App` in the folder of the
   tar.gz. This quits Bevel, stops it from starting at login, and removes your
   settings, logs and downloaded updates. It takes the same [options](#options) as on macOS.
2. Delete the AppImage, or the folder of the tar.gz.

---

## See also

- [User guide](guide.md)
- [Known issues](known-issues.md)
