---
title: "Bevel taskbar roadmap"
type: feat
status: implemented
date: 2026-12-20
baseline: fd8320fd
epic: bevel-599h
---

# Bevel taskbar roadmap

**[Capability audit](2026-12-20-001-taskbar-capability-audit.md) · [Baseline after PR #145](https://github.com/ikari-software/bevel/commit/fd8320fdb9133d10649846f0e62dd803ff41188f) · Beads `bevel-599h`**

Open the [interactive feature map](2026-12-20-001-taskbar-feature-map.html) from a checkout for the filters, before-and-after comparisons and four-theme previews.

## Recommendation

**Keep the compact, window-first bar and let people choose how it adapts.** Stages 1–4 merged into `main` in [PR #146](https://github.com/ikari-software/bevel/commit/6ffe75bfdf295eea0caed2105e04775f15068113). This document records the integration order, the boundaries between features and the remaining release checks. For instructions see [the guide][guide]. For ownership and entry points see [the taskbar code map][tbmap].

The [updated audit](2026-12-20-001-taskbar-capability-audit.md) follows the same 74 questions as the earlier comparison. **31 behaviors are present, 26 partial and four missing.** Six depend on host capabilities and seven are optional. A stage can deliver a useful feature without copying every behavior of another shell. The group chooser supports previews, search and closing a window. Hovering to isolate that window on the desktop remains an experiment.

| What the user is trying to do | What changes | How to check it |
|---|---|---|
| Get back to work | Reversible desktop and arrangement commands | Show Desktop twice. A window that was already minimized stays minimized. |
| Find a task by habit | Stable launch targets, reserved pin positions and predictable grouping | Opening pin 2 leaves pin 1 in place, even when a group is formed. |
| Choose among many windows | One chooser for groups, overflow, keyboard navigation and drag-through | With capture denied, choose the fourth window by title and continue a drag into it. |
| Work on the other screen | Separate display layouts over one shared shell model | A narrow secondary bar can group while a wide primary bar keeps labels. |
| Operate the machine | Reachable tray, clock, calendar and system controls | A missing tray provider still leaves a path to sound, network and host settings. |
| Follow work in progress | Per-window progress and quiet, local event history | Two Filer transfers update the correct windows and disappear safely on exit. |

## The default experience

The default is a single primary bottom bar with Start, individual window buttons, the configured folders, notification area and clock. The same policies serve Industrial, Blue, Flat and Pastel themes. Properties contains the layout controls. Under **Behavior**, try one of four [arrangements][preset] on an unlocked bar. Each uses ordinary settings. **Undo** respects changes since the preview. [Apply and Cancel][editundo] track which fields still belong to the property sheet. Opening Appearance preserves the theme’s default font size. An edit changes only the selected value.

| Arrangement | Windows and pins | Layout |
|---|---|---|
| Classic | Individual buttons and automatic labels | Leading edge |
| Grouped | Anchored pins, automatic labels and measured grouping when crowded | Leading edge |
| Dock | Anchored pins, grouped icons and a running mark | Centered |
| 2020 | Anchored pins, large grouped icons and a Start button without its caption | Centered, with Start beside the icons |

The presets use one visible row on the primary display. Pins, folders, clock choices, the active theme and native shell integration survive a preset change. Toolbars can be reset independently, preserving configured stacks.

## Delivery sequence

Numbers with a dot are children of the local Beads epic `bevel-599h`. The table groups them by the outcome a user can try. The final row describes work deliberately left outside this change.

| Stage | Result | Work items | Release check |
|---|---|---|---|
| **1 · Correct the core interactions** | Show Desktop and restore, measured grouping, overflow, calendar and keyboard entry | **.1, .4, .11, .5** | Check wide, crowded and filtered strips, restore after a focus change and use the calendar offline. |
| **2 · Make launching and switching coherent** | Catalog pins, launch actions, group previews, overview, window search and file drag-through | **.2, .3, .8, .6, .7, .15** | Verify distinct shortcuts, capture refusal and a drag across a group into the chosen destination. |
| **3 · Put the bar where the user works** | All edges, alignment, auto-hide, independent displays, workspace scope and selected layouts | **.9, .17**, `bevel-9ue`, `bevel-tjr2` | Check mixed DPI, hotplug during a drag, native shell recovery and a provider with no workspace information. |
| **4 · Make status and tools dependable** | Built-ins, toolbars, quick settings, tray policy, Filer progress and quiet history | **.10, .12, .16, .13, .14**, `bevel-j9y4`, `bevel-h32` | Verify migration and stale edits, two transfers, unavailable devices and quiet mode. |
| **5 · Opt-in experiments** | Peek, a named workspace pager, overlap-sensitive hiding, saved sessions and provider widgets | Separate product and platform decisions | Require a documented host path or a bounded experiment with a clear fallback. |

### Implementation dependencies

| Start here | Unblocks |
|---|---|
| .1 Reversible desktop | .17 Selected layouts, together with .6 and .9 |
| .2 App identity | .3 Stable pins, .8 App commands, .16 Launch bands with .10 |
| .4 Measured grouping | .6 Chooser, then .7 Drag, .15 Search and a share of .17 |
| .9 Per-bar presentation | .17 Selected layouts with .1 and .6. Also enables the existing placement and display tracks. |
| .10 Components | .12 System controls, .16 Launch bands with .2 |
| .13 Filer progress | .14 Quiet history |
| .5 Keyboard entry and .11 Calendar | Both can ship independently. |

## Interaction contracts

### 1 · A reversible desktop

[DesktopToggle][desk] belongs to the shared shell model. The button, menu and keyboard shortcut use one command. Start’s desktop-surface setting has a different purpose and remains independent.

1. Snapshot live, eligible windows with original focus and observed revision. Skip previously minimized, full-screen, closing, windowless and other-workspace items.
2. Submit [live requests][request] for that set. A successful call can still be a no-op, so only a matching observed transition earns a place in the restore set. The observation wait is bounded once for the batch.
3. Restore the matching windows and check identity and state again. Keep confirmed minimizations after a timeout. Try untouched targets first and retry a timed-out restore once. Restore the former foreground window last where safe. Windows can use [nonactivating restore][wshowwindow] for background windows.
4. Discard the operation on link loss. [Core requests][transport] for these actions bypass the reconnect queue. Menu labels follow the surviving set, including when a window disappears before the second invocation.

[Regression cases][toggletest] cover changed, missing and already minimized windows. [Core tests][bridgecases] exercise the connection boundary. Device checks still need real windows that reject focus or minimization.

### 2 · Stable app identity and intent

| Identity | Source | Purpose |
|---|---|---|
| Live window | Host window ID, owner and current observation | Switch, close, minimize or arrange a surviving target. |
| App group | Bundle, resolved executable or packaged app identity | Group windows without assuming a display name is unique. |
| Launch target | [Validated bundle][typed] or [catalog key][launch] | Resolve a current installed entry at invocation. Two shortcuts may share an executable and retain independent launch commands. |

[Start][pinstart], the [pin editor][pinprops] and the task menu share the same order. An ambiguous window association must not silently claim a particular profile. Missing shortcuts can be removed and re-added from the current catalog. No raw saved command runs when resolution fails.

Anchoring reserves the first representative of a pin while respecting the chosen grouping mode. Additional windows stay independently reachable. [Reordering][lp] uses the stable neighbor, validates the old list and respects the layout lock. A stale settings merge cannot replace a newer order. The first ten slots support activation, Shift to launch and Ctrl for the menu while the taskbar has keyboard focus.

| Target | Primary action | Other actions | During a file drag |
|---|---|---|---|
| Running window | Switch or apply the configured repeat-click action | Window commands, pinning and app actions | Pause to reveal a live destination. |
| Group | Open the searchable list | Choose or close an individual window | Pause over the group, then over a member. |
| Closed pin | Resolve and launch | Manage position, remove or use available app actions | No implicit file operation. |
| Quick Launch | Launch the configured app | Manage in Toolbars | No implicit file operation. |
| Address | Open the confirmed location | Use an offered handler for a local file | Stage one file for confirmation. |

[Filer destinations][dest] include a new window, Favorites and optional recent places. A recent destination can become a Favorite. Visibility, recording and clearing history have separate commands. Arbitrary host Jump Lists and display text as executable commands are outside this implementation.

### 3 · One grouping decision per layout

The [projector][project] filters by display and workspace before it inserts pins and computes candidates. The [view][view] measures the extent left by the controls, margins, rows or columns and overflow affordances. Each bar feeds its own capacity to the projector.

- **Never** keeps individual windows available.
- **Always** folds eligible multi-window apps.
- **When full** starts from the ungrouped candidates and combines the largest eligible groups first until the strip fits or the groups run out.

The [probe cases](2026-12-20-001-taskbar-capability-audit.md#reproducible-model-checks) illustrate why a count threshold fails on both wide and narrow strips. A single app is never constructed by joining unrelated windows. When all eligible grouping has been used, scrolling and a searchable overflow list preserve access. Per-control [button presentation][realbar] prevents another display from overwriting width or label visibility.

### 4 · One chooser, multiple ways in

[WindowPicker][pick] handles groups, overflow and the window overview. Titles, application names, display labels and close buttons remain useful when capture is unavailable. Search results in [Start][windsearch] follow the initiating bar’s visible windows and include supported tab providers alongside programs. The overview focuses on open windows.

The picker gives visible rows up to two concurrent captures. Leaving the viewport cancels queued and running requests and disposes completed frames. A row rechecks its owner and current membership before showing a result. [Scroll tests][pickercheck] exercise both a slow provider and decoded images across 50 windows.

[File drag reveal][dragreveal] uses a 500 ms dwell. Leaving the target, dropping, losing the connection or changing the target invalidates pending activation. The bar returns no file transfer effect. An app receives the drop only after the pointer has entered it. [Routed event tests][dragtest] exercise the hidden edge, a group and a selected member.

[Keyboard sessions][keyboard] start from F6 or Shift+F6 in Start or the taskbar menu. Tab changes area. Arrows, Home, End, prefix matching and Shift+F10 navigate the selected area. Escape ends a session. The [action map][bindings] supports remapping and detects conflicts. Number keys are scoped to the bar to avoid taking over global system shortcuts.

### 5 · One shell model, multiple bars

| Owner | Shared or local responsibility |
|---|---|
| Shell model | Window identity, installed apps, reversible desktop, operation progress and notifications |
| [Display coordinator][displaybars] | Create and retire bars, route hotkeys, keep a single host claim and update work areas |
| [Tray feed][feed] | One provider subscription and a common live item stream |
| Each taskbar | Visible window projection, layout, grouping capacity, Start, popups, tray capacity and keyboard state |

[Placement][place] accounts for the display’s usable bounds, origin and scaling. Negative coordinates are valid. macOS work areas use points. Windows window bounds use physical pixels. An overlapping window belongs to the display with the largest intersection. Unknown bounds fall back to the primary display. Primary only, all windows on every bar, local windows, and all on primary plus local elsewhere are available. The macOS other-Spaces setting filters the same windows used by Start and overview. [Windows enumeration][winwm] excludes cloaked windows. The [platform capability][platgate] hides the scope control when the feed cannot identify remote windows.

[Edge layout][sides] supports top, bottom, left and right with leading, centered or trailing task buttons. The grip measures from the actual outer edge after native insets. The size limit follows the dimension perpendicular to each edge. Auto-hide leaves a thin reveal strip. A file drag, keyboard session or open popup can keep the bar visible. [Work-area mitigation][nudge] applies to the appropriate display band and skips a deliberately overlapping window. Normal operation keeps the native Windows tray reachable. The [recovery path][releaseguard] records a host claim before applying the optional replacement setting.

### 6 · Migrate real controls, one at a time

[Version 2 layout][layout2] upgrades known legacy settings, preserves folder order, keeps unrecognized instances and projects compatible values back for older readers. The [local renderer registry][local] mounts the real clock and Show Desktop controls once. [Bar regions][slots] host stacks and the optional built-ins. An invalid layout falls back to usable controls. Stale layout edits are rejected before replacing another peer’s work.

[Toolbars][editbar] supports multiple launches and locations, keyboard reordering, reset, lock and overflow. [Target handling][targets] validates installed apps, local paths and HTTP or HTTPS links. The Address field stages a dropped file. Open with rechecks the offered handler. Running commands remains a separate Run action. No third-party execution model is implied by these controls.

### 7 · Controls, calendar and notification policy

**Tray.** [Rules][traypolicy] distinguish stable owners from temporary identities. Priority, Automatic, Overflow and Hidden choices can be corrected from Quick settings. macOS mirroring exclusions and the live capture switch apply on restart. Excluding an item from the displayed list does not guarantee its pixels were never captured. Turn off live capture when that distinction matters. Windows keeps Explorer’s tray by default. Third-party Windows icon mirroring remains separate work.

**System controls.** [Quick settings][quick] queries the [system provider][statusapi] while open. [macOS][maccontrols] and [Windows][wincontrols] supply output, volume, mute, network availability, power and input source where available. Volume and mute distinguish read access from write access. Failed changes must leave recovery through OS settings available. The panel does not depend on mirrored status icons.

**Calendar.** The [clock flyout][cal] follows local month boundaries, weekday conventions and time zones. Arrows move by day or week, Page Up and Page Down move by month and Home returns to today. Up to two secondary clocks are optional. No account or event permission is required.

**Bevel activity.** [Filer publishing][publication] coalesces updates to at most four periodic batches per second. The [core ledger][ledger] tracks the owning connection. Operation messages contain numeric identifiers and counters, with no filenames or paths. The original Filer owns cancellation. [Activity][activity] and grouped indicators route back to its dialog. A disconnected peer or recycled window cannot inherit the previous operation.

[Local notices][notices] include operation results, updates and repair events. The [history view][historyview] keeps up to 50 entries for the session. Quiet mode and a 25-minute focus interval suppress previews and flashing while leaving failures discoverable. OS-wide notification ingestion is outside this scope.

### 8 · Selected layouts, then optional experiments

[Selected arrangements][windowlayouts] use live windows checked in the overview. Supported layouts include side by side, stacked, grid, cascade and either half. Undo and Redo compare observed positions before moving survivors. Partial reversals keep untouched windows in the same direction. Confirmed reversals become available in the opposite direction when the remaining attempts finish. Moved, closed and reused windows are skipped. Display topology and connection changes invalidate the arrangement. Raising the surviving set is an explicit action.

Momentary Peek, a named workspace pager, saved sessions that launch new applications, intelligent hiding, third-party providers and a widget board remain outside the four stages. Each needs its own host and recovery evidence before integration.

## Existing work to reuse

The local epic groups 17 changes. Related issues keep their own scope.

| Existing work | Relationship |
|---|---|
| `bevel-be86`, `bevel-au94`, `bevel-cezo` | Existing pin, click and Start behavior remains the basis for catalog matching and window search. |
| `bevel-9ue`, `bevel-tjr2`, `bevel-6tpi` | Placement, screen scope and popups share per-bar geometry. Mixed-DPI and physical hotplug checks remain important. |
| `bevel-j9y4`, `bevel-jlbs` | Folder stacks now render in the component host. Other Downloads actions have separate ownership. |
| `bevel-h32`, `bevel-2t7u` | macOS mirroring policy is implemented. Third-party Windows tray mirroring still requires a provider. |
| `bevel-gcd`, `bevel-e5vz`, `bevel-44vg` | Overview and Start share window scope. Tab and workspace experiments are independent. |

## Verification and release

The [audit](2026-12-20-001-taskbar-capability-audit.md#reproducible-model-checks) records measured outcomes and the current release-test boundary. [Settings tests][tests2], [toolbars][choicecheck], [quick settings][statuscheck], [activity][summarytest] and [headless renders][renders] cover the new surfaces. On-device evidence is tracked in `bevel-mgof` and `bevel-832m`.

### Proposed acceptance budgets

Use these as initial product targets to validate on hardware. They are separate from the measured numbers in [the performance notes](../perf.md). Record the baseline and distribution with each release cut. Do not make a shared CI runner’s wall clock the only release decision.

| Scenario | Gate |
|---|---|
| 10, 50 and 100 windows, up to three differently sized bars | Measure projection, realization and frame time separately. One native event feed per process and one capacity decision per layout, plus at most one overflow adjustment. Target p95 under 16.7 ms for interactive UI frames on a 60 Hz reference display. |
| Focus change or keyboard invocation | Aim for visible selection within 100 ms of the event. Never wait for capture, enumeration or IPC before showing the chooser. |
| Visible preview list | At most two in-flight captures initially. Dismissal cancels work. Release offscreen images and cancel stale work. |
| Auto-hide and file handoff | Target visible reveal feedback within 50 ms, 250 ms dismissal grace and 500 ms drag dwell. Use an injected clock. A held drag or open popup blocks dismissal. |
| Display change | Aim to anchor surviving bars within 500 ms after stable topology. No stranded popups, duplicate shortcuts or stale work-area reservations. |
| Status and file operations | Coalesce progress to at most four periodic batches per second, always deliver terminal states, and stop observers on disconnect. |
| Settings and upgrade | Change, persist, restart, reconnect a stale peer and change again. No duplicated controls, lost folders or surprise settings resets. |

### Test and evidence matrix

- **Headless UI and models.** Keep coverage for grouped and filtered strips, pin identity, settings conflicts and layout migration. Exercise actual controls, key handling, titles without capture, edge orientation and all four themes. Investigate high contrast, RTL, oversized text and native announcements on device.
- **Integration.** Reconnect a stale peer during an edit. Disconnect two Filer peers in different orders. Reject a stale window request. Verify the last taskbar releases the host once.
- **macOS on device.** Exercise denied and revoked permissions, Finder and Filer drags including file promises, a fullscreen Space, separate displays, a display removed while a popup is open, VoiceOver and normal quit. Verify restoration in an isolated recovery test.
- **Windows on device.** Cover Win32 and packaged apps, two shortcuts to one executable, Explorer present and optional replacement, mixed DPI, virtual desktops, Narrator and Explorer restarts. Confirm the native tray is reachable and host settings are restored. Test fullscreen and touch on capable hardware.
- **Release.** Run the solution builds and Release suite, the separate benchmark build and native tests. Review real rendered site images and confirm the remaining baseline differences on the reference host. Verify a signed update against a newer installed package on a disposable machine.

[activity]: ../../src/Bevel.Taskbar/Model/ActivityCenter.cs
[bindings]: ../../src/Bevel.Taskbar/TaskbarShortcuts.cs
[bridgecases]: ../../tests/Bevel.Taskbar.Tests/ShellCoreIntegrationTests.cs
[cal]: ../../src/Bevel.Taskbar/ClockCalendar.cs
[choicecheck]: ../../tests/Bevel.Taskbar.Tests/ToolbarTests.cs
[desk]: ../../src/Bevel.Taskbar/Model/DesktopToggle.cs
[dest]: ../../src/Bevel.Taskbar/FilerDestinations.cs
[displaybars]: ../../src/Bevel.Taskbar/TaskbarDisplays.cs
[dragreveal]: ../../src/Bevel.Taskbar/FileDragReveal.cs
[dragtest]: ../../tests/Bevel.Taskbar.Tests/FileDragRevealTests.cs
[editbar]: ../../src/Bevel.Taskbar/OnboardingWindow.Tools.cs
[editundo]: ../../src/Bevel.Taskbar/PropertySheetEdits.cs
[feed]: ../../src/Bevel.Taskbar/Model/TrayFeed.cs
[guide]: ../../docs/user/guide.md
[historyview]: ../../src/Bevel.Taskbar/ActivityView.cs
[keyboard]: ../../src/Bevel.Taskbar/TaskbarView.Keyboard.cs
[launch]: ../../src/Bevel.Core/TaskbarLaunchKeys.cs
[layout2]: ../../src/Bevel.Core/Components/TaskbarLayout.cs
[ledger]: ../../src/Bevel.App/ShellCore/ActivityLedger.cs
[local]: ../../src/Bevel.Taskbar/Components/ComponentBarHost.Local.cs
[lp]: ../../src/Bevel.Taskbar/TaskbarView.Pins.cs
[maccontrols]: ../../src/Bevel.Pal.MacOS/MacOSSystemControls.cs
[notices]: ../../src/Bevel.Taskbar/Model/ActivityCenter.Notifications.cs
[nudge]: ../../src/Bevel.Taskbar/WorkAreaMitigator.cs
[pick]: ../../src/Bevel.Taskbar/WindowPicker.cs
[pickercheck]: ../../tests/Bevel.Taskbar.Tests/WindowPickerTests.cs
[pinprops]: ../../src/Bevel.Taskbar/OnboardingWindow.Pins.cs
[pinstart]: ../../src/Bevel.Taskbar/StartMenu.axaml.cs
[place]: ../../src/Bevel.Taskbar/TaskbarPlacement.cs
[platgate]: ../../tests/Bevel.Taskbar.Tests/SettingsPlatformGatingTests.cs
[preset]: ../../src/Bevel.Taskbar/OnboardingWindow.Arrangements.cs
[project]: ../../src/Bevel.Taskbar/Model/TaskbarItemsProjector.cs
[publication]: ../../src/Bevel.App/ShellCore/FilerActivityPublisher.cs
[quick]: ../../src/Bevel.Taskbar/QuickSettingsView.cs
[realbar]: ../../src/Bevel.Taskbar/TaskButton.cs
[releaseguard]: ../../src/Bevel.Pal.Windows/WindowsDesktop.cs
[renders]: ../../tests/Bevel.Taskbar.Tests/RenderTaskbarFeaturesTest.cs
[request]: ../../src/Bevel.Pal.Abstractions/LiveWindowAction.cs
[sides]: ../../src/Bevel.Taskbar/TaskbarView.Placement.cs
[slots]: ../../src/Bevel.Taskbar/TaskbarView.Components.cs
[statusapi]: ../../src/Bevel.Pal.Abstractions/SystemControls.cs
[statuscheck]: ../../tests/Bevel.Taskbar.Tests/QuickSettingsTests.cs
[summarytest]: ../../tests/Bevel.Taskbar.Tests/ActivityCenterTests.cs
[targets]: ../../src/Bevel.Taskbar/Model/ToolbarTarget.cs
[tbmap]: ../../src/Bevel.Taskbar/CODEMAP.md
[tests2]: ../../tests/Bevel.Taskbar.Tests/PropertySheetEditsTests.cs
[toggletest]: ../../tests/Bevel.Taskbar.Tests/ShellModelTests.cs
[transport]: ../../src/Bevel.App/ShellCore/ShellCoreClient.cs
[traypolicy]: ../../src/Bevel.Core/TrayPolicy.cs
[typed]: ../../src/Bevel.Core/TaskbarPins.cs
[view]: ../../src/Bevel.Taskbar/TaskbarView.axaml.cs
[wincontrols]: ../../src/Bevel.Pal.Windows/WindowsSystemControls.cs
[windowlayouts]: ../../src/Bevel.Taskbar/Model/WindowLayouts.cs
[windsearch]: ../../src/Bevel.Taskbar/Model/WindowsSearchProvider.cs
[winwm]: ../../src/Bevel.Pal.Windows/WindowsWindowManager.cs
[wshowwindow]: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-showwindow
