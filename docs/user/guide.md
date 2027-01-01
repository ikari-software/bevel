# Bevel Desktop — User Guide

Bevel Desktop is a cross-platform desktop shell replacement: a themable taskbar
(window list, Start menu, system tray, clock) and an integrated classic-style
file manager. It runs on macOS 15 or later (Apple Silicon) and Windows (x64).
The Linux (x64) build is a preview: it has the file manager and the Start menu,
but the taskbar cannot show open windows or tray icons yet.

---

## 1. Install

### macOS

Download the latest DMG from [bevel.run](https://bevel.run/) (or the GitHub
Releases page), open it, and drag **Bevel.app** into your **Applications** folder.

> Bevel is code-signed and notarized. If macOS warns about an unidentified
> developer, right-click the app and choose **Open**.

### Windows

Download one of these from [bevel.run](https://bevel.run/#download):

- **Setup** installs Bevel for you alone, in `%LOCALAPPDATA%\BevelDesktop`.
- **MSI** can install it for all users.
- **Portable** is a zip. Unpack it and start `Bevel.App.exe`.

The files are not signed yet, so Windows SmartScreen may warn. If you got the
file from the address above, choose **More info ▸ Run anyway**.

### Linux

Download the AppImage, make it executable (`chmod +x`) and run it. The tar.gz
holds the same programs, but it does not update itself.

## 2. First run and permissions

On Windows and Linux, Bevel needs no permissions. On Windows, Bevel's taskbar
appears beside the Windows taskbar, which stays until you hide it in
**Properties ▸ Behavior**.

On macOS, launch Bevel from Applications. On first run, Bevel asks for several macOS
permissions. **Bevel and its helper are separate TCC entries** — you may need to
grant each one individually in **System Settings ▸ Privacy & Security**:

| Permission | Why Bevel needs it |
|---|---|
| **Accessibility** | Window enumeration, focus, minimize/restore |
| **Screen Recording** | Tray icon capture for mirrored menu-bar items |
| **Apple Events** | Scripting other apps (Start menu verbs, automation) |
| **Input Monitoring** | Synthetic input for window verbs |
| **Full Disk Access** | Reading files outside the sandbox for the Filer |

Grant what you are comfortable with. The taskbar works with Accessibility alone;
tray mirroring needs Screen Recording.

## 3. The taskbar

Right-click an empty part of the taskbar and choose **Properties**. Changes
appear as you make them. **OK** keeps them. **Apply** keeps the changes so far.
**Cancel** undoes your later edits where the values still match your preview.

### Find and arrange windows

- Click a window to switch to it. Right-click for its window and app commands.
  In **Buttons**, choose individual buttons, groups, or **When the bar is full**.
  The last option takes account of the available space, rows and label size.
- Open a group or the **…** overflow button. Search by title, use the arrows
  and press Enter. You can close a single window from its row. Titles remain
  usable when the host cannot supply a preview.
- With Start open, type to search programs, open windows and supported tabs.
  For windows alone, right-click the taskbar and choose **Find or arrange
  windows**. To add a permanent **Find** button, use **Behavior**.
- On systems that support positioning, check the windows to arrange, choose
  a layout and select **Arrange**. Right-click the bar to undo or redo that
  arrangement or raise the surviving windows together. Bevel skips windows
  you have moved or resized since the last action. The layout lasts for the
  session and is cleared when displays or the shell connection change.
- Choose **Show the Desktop** from the taskbar menu. Choose **Restore windows**
  to bring back the windows Bevel confirmed it minimized. Previously minimized,
  full-screen and other-workspace windows stay as they were. **Behavior** can
  add a button for this action. Start has a separate desktop-surface command.
- While dragging a file, pause for half a second on a running window button.
  For a group, pause on the group and then on the window you want. Continue
  into the app and drop there. A running button never accepts the file.

### Pins and toolbars

Right-click a program in Start or a supported task button to pin or unpin it.
**Buttons ▸ Pinned apps** also lets you choose an installed app, unpin an
unavailable shortcut, or move a pin earlier or later. Moving a pin enables
**Keep pinned apps first, in pin order** under **Behavior**. With this enabled,
drag a pinned button to reorder it. The first ten slots keep their numbers
when an app starts, gains windows or closes.

Right-click Filer for a new window, Favorites and the **Filer history** menu.
You can show recent folders on the bar, pin a recent folder to Favorites,
stop recording visits, or clear Filer history.

Use **Toolbars** to add stacked folders, independent Quick Launch shortcuts,
a browsable folder or Desktop, web links, an Address field, a spacer,
Quick settings or Activity. Use **Earlier** and **Later** or Ctrl+Up and
Ctrl+Down (Option on macOS) within a section. **»** pages through tools when space runs out.
**Reset toolbars** keeps stacked folders. Unlock the taskbar to edit the layout.

**Address** opens local folders, supported documents and HTTP or HTTPS links.
Drop one local file there to fill the field. Press **Open** for the default
handler or **Open with** to pick an app offered by the system. For commands,
use the separate Run dialog.

### Position, displays and the clock

Open **Behavior** to try **Classic**, **Grouped**, **Dock** or **2020**, which
centers large app icons with Start beside them. **Undo** restores the previous
arrangement where you have left its settings unchanged. You can also choose any
screen edge, align the window buttons to the start, center or end, and enable
auto-hide. With centered or end-aligned buttons, **Keep Start beside the window
buttons** moves Start in from the corner. It goes back when the buttons fill the
bar. Move the pointer or a file drag to the thin reveal
strip to show the bar. Drag the inside edge of an unlocked bar to resize it.

Enable **Hide the taskbar for full-screen apps** in **Behavior** to put the bar
away on the display where a fullscreen app or game is running. It comes back
when you leave fullscreen. The bar slides toward its screen edge and back.
With reduced motion enabled, it switches instantly. Other displays keep their
taskbars, and working on one of them leaves the fullscreen display alone.
Switching to another window on the game's own display brings the bar back.
If a display has no menu bar, or your Mac's menu bar hides automatically, a
zoomed window fills the whole display, so it hides the bar too.

Choose **Primary display only**, all windows on every display, local windows
on each display, or all windows on the primary and local windows elsewhere.
A spanning window belongs to the screen with the largest overlap. On macOS,
**Buttons ▸ List windows on other Spaces** controls the window list and search.

Click the clock for a calendar. Arrows move by day or week, Page Up and Page
Down change months, and Home returns to today. In **Clock**, choose the time
format, seconds, date and up to two additional time zones.

### Status and activity

Right-click the taskbar for **Quick settings and tray icons**. It shows the
default audio output, network availability, power and input source when the
system provides them. Use the volume and mute controls where supported, or
open the corresponding system settings.

- On macOS, set an app's mirrored icons to **Priority**, **Overflow** or
  **Hidden**. Return to this panel and choose **Automatic** to show them
  normally again. A temporary rule expires when its icon disappears. In
  **Properties ▸ Tray**, you can exclude names or bundle IDs from mirroring,
  or turn off live icon capture. Restart Bevel to apply the capture settings.
  Excluding an item from the display does not disable screen capture.
- Windows keeps Explorer's taskbar and native notification area visible by
  default. **Behavior** offers an explicit option to hide them. Bevel does
  not mirror third-party Windows notification icons.

**Activity and quiet mode** shows running Filer operations and the last 50
Bevel notices for this session. Choose **Show operation** to return to the
owning Filer dialog, including its cancel control. You can dismiss notices or
clear their history. Quiet mode and **Focus for 25 min** suppress previews
and flashing while keeping problems in the list. Other apps' notifications
stay in the system notification center.

### Keyboard

From Start press F6 to focus the task buttons or Shift+F6 for the notification
area. You can also use **Focus windows** or **Focus notification area** on the
taskbar menu. These shortcuts apply while navigating Bevel's bar. Change the
action shortcuts in **Behavior ▸ Taskbar shortcuts**.

| Keys | Action |
|---|---|
| Tab or Shift+Tab | Change area |
| Arrows, Home, End | Move within the area |
| Type a title prefix | Find a button |
| Enter or Space, Shift+F10, Escape | Activate, open the context menu, or exit |
| Ctrl+F, Ctrl+D | Find or arrange windows, show or restore the desktop |
| Ctrl+I, Ctrl+M, Ctrl+T | Quick settings, activity, calendar |
| Ctrl+R, Ctrl+P | Run, toggle pin numbers |
| 1 through 9, then 0 | Activate a pin. Hold Shift to launch or Ctrl for its menu |
| Ctrl+Left or Ctrl+Right (Option on macOS) | Move the focused pin on an unlocked bar |
| Ctrl+Up or Ctrl+Down (Option on macOS) | Cycle through a group's windows |

### Updates

A Velopack installation checks for updates every 30 minutes by default. Change
the interval in **Properties ▸ General ▸ Updates**. On macOS, automatic
updates require the Velopack package installer. If you installed from the DMG,
download a newer DMG to upgrade. On Linux, only the AppImage updates itself.

A dot on Start means a newer version has downloaded. Open Start to see the
version beside **Restart to update**, or hover over Start or the restart entry
to compare the installed and offered versions. Select **Restart to update**
when you are ready to restart Bevel.

## 4. The Filer (file manager)

Open the Filer from the Start menu or with `bevelctl open <folder>`. Features: tabs,
icons/list/details views, drag-and-drop, rename, search, and an info panel.

- **View** shows or hides the toolbar and the status bar. **View ▸ Arrange Icons**
  sorts the list and marks the order in use.
- **File ▸ Create Shortcut** and **Edit ▸ Paste Shortcut** make a `.lnk` file on
  Windows and a symbolic link on macOS and Linux.
- **Go ▸ Recent Locations** lists the folders this tab has shown.
- In the Favorites and History bars, the arrow keys move, Enter opens and Delete
  removes a row. Right-click a history row to clear the history.

| Keys | Action |
|---|---|
| Ctrl+Tab, Ctrl+Page Down | Next tab (Ctrl on macOS too, as in Finder) |
| Ctrl+Shift+Tab, Ctrl+Page Up | Previous tab |
| Ctrl+Shift+1 to 5 (Cmd+Shift on macOS) | Large icons, small icons, list, details, thumbnails |
| Alt+Left, Alt+Right, Alt+Up | Back, forward, parent folder |
| F6 | Next part of the window |
| Space | Preview the selection on macOS; select the current item elsewhere |

## 5. Themes

Switch themes in **Properties ▸ Appearance**. Built-in themes:
**Bevel 1999 Industrial** (default), **Bevel 2001 Blue**, **Flat** and **Pastel**.

Bevel 1999 Industrial has two high contrast colour schemes. If a Windows contrast
theme is on, Bevel follows it, and your own theme choice returns when you turn it off.

## 6. Automation: `bevelctl` and `bevel://`

Bevel has a command-line tool on every system, and a URL scheme on macOS.

### bevelctl

The tool is not on your PATH. You find it here:

| System | Location |
|---|---|
| macOS | `/Applications/Bevel.app/Contents/MacOS/bevelctl` |
| Windows, Setup | `%LOCALAPPDATA%\BevelDesktop\current\bevelctl.exe` |
| Windows, MSI for all users | `%ProgramFiles%\ikari software\Bevel Desktop\current\bevelctl.exe` |
| Windows, portable | `current\bevelctl.exe` in your folder |
| Linux | beside `Bevel.App` in the tar.gz |

```
usage: bevelctl <reveal|open|select|mkdir|delete|duplicate|move|launch|query|quit> ...
  reveal <path>... [--new-window]
  open <path> [--view icons|list|details]
  select <path>...
  mkdir <path>
  delete <path>... [--permanent]
  duplicate <path>... [--to <dir>]
  move <path>... --to <dir>
  launch <app-id>
  query <windows|selection|version|programs> [--json]
  quit
```

`open` shows a folder in the Filer, for example
`bevelctl.exe open "%USERPROFILE%\Documents" --view details`. For a file it opens
the folder and selects the file. `launch` takes an id from
`bevelctl query programs`.

### bevel:// URL scheme (macOS only)

`bevel://` accepts **non-destructive verbs only** (web pages can fire URLs):

- `bevel://reveal?path=/Users/you/Documents`
- `bevel://open?path=/Users/you&view=details`

Destructive verbs (`delete`, `move`, `mkdir`, …) are refused from URLs — use
`bevelctl` for those.

## 7. Quitting Bevel

Use **Start ▸ Shut Down ▸ Quit Bevel** (or `bevelctl quit`).

Do not kill the process (`kill -9`, or **End task** in Task Manager). Bevel hides
the macOS Dock while it runs, and the Windows taskbar if you asked for that, and
it brings them back only when it exits normally.

## 8. Recovering a half-dead shell

**Windows:** if the Windows taskbar is missing after a crash, start Bevel again.
It brings the taskbar back at the start. If you had chosen to hide it, it is then
hidden again until you quit Bevel. If you have no desktop at all, see
[Restoring the Windows shell](../windows/restore-shell.md).

**Linux:** start Bevel again.

**macOS:** if Bevel crashes or is killed, orphaned processes can leave the Dock
hidden. Run the recovery script inside the app bundle:

```bash
/Applications/Bevel.app/Contents/Resources/bevel-recover.sh
```

It diagnoses the state, then gently recovers (SIGTERM). Use `--force` only if
the process is wedged.

## 9. Exporting crash logs

If Bevel crashes, it keeps a log in:

| System | Folder |
|---|---|
| macOS | `~/Library/Logs/Bevel` |
| Windows | `%LOCALAPPDATA%\bevel\logs` |
| Linux | `~/.local/state/bevel/logs` |

To export the logs as a zip for a bug report, open **Properties ▸ General** and
choose **Export crash logs…**.

---

## See also

- [Known issues](known-issues.md)
- [Uninstalling Bevel](uninstall.md)
