# Restoring the Windows shell after set-as-shell (U5 escape hatch)

Bevel has no setting that makes it the Windows shell yet; only code can do it
(`IShellSession.RegisterAsShellAsync`). If that happened and you end up with no usable desktop, recover this way — **Ctrl+Alt+Del still works even when the shell is broken**:

1. Press **Ctrl+Alt+Del → Task Manager**.
2. **File ▸ Run new task**.
3. To clear the registration without regedit, run the line for your copy of Bevel:

   | Installed with | Command |
   |---|---|
   | Setup | `"%LOCALAPPDATA%\BevelDesktop\current\Bevel.App.exe" --restore-shell` |
   | MSI, for all users | `"%ProgramFiles%\ikari software\Bevel Desktop\current\Bevel.App.exe" --restore-shell` |
   | Portable zip | `"<your folder>\current\Bevel.App.exe" --restore-shell` |

   Installed copies also have a Start-menu shortcut, **Restore Windows Explorer shell**, that runs
   this. The verb is registry-only (no DI, no IPC, no Avalonia), so it works from the broken session.
   A message says what changed. If the Windows desktop is not running, it offers to start it.
4. To get a normal desktop immediately: run **`explorer.exe`**.
5. To fix it by hand instead, run **`regedit`** and **delete** the value:
   - Key: `HKEY_CURRENT_USER\Software\Microsoft\Windows NT\CurrentVersion\Winlogon`
   - Value: **`Shell`** — delete it (do *not* set it to `explorer.exe`).
   - Deleting it makes Winlogon fall back to the machine default (`HKLM\…\Winlogon\Shell` = `explorer.exe`).

Notes:
- Bevel only ever writes the **per-user** (`HKCU`) shell value, so another account on the box is never
  affected and can always fix yours.
- A machine policy `HKLM\…\Policies\System\Shell` overrides the per-user value; on a managed box the
  per-user set-as-shell may be ignored (by design).
- `UnregisterAsync()` performs the same safe restore (deletes the `HKCU` value) from within Bevel.
  The `--restore-shell` verb also removes the `Run` value, so Bevel does not relaunch at next login.
