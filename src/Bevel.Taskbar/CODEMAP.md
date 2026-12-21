# Taskbar Code Map

See [code map format](../../docs/code-maps/FORMAT.md) and the [repo map](../../CODEMAP.md) for shared conventions.

## Snapshot
- One Avalonia taskbar process hosts a primary bar and optional secondary bars. Each has its own XAML tree, layout, focus, Start menu, shortcuts and projection. `ShellModel` owns the shared session.
- The taskbar uses shell-core proxies for live window commands and settings. Opening a document and reading local system controls use direct PAL adapters.

## Start Here
- `../Bevel.App/App.axaml.cs` builds each bar with `CreateView`. `TaskbarModule` registers the primary view-model. `TaskbarDisplays` reconciles screens, routes the one Start hotkey and applies the opt-in fullscreen visibility policy.
- `TaskbarWindow` owns the native frame and host claim. `TaskbarPlacement` translates screen bounds. `WorkAreaMitigator` consumes immutable reservations from all displays.
- `TaskbarView.axaml.cs` wires realized controls and live settings. Its `.Placement`, `.Keyboard` and `.Pins` partials handle orientation, focus sessions and input.
- `Model/TaskbarItemsProjector` takes visible windows, capacity and pin order. `TaskbarGrouping` decides what to combine. `TaskButton.Present` owns size and label state for one display.
- `Model/ShellModel` reconciles the shared window list and installed app catalog. `Model/TrayFeed` seeds once, then fans out to a separate `TrayViewModel` per bar.
- `TaskbarView.Components.cs` registers local XAML controls. `.Tools`, `.System` and `.Activity` register the optional toolbars. `OnboardingWindow` owns Taskbar Properties.
- `WindowPicker` supports groups, overflow, the window overview and arrangement selection. `StartMenuSearchInput` hosts a separate search session for programs, windows and supported tabs.

## Entrypoints
- `TaskbarView.Initialize` handles first paint. `ApplyLiveSettings` also handles peer snapshots. `ApplyLocalSettings` fans local edits out to the other bars. `Release` detaches a removed display.
- `EnterMenuScope` and `ExitMenuScope` manage temporary keyboard focus. `TaskbarFlyout` pairs them for popups. `ShowAfterTaskbarMenu` keeps the scope open across the context-menu-to-panel handoff. Before activating another app, suppress the usual focus handback.
- `Model/DesktopToggle` owns reversible Show Desktop across displays. The Start menu's desktop-surface command is independent. `Model/WindowLayouts` keeps selected arrangements per bar.
- `FileDragReveal` listens for file drags and never opens a file. `TaskbarView.Tools` stages a dropped address and requests explicit confirmation. `Model/ToolbarTarget` checks locations and system handlers.

## Contracts And Data
- `../Bevel.Core/TaskbarLaunchKeys` holds opaque catalog keys plus compatibility bundle IDs. Resolve against the live catalog before launching. The app used to group windows may have several distinct shortcuts.
- `../Bevel.Core/Components/TaskbarLayout` upgrades the persisted list. `ToolbarEditor` edits placements by instance ID. Stack and scalar projections still serve older peers.
- `Components/ComponentBarHost.Local.cs` reuses the actual Clock and Show Desktop controls and the stack data template. External component channels have a separate host path.
- `PropertySheetEdits` keeps the before and preview values for each changed field. Cancel checks the current value first. Coupled pin and component representations must travel together.
- `TaskbarView.LayoutButtons` measures the full task strip before allocating room for navigation. Width changes from the overflow controls must never feed back into grouping.
- `TaskbarDisplay.ToWindowSpace` converts Avalonia pixels to PAL coordinates once. Windows uses physical pixels, macOS uses points. Pointer auto-hide leaves a reveal strip. Fullscreen suppression slides clipped bar contents toward the edge before hiding the native window. Reduced motion skips the slide. Neither mode reserves a band while hidden. `OwnsDisplay` decides who hides a bar: native fullscreen trusts the PAL flag, a borderless window must cover the display and keeps its claim until focus moves on that display.

## Coupling
- `../Bevel.Pal.Abstractions/LiveWindowAction.cs` and `../Bevel.App/ShellCore/` carry guarded commands. `ShellCoreClient.SendLiveAsync` bypasses replay. Revalidate the live owner and state at the core.
- `FileManagerWindowFactory` connects Filer operations to `FilerActivityPublisher`. `ActivityLedger` scopes summaries to the sending peer. `Model/ActivityCenter` tracks live targets, bounded history and quiet mode.
- `QuickSettingsView` reads `ISystemControls` only while open. `TrayPolicy` stores rules for stable owners. Helper startup reads mirror exclusions and the live capture setting in the core role.
- The launcher alone applies prepared updates. `UpdateTip` renders version text. The core checks and prepares packages. See the [repo map](../../CODEMAP.md) for handoff details.

## Local Commands
- Run `dotnet test tests/Bevel.Taskbar.Tests -c Release` from the repository root.
- Set `BEVEL_TASKBAR_SHOTS` to a scratch directory and filter on `RenderTaskbarFeaturesTest` for deterministic controls in all themes. The fixtures have no host claim or permission prompts.
- `bash site/harvest-shots.sh --check` validates the landing-page renders on macOS.
