# Taskbar capability audit

**Bevel Desktop · 20 December 2026 · [merged main review point `6ffe75bf`](https://github.com/ikari-software/bevel/commit/6ffe75bfdf295eea0caed2105e04775f15068113) · [baseline after PR #145](https://github.com/ikari-software/bevel/commit/fd8320fdb9133d10649846f0e62dd803ff41188f) · [Implementation plan](2026-12-20-001-feat-taskbar-roadmap-plan.md)**

Open the [interactive feature map](2026-12-20-001-taskbar-feature-map.html) from a checkout for the filters, before-and-after comparisons and four-theme previews.

**Stages 1–4 are implemented in this revision.** Of the 25 previously missing interactions, 13 now have the core behavior and eight have a usable subset. Seven previously partial interactions now have the core behavior. The [user guide][guide] explains how to try the changes. The [taskbar code map][tbmap] identifies each owner.

| Classification | Before | Now |
|---|---:|---:|
| Present | 11 | 31 |
| Partial | 25 | 26 |
| Missing | 25 | 4 |
| Host-limited | 6 | 6 |
| Optional | 7 | 7 |

Four gaps remain with no end-to-end implementation. They are **D02** temporary desktop Peek, **D08** a workspace pager, **E14** touch keyboard, emoji and pen shortcuts, and **G02** a widget board. They sit outside stages 1–4. A partial row can include an implemented stage and an extension that remains open. For example, **A08** has a searchable group chooser and close buttons. Temporarily isolating a real window on hover is still out of scope.

## What was compared

The unit of comparison is a user action or a small family of related actions. A taskbar includes the launcher entry point, running tasks, toolbars, notification area, clock, edge behavior, display scope and adjacent popups. Full Start menu designs, file management, desktop wallpaper and the OS task switcher are outside this comparison except where they interact with the bar.

The Windows survey groups releases by desktop shell behavior, from the pre-Explorer generations through the Windows 11 2026 release overview. It includes relevant server and handheld variants. Service packs, different editions with the same shell, regional offers, vendor preloads, abandoned prototypes and every Insider experiment do not get separate rows. The other shells are selected for distinct interaction patterns. The counts describe the selected design inventory. They cannot establish platform compatibility or a percentage of parity.

Current behavior follows the controls, settings, process wiring and platform adapters in this checkout. The [shell UX spec][spec], [component design][backup] and [earlier taskbar cards][e2] describe intent. The [project conventions][conventions] allow later interactions in every skin. Code links resolve within the checkout. The baseline above is immutable.

## What changed in each stage

| Stage | What to try | Implementation |
|---|---|---|
| 1 · Everyday controls | Show the desktop twice. Resize a crowded strip. Open the calendar. From Start use F6, arrows and Escape. | [Confirmed window transitions][desk], [measured grouping][project], [keyboard sessions][keyboard] and [calendar][cal]. |
| 2 · Launch and switch | Pin a shortcut from Start and move it. Search 50 grouped windows, close one or pause a file drag over it. Open Filer favorites. | [Launch keys][launch], [pinned actions][lp], [chooser][pick], [drag dwell][dragreveal], [destinations][dest] and [window search][windsearch]. |
| 3 · Work on another screen | Try four edges, alignment and auto-hide. Filter by display or Space, select windows and undo an arrangement. | [Displays][displaybars], [placement][place], [layout presets][preset] and [guarded arrangements][windowlayouts]. |
| 4 · Status and tools | Add a toolbar, recover a hidden tray item, reach host settings, follow a Filer operation and silence notices. | [Component layout][layout2], [editor][editbar], [quick settings][quick], [tray policy][traypolicy], [operation routing][ledger] and [local notices][notices]. |

### Reproducible model checks

The original probe used one row, one pair of windows from the same app, all other apps unique, `WhenFull`, `Always` labels, `ShrinkToFit`, widths of 80–160 DIP and a 2 DIP margin. The width is the usable strip after fixed controls. The baseline results came from a fake window manager against the Release assemblies at `fd8320fd`. The current column describes the corresponding layout and pin rules.

| Input | Baseline | Current |
|---|---|---|
| 9 visible, 1,600 DIP | 8 buttons including a group | All 9 stay separate. At maximum width they fit in 1,458 DIP. |
| 4 visible, 260 DIP | 4 buttons need at least 328 DIP | 3 buttons including one group need at least 246 DIP. |
| 4 visible, 5 filtered by Space, 1,600 DIP | 3 buttons including one group | The 4 visible windows stay separate. |
| Pins A, B with grouping off, open B and close it | A B → B A → A B in open order | Anchored mode keeps A B throughout. Legacy order remains available. |
| A bundle ID, Win32 shortcut and packaged app ID | Only the bundle ID passes the old validator | Bundle IDs keep their validator. A separate catalog key resolves installed targets. |

[Grouping tests][geotests], [pin tests][pincheck], [desktop tests][toggletest], [core integration cases][bridgecases], [picker scrolling][pickercheck], [drag tests][dragtest], [display tests][displaytests] and [operation tests][progtest] cover the corresponding interactions. The picker tests include both slow captures and real PNG decoding.

### Verification boundary

The macOS Release solution run with `BEVEL_DEBUG_TASKBAR=0` passed **2,523 tests**, including **1,130 taskbar tests**. Two permission-gated macOS tests were skipped. The merged revision passed [all 12 PR checks](https://github.com/ikari-software/bevel/actions/runs/50693322538). All **194 Swift tests** passed. Debug and Release solution builds, the Release benchmark build and native helper Release build succeeded. A clean self-contained publish produced Windows x64, macOS arm64, macOS x64 and Linux x64 executables. Both Mac executables passed the system-library check. The site dimension check passed. The macOS CI renders are the reference for the 11 enforced screenshots. Start search, the calendar and Appearance use the runner’s images. Eight earlier images differed locally in the same way on a clean checkout of the baseline.

These results include [headless renders][renders] and fake providers. Physical display hotplug, assistive technology, live shell replacement, host permissions, native file drags and installation of a newer signed update still need on-device verification. Beads tracks the hardware matrix in `bevel-mgof` and signed update verification in `bevel-832m`. Windows keeps its native notification area by default. Bevel does not mirror Windows third-party tray icons.

## Windows by shell generation

The point of each release is the behavior worth evaluating. A feature shown in a release family may have arrived in an update or depended on hardware. Microsoft’s [current customization article][w11] and [2026 release overview][w11new] describe different rollout states for edge placement. The table keeps that distinction.

| Release family | Distinct behavior and evidence | Decision for Bevel | Audit rows |
|---|---|---|---|
| **Windows 1.x and 2.x** | Early Windows could reduce a window to an icon. Restoring a recognizable target is the useful precedent, before the Explorer taskbar. [PC World on early Windows][wearly] · [How minimization worked before Windows 95][wicons] | The bar represents minimized windows directly. A separate icon shelf remains optional. | A01, G06 |
| **Windows 3.0, 3.1, 3.11 and NT 3.x** | Minimized icons and a keyboard-invoked Task List let a user reach a running program without hunting through windows. [Windows 3.1 Task List][w31] · [NT 3.51 desktop][wnt31] | One keyboard-accessible window list covers that job. | D06, F03 |
| **Windows 95 and NT 4.0** | Start, individual tasks, a notification area and clock established the familiar strip. Its edge and visibility could be changed. The desktop work area leaves space for a docked bar. [Getting Started with Windows 95][w95] · [NT 4.0 desktop and taskbar][wnt] · [The Taskbar][wclassic] · [Application desktop toolbars][wappbar] | The classic bar now includes reversible Show Desktop, edge placement, auto-hide and a path to the native tray. | A01, A15, C02, C04, C05, D01, E02, E05 |
| **Desktop Update, Windows 98 and 98 SE** | The optional web-integrated shell also reached earlier systems. Quick Launch and selectable toolbars separated shortcuts from running windows. [Windows Desktop Update][wie] · [Microsoft KB 171206 on Quick Launch][wql] | Quick Launch always starts a target. Folder, Desktop, web and Address tools sit alongside the window strip. | B04, B05 |
| **Windows 2000 and Me** | Toolbar choices, notification icons, balloon feedback and quick access to desktop and windows matter here. Windows 2000 also exposed Address and custom folder toolbars. [Microsoft on 95, 98 and Me][wme] · [Windows 2000 custom toolbars][w2k] · [Minimize All and Show Desktop][wdesk] · [Notification icon and balloon behavior][wball] | Bevel keeps the classic design with reversible actions and reusable controls. | B05, C01, C04, D01, D03, E09 |
| **Windows XP and its tablet editions** | Grouping, hiding inactive tray icons and toolbar locking reduced clutter. Users could also select unrelated tasks together for a group command. [XP taskbar settings][wxp] · [XP multi-select][wctrl] | Grouping uses measured capacity. Window selection and tray policy have explicit controls. | A04, A05, D04, E04 |
| **Windows Vista** | Aero hover thumbnails made individual windows visually identifiable. Classic launch and task buttons were still separate. [Microsoft’s Vista guide][wvista] · [The Taskbar][wclassic] | The picker keeps titles and commands usable when capture is unavailable. | A07, A08, B04 |
| **Windows 7** | Pins and active tasks share a position. Drag reorder, Jump Lists, preview controls, per-tab targets, progress, overlays, numbered access and desktop Peek go beyond visual styling. [Taskbar Extensions][w7] · [Windows 7 taskbar design][w7x] · [Keyboard and pointer shortcuts][wk] | Launch keys distinguish shortcuts from live windows. Group previews, app commands and anchored pins are optional. | A08, A09, A10, A13, B01, B02, B07, D02, F04 |
| **Windows 8 and RT desktop** | Windows 8 used the Start screen and a lower-left hot corner. Right-click or Win+X opened Quick Link. The desktop taskbar gained multi-monitor support. [Getting around in Windows 8][w8intro] · [Windows 8 Quick Link and multi-monitor taskbar][w8multi] · [Windows 8 multi-monitor guide][w8] | Start stays discoverable. Each bar can show all or local windows. Touch needs hardware testing. | C06, C08, F01, F06 |
| **Windows 8.1 and 8.1 Update** | The visible Start button returned in 8.1. The Update brought Store apps to the desktop taskbar and let users reach it while in a Store app. [Windows 8.1 Start and navigation][w81] · [Windows 8.1 Update][w81up] | Start and the property sheet use catalog entries for both packaged and desktop identities. | B01, B03, F01 |
| **Windows 10 launch through Anniversary Update** | Search and Cortana, Task View, virtual desktops, Action Center, touch controls and the Ink entry point put common actions near the strip. [Windows 10 search and Action Center][w10] · [Multiple desktops][w10desk] · [Windows Ink Workspace][w10ink] · [Customize the Windows taskbar][w11] · [Keyboard and pointer shortcuts][wk] | Start search includes live windows. Quick settings is available even without a mirrored tray. | D06, D07, E08, E14, F02, F07, G04 |
| **Windows 10 later releases through 22H2** | Pinned People, Timeline and News and interests explored contact, activity and feed surfaces. These experiences varied over time. [My People and sharing][w10social] · [News and interests][w10news] · [Windows deprecations][w10retire] | Local activity covers Bevel events and Filer operations. Sharing services are outside the current scope. | B12, E09, G02, G03 |
| **Windows 11 launch and 22H2** | Centered alignment, widgets, quick settings, notification and calendar access, Snap groups, task sharing, overflow and the return of drag-through changed how the bar works. Focus sessions can quiet flashing and badges. [Customize the Windows taskbar][w11] · [Windows 11 overflow][wof] · [Microsoft’s drag-through demonstration][w11dd] · [Snap groups][w11snap] · [Focus sessions][w11focus] | Centering is optional. Overflow search and drag-through work with the same window picker. | A06, A12, B08, C03, D05, E06, E08, E10, E11 |
| **Windows 11 23H2, 24H2 and 25H2 era** | Available builds offer labels and ungrouping, second-level clock display, accessible taskbar traversal, adaptive sizing and an optional developer End Task action. Managed devices can also get ordered pins by policy. Some builds offer a tray shortcut for emoji. [Labels and optional End Task][w11end] · [Windows 11 release overview][w11new] · [Accessible taskbar navigation][wacc] · [Keyboard and pointer shortcuts][wk] · [Pinning policy][wpol] · [Emoji panel rollout][wemoji] | Labels, grouping and placement are independent. Keyboard navigation includes secondary bars and overflow. | A04, A14, B11, C06, E05, E14, F03 |
| **Windows 11 2026 releases** | Microsoft describes position and compact layout choices alongside access to AI tools and progress. Availability varies by build and rollout. Older generic help still describes a bottom-only bar. [Windows 11 release overview][w11new] · [Microsoft’s positioning design][w11pos] · [Customize the Windows taskbar][w11] | Bevel offers all edges and multiple densities. Filer publishes progress to the owning window. | C02, C08, A13, G04 |
| **Server, embedded and mobile branches** | Desktop Experience follows the desktop family. Server Core has no conventional desktop. CE handhelds and Continuum illustrate stylus, small-screen and external-display constraints. [Server Core][wserver] · [Windows CE handheld manual][wce] · [Continuum for phones][wphone] | Large targets and input adaptation remain useful. The product targets desktop shells. | C06, C08, F05 |

## Other shells, docks and adjacent tools

The following comparisons concern interaction design. They imply no new operating-system target. Bevel selects real macOS and Windows backends and [falls back to a fake platform elsewhere][role].

| Reference | Distinct behavior and evidence | Decision for Bevel | Audit rows |
|---|---|---|---|
| **macOS Dock, menu bar and Mission Control** | The Dock can reopen apps, show badges and folder stacks, and assign apps to Spaces. The menu bar adds reorderable status items, quick controls and privacy indicators. [Dock interactions][a1] · [Desktop & Dock settings][a2] · [Mission Control][a3] · [NSDockTile][ao] · [Assign apps to Spaces][aspaces] · [Mac status menus and privacy indicators][amenu] | Windowless apps and stacks remain available. Anchored pins, running marks and an explicit Open with command cover launch and drop workflows. | A02, A12, B02, B06, B09, C09, D06, D09, E01, E04, E07, E08, E13 |
| **KDE Plasma** | A panel combines launcher, tasks, a pager, tray policies, devices and clocks. Users can narrow tasks to the active desktop. [Plasma Panel][kd] | Toolbars, status controls and tray preferences work independently of the selected skin. | C10, D08, E04, E06, E12 |
| **GNOME Shell** | The overview unifies search, live windows and the dash. The top bar exposes calendar, appointments and system controls. [GNOME overview][gn] | The overview and Start use the same visible windows. The calendar works offline. | D06, E06, E07, E08, F02, F07 |
| **Dash to Panel** | A combined launcher and task panel adds monitor choices, running indicators, previews and intelligent hiding. [Dash to Panel][dash] | Popups follow their bar. Adaptive overlap hiding remains a separate experiment. | A08, C04, C06, C09 |
| **Cinnamon** | The grouped window list exposes order hints, numbered keys, wheel behavior, monitor filters, recent-first previews and drag order. [Cinnamon options][ci] | Pin numbers and a searchable group picker help locate windows. Recency ordering remains optional. | A08, A11, F04 |
| **Xfce** | Window buttons support workspace and output filters, scrolling, sorting, urgency exceptions and configurable middle-click. [Xfce window buttons][xf] · [Xfce sorting][xf2] | Workspace and display filters run before grouping and capacity measurement. | A03, A05, A11, D07, F04 |
| **MATE** | Multiple panels allow launch, status, workspace and window controls to live in different places. [MATE Panel][mate] | The bar has two ordered regions for built-ins. An extra utility panel remains optional. | C10, G01 |
| **i3bar and Waybar** | Small modules can present workspace focus, urgency and output-specific tasks. Mouse bindings can vary by module. [i3bar workspace protocol][i3] · [Waybar task list][wb] | Status uses typed data. Toolbars open validated targets without evaluating commands. | D08, F04, G05 |
| **ChromeOS shelf and desks** | Apps and web destinations can stay on the shelf. The desk button presents named desks, thumbnails and management actions. [Chromebook shelf][cs] · [ChromeOS desk button][cd] | Web shortcuts are available. Workspace administration depends on host support. | B04, D08, G03 |
| **DisplayFusion** | Secondary bars provide local or all-window task lists and can be configured independently. [DisplayFusion taskbars][df] | One shell feed supports per-display presentation and independent grouping. | C06, C07, D10 |
| **Start11** | Taskbar folder menus let users navigate directly from a pinned directory. [Start11 folder menus][stardock] | A folder can open as a menu. Stack tiles remain available for the same directory. | B05, B06 |
| **Haiku Deskbar** | The Deskbar distinguishes recent documents, folders and applications and can expand running apps. [Haiku Deskbar settings][hk] | Recent Filer destinations and application usage remain distinct. Keyboard navigation works without previews. | A08, B10 |
| **RetroBar** | Classic Windows styles coexist with Quick Launch, hover images and multi-monitor notification areas. [RetroBar features][retro] | One behavior model serves all four visual styles. | B04, C06, E03 |
| **OS/2 WarpCenter** | A top-edge strip combined launchers with cascading navigation through folders. [OS/2 Warp 4 handbook, §3.2][warp] | Folder menus and stacks coexist. Popups open toward the usable screen area. | B05, C02 |
| **PowerToys Workspaces and FancyZones** | Adjacent Windows utilities arrange applications in zones or launch a saved layout. [PowerToys Workspaces][powertoys] · [FancyZones][wzone] | Arrange a selected set of live windows and undo or redo that layout. Saved sessions that relaunch apps are a separate project. | D05, G03 |

## Capability matrix

| Classification | Rows | Reading |
|---|---|---|
| Present | 31 | The core interaction has a wired implementation. Preserve it. |
| Partial | 26 | A useful path exists, with a specific missing behavior or platform gap. |
| Missing | 4 | No end-to-end implementation was found in this checkout. A setting, model or specification alone does not count. |
| Host-limited | 6 | Delivery depends on a provider, permission or platform contract. Keep a safe fallback. |
| Optional | 7 | An alternative pattern outside the four implementation stages. |

**74 entries.** Stages 1–4 identify the work that delivered or extended each behavior. A former state appears when the classification changed. Keep marks established behavior. Later and Explore cover follow-up work. The sequence and dependency graph are in the [implementation plan](2026-12-20-001-feat-taskbar-roadmap-plan.md). Numerical issue suffixes refer to the local epic `bevel-599h`. Existing work keeps its original Beads ID.

### A · Window switching and grouping

| Capability | State | Current behavior and code | Limits, next steps and references | Stage |
|---|---|---|---|---|
| **A01** Individual window buttons | Present | One button per window by default, with active, minimized and closing states. [Shell model][model] · [Task buttons and scrolling][strip] | Keep the compact default. Test against churn and missed events. [The Taskbar][wclassic] | Keep |
| **A02** Running apps with no windows | Partial | macOS app-presence entries can reopen an app. Windows does not emit equivalent entries. [Window state][item] · [Shell model][model] · [Win32 host][winwm] | Keep this distinction. Only show a running app without a window if the host can identify and activate it. [Dock interactions][a1] | Keep |
| **A03** Re-click and middle-click | Present | Re-click can minimize, require Option or Alt, or do nothing. Middle-click can close. [Click policy][reclick] · [Middle-click and group rows][rows] · [Display and click modes][enums] | Retain these defaults. Add explicit new-window and cycle actions without silently changing click meaning. [Keyboard and pointer shortcuts][wk] · [Xfce window buttons][xf] | Keep |
| **A04** Grouping and labels | Present | Never, When the bar is full and Always remain independent of Auto, Always show and Icon only labels. Each display owns its presentation. [Strip projection][project] · [App grouping][group] · [Task button sizing][realbar] | Preserve separate controls for grouping, labels and theme. [XP taskbar settings][wxp] · [Customize the Windows taskbar][w11] | Stage 1 · `bevel-599h.4`, `bevel-599h.9` |
| **A05** Group only when space runs out | Present (was Partial) | Each bar measures the strip after accounting for Start, tools and the tray. Capacity uses rows, visible windows, pins and label policy. The largest useful groups combine first. [Strip projection][project] · [App grouping][group] · [Rows and button sizing][view] · [Grouping tests][geotests] | Keep the full strip as the sizing input. Adding overflow controls must never keep them visible after space returns. [Customize the Windows taskbar][w11] | Stage 1 · `bevel-599h.4` |
| **A06** Crowded-bar overflow | Present (was Partial) | Rows can scroll. Overflow has its own keyboard zone and opens the same searchable chooser as a group. Space for navigation leaves the last button accessible. [Window picker][pick] · [Rows and button sizing][view] · [Orientation and reveal][sides] · [Keyboard sessions][keyboard] | Exercise narrow windows, extra rows and side edges as themes and control sizes change. [Windows 11 overflow][wof] · [Cinnamon options][ci] | Stage 1 · `bevel-599h.4`, `bevel-599h.6` |
| **A07** Window preview and activation | Present | Hover still uses the single-window preview cache. The group chooser requests only visible thumbnails and keeps text available when capture fails. [Preview handling][prev] · [Preview cache][cache] · [Window picker][pick] | Preserve the title and keyboard actions without granting capture access. [Microsoft’s Vista guide][wvista] | Stage 2 · `bevel-599h.6` |
| **A08** Grouped previews, Peek and close | Partial | Groups open a searchable chooser with live activation and close commands, title fallback and per-display labels. Two captures can run at once. Scrolling cancels stale work and frees images that leave the viewport. [Window picker][pick] · [Strip projection][project] · [Picker scroll tests][pickercheck] | Momentarily isolating a real window on hover, as in Peek, still needs a safe host implementation. [Windows 7 taskbar design][w7x] · [Cinnamon options][ci] | Stage 2 · `bevel-599h.6` |
| **A09** Per-window thumbnail actions | Partial (was Missing) | Each picker row offers activation and close. Its context menu reaches the ordinary per-window commands and supported Filer actions. [Window picker][pick] · [Button menu][actions] · [Filer destinations][dest] | Application-supplied thumbnail toolbars and media commands would require a separate provider. [Taskbar Extensions][w7] | Stage 2 · `bevel-599h.6`, `bevel-599h.8` |
| **A10** Per-window tabs and subdocuments | Partial | Supported macOS apps expose tabs in menus and search. Windows tab enumeration reports unavailable. [Tab search][tabs] · [Tab registry][macTabs] · [Windows tabs][winTabs] | Reuse app-specific activation. Keep background tabs textual unless the app supplies pixels. Do not equate window capture with tab capture. [Taskbar Extensions][w7] · [ITaskbarList3][wcontracts] | Later · `bevel-e5vz` |
| **A11** Custom ordering and mouse wheel | Partial (was Missing) | Anchored pins move by drag, menu, keyboard or Properties. Optional wheel cycling acts on groups. Unpinned windows keep the existing sort modes. [Pin order and gestures][lp] · [Pin settings][pinprops] · [Keyboard sessions][keyboard] · [Strip projection][project] | Arbitrary ordering of individual unpinned windows is still separate from pin order. [Cinnamon options][ci] · [Xfce sorting][xf2] | Stage 2 · `bevel-599h.3`, `bevel-599h.5` |
| **A12** Attention and unread counts | Partial | Attention effects and supported app badges remain distinct from operation progress. Quiet mode and a focus timer suppress flashing and keep the notice history accessible. [Attention policy][attn] · [Badge matching][badge] · [Activity history][notices] | Only display badge counts from a reliable source. Coverage varies by platform and app. [Customize the Windows taskbar][w11] · [NSDockTile][ao] | Stage 4 · `bevel-599h.13`, `bevel-599h.14` |
| **A13** Overlay state and progress | Partial (was Missing) | A running Filer job displays progress on its own task or group. Unknown totals have an indeterminate indicator. The activity panel records outcomes and returns to a live operation. [Filer publisher][publication] · [Activity ownership][ledger] · [Operation targets][activity] · [File activity tests][progtest] | General application-defined overlays and arbitrary third-party progress still require a provider. [Taskbar Extensions][w7] · [SetOverlayIcon][wover] | Stage 4 · `bevel-599h.13` |
| **A14** Context and group commands | Present | Right-click a task or a picker entry for window and application actions. Filer adds destinations. Supported applications retain tab commands. [Button menu][actions] · [Window picker][pick] · [Filer destinations][dest] | Keep application-wide actions distinguishable from commands for one window. [Labels and optional End Task][w11end] · [Dock interactions][a1] | Stage 2 · `bevel-599h.6`, `bevel-599h.8` |
| **A15** Window menu completeness | Partial | Window commands and selected layouts cover activating, closing and repositioning eligible windows. Independent host Move and Size commands are absent. [Button menu][actions] · [Selected layouts][windowlayouts] | Use host verbs for interactive moves or resizes when a provider can establish support. [Keyboard and pointer shortcuts][wk] · [The Taskbar][wclassic] | Stage 3 · `bevel-599h.17`, `bevel-tjr2` |

### B · Launching, pins and file handoff

| Capability | State | Current behavior and code | Limits, next steps and references | Stage |
|---|---|---|---|---|
| **B01** Pin and unpin an app | Present (was Partial) | Bundle pins remain readable. Windows shortcut, profile and packaged app fixtures resolve through opaque installed-catalog keys. Missing targets stay removable without executing stored text. [Catalog launch keys][launch] · [Shell model][model] · [Windows app catalog][winapps] · [Pin and profile tests][pincheck] | Check profile matching on native Windows. Leave ambiguous matches separate. [Taskbar Extensions][w7] | Stage 2 · `bevel-599h.2` |
| **B02** Stable pinned positions | Present (was Missing) | Keep pinned apps first reserves slots across cold launches, running apps and grouped windows. Unpinned windows retain the chosen sort. The default keeps the classic order. [Strip projection][project] · [Taskbar view model][vm] · [Pin order and gestures][lp] · [Pin and profile tests][pincheck] | Preserve individual windows when grouping is off and a second display has different capacity. [Taskbar Extensions][w7] · [Cinnamon options][ci] | Stage 2 · `bevel-599h.3` |
| **B03** Pin from Start and manage order | Present (was Partial) | Pin from supported programs in Start or the task menu. Buttons in Properties lists the slots, including unavailable apps. Change order with Earlier, Later, drag or keys. [Pin from Start][pinstart] · [Pin settings][pinprops] · [Taskbar view model][vm] · [Settings conflict tests][tests2] | Keep edits by identity and guard peer writes against a stale snapshot. [Customize the Windows taskbar][w11] · [Chromebook shelf][cs] | Stage 2 · `bevel-599h.2`, `bevel-599h.3` |
| **B04** Quick Launch | Present (was Missing) | Toolbars can add independent Quick Launch entries from the installed catalog. Clicking a shortcut requests a launch even when the app is running. [Toolbar editor][editbar] · [Launcher controls][toolbar] · [Toolbar checks][choicecheck] | An application decides whether launching again creates a fresh window. Keep a repair route for missing shortcuts. [Microsoft KB 171206 on Quick Launch][wql] · [Windows 2000 custom toolbars][w2k] | Stage 4 · `bevel-599h.16` |
| **B05** Address, Links and folder toolbars | Present (was Partial) | Toolbars offer a local folder browser, Desktop, web links, Address, spacers, overflow and keyboard reordering. Address accepts supported documents, folders and HTTP or HTTPS links. [Toolbar editor][editbar] · [Launcher controls][toolbar] · [Document and handler checks][targets] · [Toolbar schema][layout2] | Keep the dedicated Run dialog for commands. Check files and associations at the moment of opening. [Windows 2000 custom toolbars][w2k] · [Start11 folder menus][stardock] · [OS/2 Warp 4 handbook, §3.2][warp] | Stage 4 · `bevel-599h.16`, `bevel-jlbs` |
| **B06** Downloads and folder stacks | Present | Multiple folder stacks use the original preview template in the ordered component layout. Reorder by stable identity, drag files out, browse a folder or open it in Filer. [Stack grid][stacks] · [Component registration][slots] · [Toolbar schema][layout2] · [Selective undo][editundo] | Preserve existing stack data and preview behavior as additional browsing features evolve. [Dock folder views][astacks] | Stage 4 · `bevel-jlbs`, `bevel-j9y4` |
| **B07** Jump Lists and app actions | Partial | The Filer task menu includes New Window, Favorites, optional recent folders, pin and remove, and controls for recording and clearing history. Other apps can expose supported launch and tab actions. [Filer destinations][dest] · [Button menu][actions] · [App actions][appact] | Windows automatic destination lists and private commands from arbitrary apps are separate integrations. [Taskbar Extensions][w7] · [IApplicationDocumentLists][wdoc] · [Dock interactions][a1] | Stage 2 · `bevel-599h.8` |
| **B08** Drag through a running window | Present (was Missing) | Hover a file drag for 500 ms over a live task, or over a group and then its chosen member. The drag can reveal an auto-hidden edge. Only the destination app receives the drop. [Drag dwell][dragreveal] · [Routed drag tests][dragtest] · [Window picker][pick] · [Orientation and reveal][sides] | Routed events verify the gesture. Exercise native Finder and Explorer drags and promised files on device. [Microsoft’s drag-through demonstration][w11dd] | Stage 2 · `bevel-599h.7` |
| **B09** Open a file with a chosen app | Present (was Missing) | Drop one local document on Address. Open uses the default app. Open with lists compatible applications, then rechecks the chosen association and file before launch. [Launcher controls][toolbar] · [Document and handler checks][targets] · [Toolbar checks][choicecheck] | The host must supply a handler. Keep running task buttons reveal-only and the explicit application choice separate. [Dock interactions][a1] | Stage 4 · `bevel-599h.16` |
| **B10** Recent apps, files and places | Partial | Start offers usage-ranked programs. Filer can show recent folders and Favorites on its task menu. Recording, listing and clearing folder history are separate choices. [Filer destinations][dest] · [Shell model][model] · [Toolbar editor][editbar] | Per-application recent files and a configurable recent-app shelf remain future work. [Dock interactions][a1] · [Haiku Deskbar settings][hk] | Stage 2 · `bevel-599h.8`, `bevel-599h.16` |
| **B11** Managed layouts and portable shortcuts | Optional | There is a settings store, without a managed enterprise pin policy or portable taskbar profile interface. [Saved defaults][settings] · [Component migration][comp] | Consider a validated export of layout and stable catalog references after migration. Keep user ordering and host-specific paths local. [Pinning policy][wpol] | Explore |
| **B12** Pinned contacts and share targets | Optional | There is no contact or chat strip. Windows 10 provided pinned people and drag-to-share. [Button menu][actions] | Keep this out of the default bar. If wanted, expose an explicit Share action through a participating app. Never send on hover. [My People and sharing][w10social] | Explore |

### C · Placement, layout and displays

| Capability | State | Current behavior and code | Limits, next steps and references | Stage |
|---|---|---|---|---|
| **C01** Bar size, rows and lock | Present | Button size and rows adjust the bar. On side edges rows add width. Lock prevents resizing and reordering. Classic, Grouped and Dock arrangements can be tried and undone. [Window lifecycle][geometry] · [Layout choices][preset] · [Taskbar settings][onboard] · [Selective undo][editundo] | Keep arrangement changes independent from app pins, installed tools and folder history. [The Taskbar][wclassic] · [Customize the Windows taskbar][w11] | Stage 3 · `bevel-599h.9`, `bevel-9ue` |
| **C02** All four edges | Present (was Missing) | Position the taskbar at the top, bottom, left or right. Orientation changes the strip, grip, tray, desktop button and popup direction. [Edge geometry][place] · [Window lifecycle][geometry] · [Orientation and reveal][sides] · [All-theme render tests][renders] | Watch native edge placement with the Dock, menu bar and Windows notification area on mixed-scale displays. [The Taskbar][wclassic] · [Windows 11 release overview][w11new] | Stage 3 · `bevel-599h.9`, `bevel-9ue` |
| **C03** Centered or end alignment | Present (was Missing) | Window buttons align to the start, center or end of the available strip on either axis. Start and status controls retain their anchors. [Orientation and reveal][sides] · [Rows and button sizing][view] · [All-theme render tests][renders] | The alignment applies to the window strip. Keep the system controls consistently reachable. [Customize the Windows taskbar][w11] | Stage 3 · `bevel-599h.9`, `bevel-9ue` |
| **C04** Auto-hide, reveal and dodge | Partial (was Missing) | Auto-hide leaves an inside reveal strip three logical pixels wide. Hover, drag or keyboard entry reveals it. An open menu, resize or pinned-button drag keeps it open. An optional setting hides the bar on the display where a fullscreen app or game is running. The bar slides away and back when animations are enabled. [Display coordinator][displaybars] · [Orientation and reveal][sides] · [Window lifecycle][geometry] · [Routed drag tests][dragtest] | Dodge for ordinary overlapping windows and pressure-sensitive reveal remain optional experiments. [Customize the Windows taskbar][w11] · [Dash to Panel][dash] | Stage 3 · `bevel-599h.9`, `bevel-9ue`, `bevel-rqjk` |
| **C05** Safe work-area reservation | Partial | The primary owns the host claim. Visible fixed bars publish separate occupied bands. The mitigator trims overlapping zoom-shaped windows on the selected edge. Windows preserves the native taskbar by default. [Window lifecycle][geometry] · [Edge geometry][place] · [Overlap handling][nudge] · [Native bar ownership][winhost] | A true per-monitor native reservation and real-world recovery across host restarts are still separate verification and integration work. [Application desktop toolbars][wappbar] | Stage 3 · `bevel-599h.9`, `bevel-3qc`, `bevel-injy`, `bevel-h0sr` |
| **C06** Multi-monitor taskbars | Present (was Missing) | Select primary only, all windows everywhere, local windows per screen, or all on primary and local elsewhere. Each bar independently lays out tasks, tray and menus over one shared session. [Display coordinator][displaybars] · [Taskbar view model][vm] · [Shared tray feed][feed] · [Display tests][displaytests] | Keep display hotplug and mixed-DPI testing in the release checks. Unknown or off-screen window bounds fall back to primary. [Windows 8 Quick Link and multi-monitor taskbar][w8multi] · [Windows 8 multi-monitor guide][w8] · [DisplayFusion taskbars][df] | Stage 3 · `bevel-599h.9`, `bevel-tjr2` |
| **C07** DPI, hotplug and popup placement | Partial | The screen coordinator reconciles bounds, work area and scale. Popups open toward the inside of the invoking edge. Resize uses the outer edge after native insets, even on a portrait screen. [Display coordinator][displaybars] · [Edge geometry][place] · [Orientation and reveal][sides] · [Display tests][displaytests] | Mixed-DPI moves and popup clamping across real screens need device checks. Per-monitor persistent identities are separate. [DisplayFusion taskbars][df] · [Customize the Windows taskbar][w11] | Stage 3 · `bevel-599h.9`, `bevel-tjr2`, `bevel-6tpi` |
| **C08** Touch, stylus and compact layout | Partial | Large buttons, multiple rows, an inside reveal strip and keyboard controls exist. There is no separate tablet posture or pen layout. [Per-bar metrics][metrics] · [Orientation and reveal][sides] · [Keyboard sessions][keyboard] | Explore touch-specific targets and posture changes only with a host signal and device tests. [Windows CE handheld manual][wce] · [Customize the Windows taskbar][w11] · [Windows 11 release overview][w11new] | Later · `bevel-599h.5`, `bevel-9ue` |
| **C09** Dock magnification and running indicators | Optional | The Dock preset centers anchored grouped icons and marks running pins. There is no hover magnification. [Layout choices][preset] · [Task button sizing][realbar] | Keep motion optional and do not resize neighboring buttons while a user is targeting them without testing. [Desktop & Dock settings][a2] · [Dash to Panel][dash] | Explore · `bevel-599h.3`, `bevel-gcd` |
| **C10** Layout editor, spacers and multiple panels | Partial | An ordered editor manages launch tools, folder stacks, status controls and spacers within two regions. The window strip and Start remain structural. Display modes share one configuration. [Toolbar schema][layout2] · [Local component host][local] · [Toolbar editor][editbar] · [Component registration][slots] | Per-display layouts, arbitrary panel construction and detached panels remain separate work. [Plasma Panel][kd] · [MATE Panel][mate] | Stage 4 · `bevel-599h.10`, `bevel-j9y4` |

### D · Desktop and workspace control

| Capability | State | Current behavior and code | Limits, next steps and references | Stage |
|---|---|---|---|---|
| **D01** Show Desktop and restore | Present (was Partial) | Show Desktop records observed minimizations, including confirmed changes from a batch that timed out. Restore skips changed, missing, new, fullscreen and other-workspace windows. Untouched windows go first, and a timed-out restore is retried once. Live commands bypass reconnect replay. [Desktop toggle][desk] · [Window state guard][request] · [Live-only commands][transport] · [Windows restore path][winrestore] · [Desktop tests][toggletest] | Keep the Start menu’s separate desktop command independent. Verify foreground behavior on real Windows. [Minimize All and Show Desktop][wdesk] · [Customize the Windows taskbar][w11] · [ShowWindow activation behavior][wshowwindow] | Stage 1 · `bevel-599h.1` |
| **D02** Momentary desktop Peek | Missing | The taskbar button can minimize and restore confirmed windows. It cannot briefly show the desktop on hover without changing their state. [Desktop toggle][desk] · [Window state guard][request] | Explore momentary Peek only where a reversible host preview exists. [Customize the Windows taskbar][w11] | Explore · `bevel-599h.1` |
| **D03** Cascade and tile | Present | The taskbar menu retains Cascade and Tile. The overview additionally applies supported arrangements to a selection. [Taskbar menus and strip][layout] · [Selected layouts][windowlayouts] · [Window picker][pick] | Preserve the distinction between all eligible windows and a user-selected set. [The Taskbar][wclassic] | Stage 3 · `bevel-599h.17` |
| **D04** Select windows across apps | Present (was Missing) | Choose windows across applications in Find or arrange windows. Controls appear on hosts that can reposition eligible windows. Group membership is independent of selection. [Window picker][pick] · [Selected layouts][windowlayouts] · [Display tests][displaytests] | Check changes to ownership, window bounds and display geometry before moving a selection. [XP multi-select][wctrl] | Stage 3 · `bevel-599h.17` |
| **D05** Undo arrangement and recall Snap groups | Partial (was Missing) | Undo and Redo use confirmed before and after frames. A partial batch preserves the confirmed moves. A retry tries untouched windows first and skips a target that times out again. Raise arranged windows returns to the eligible members of the last session-local arrangement. [Selected layouts][windowlayouts] · [Window state guard][request] · [Display tests][displaytests] | Bevel does not inspect native Snap groups or persist arbitrary saved sets across sessions. [Snap groups][w11snap] · [FancyZones][wzone] | Stage 3 · `bevel-599h.17` |
| **D06** Task View or window overview | Present (was Missing) | The window overview searches the invoking bar’s visible windows with title rows, optional previews, selection, close and activation. Open it from the menu, a shortcut or the Find button. [Window picker][pick] · [Keyboard sessions][keyboard] · [Window search][windsearch] | This is a local switcher. Native workspace and virtual desktop management remain with the OS. [GNOME overview][gn] · [Mission Control][a3] · [Multiple desktops][w10desk] | Stage 2 · `bevel-599h.15`, `bevel-gcd` |
| **D07** Current versus other workspaces | Partial | When the window provider reports other workspaces, the Spaces setting filters the projection, Start results and the overview alongside the display filter. Windows excludes cloaked windows and hides the unsupported control. [Strip projection][project] · [Taskbar view model][vm] · [Window search][windsearch] · [Win32 host][winwm] · [Platform settings tests][platgate] | Expose more desktops only through a supported source. Avoid treating missing workspace data as a definite assignment. [Multiple desktops][w10desk] · [Xfce window buttons][xf] · [IVirtualDesktopManager][wvd] | Stage 3 · `bevel-599h.9`, `bevel-tjr2` |
| **D08** Workspace pager, names and urgency | Missing | There is no pager, workspace selector or summary of urgent windows outside the current scope. [Platform data][pal] · [Platform contracts][iface] | Begin with read-only scope and counts. Add switching, creation, renaming or saved desks only when a host supports them. [ChromeOS desk button][cd] · [Plasma Panel][kd] · [i3bar workspace protocol][i3] | Later · `bevel-tjr2` |
| **D09** Move a window or assign an app to a workspace | Host-limited | The Move to Space menu is a developer-flagged experiment. Platform methods may return empty results or do nothing. [Space flag][space] · [Platform contracts][iface] · [Button menu][actions] | Keep private paths experimental. Require affirmative capabilities and verify the resulting placement. Offer host workspace management when unavailable. [IVirtualDesktopManager][wvd] · [Assign apps to Spaces][aspaces] | Explore · `bevel-44vg`, `bevel-tjr2` |
| **D10** Display-aware launch and movement | Partial (was Missing) | An arrangement targets the work area of the invoking bar. Where the projection includes a remote window, selecting it for an arrangement can bring it to that display. [Display coordinator][displaybars] · [Selected layouts][windowlayouts] · [Edge geometry][place] | A dedicated send-to-display command and an app-specific launch monitor remain future work. [DisplayFusion taskbars][df] | Stage 3 · `bevel-tjr2`, `bevel-599h.17` |

### E · Status, notifications and quick controls

| Capability | State | Current behavior and code | Limits, next steps and references | Stage |
|---|---|---|---|---|
| **E01** macOS status items | Partial | The helper discovers and forwards supported menu bar items. Mirrored images can fall back to app icons. Name and bundle filters and a switch for live icon capture take effect at restart. [Helper filters][swift] · [Core configuration][shellprog] · [Shared tray feed][feed] | Access and reliable activation still vary by macOS version, permission and item owner. Preserve access to the native menu bar. [Mac status menus and privacy indicators][amenu] · [The Taskbar][wclassic] | Stage 4 · `bevel-h32`, `bevel-7hf4`, `bevel-qcd9`, `bevel-yduf` |
| **E02** Windows third-party tray | Host-limited | Explorer and its notification area remain available by default. Behavior offers an explicit hide option. The macOS mirroring page is hidden on Windows. [Windows tray][wintray] · [Windows tray ownership][releaseguard] · [Edge geometry][place] · [Platform settings tests][platgate] | Third-party Windows icons still need discovery, naming, click routing and restart recovery. [The Taskbar][wclassic] · [Customize the Windows taskbar][w11] | Stage 4 · `bevel-2t7u`, `bevel-injy` |
| **E03** Tray overflow and sizing | Present | Each bar lays out a separate tray with inline limits, size, overflow and keyboard activation while sharing one source of items. Side bars use a compact tray. [Tray policy][trayvm] · [Shared tray feed][feed] · [Orientation and reveal][sides] | Preserve access to overflow and a fallback for items that do not fit. [XP taskbar settings][wxp] · [Plasma Panel][kd] | Stage 4 · `bevel-xpfl`, `bevel-tned` |
| **E04** Per-item visibility, order and capture policy | Partial | Quick settings offers Automatic, Priority, Overflow and Hidden by stable app owner. Unknown owners have temporary rules. Offline apps can be reset. The helper accepts exclusions and a live capture switch. [Tray rules][traypolicy] · [Quick settings][quick] · [Shared tray feed][feed] · [Helper filters][swift] | Priority affects packing. Individual icon drag order is still separate. Excluding an item from display does not isolate it from a captured strip. [Plasma Panel][kd] · [Customize the Windows taskbar][w11] · [Mac status menus and privacy indicators][amenu] | Stage 4 · `bevel-h32` |
| **E05** Clock, seconds, date and settings | Present | Choose seconds, date and 12- or 24-hour time. The clock keeps its date tooltip and time settings action. Click or use the keyboard to open the calendar. [Clock formatting][time] · [Clock actions][clock] · [Monthly calendar][cal] | Preserve locale-aware dates, midnight rollover and visibility across layouts. [Customize the Windows taskbar][w11] | Stage 1 · `bevel-599h.11` |
| **E06** Calendar and secondary clocks | Present (was Missing) | Browse the local month without calendar permissions. Arrows move by day or week, Page Up and Page Down by month, and Home returns to today. Add up to two other time zones. [Monthly calendar][cal] · [Clock formatting][time] · [Taskbar settings][onboard] · [All-theme render tests][renders] | Keep the date grid available offline and leave account events out of scope. [GNOME overview][gn] · [Plasma Panel][kd] | Stage 1 · `bevel-599h.11` |
| **E07** First-party status indicators | Partial (was Missing) | Quick settings reads output, volume, mute, network availability, power and input source where supported. The optional System button opens the panel. Reads are scoped to the open panel. [Quick settings][quick] · [Core Audio and status][maccontrols] · [Windows status][wincontrols] · [Host controls contract][statusapi] | An always-visible set of independent status indicators would need a shared event feed and deduplication against mirrored items. [Accessible taskbar navigation][wacc] · [Windows input method support][wime] · [GNOME overview][gn] · [Windows system power status][sysbattery] | Stage 4 · `bevel-599h.12` |
| **E08** Quick settings and media | Partial (was Missing) | Quick settings provides OS settings links and verified volume and mute controls where supported. Writes target the device that was read. A failed verification keeps the user informed. [Quick settings][quick] · [Host controls contract][statusapi] · [Quick setting tests][statuscheck] | Output switching, brightness and media sessions need verified providers. Leave those operations to the OS for now. [Accessible taskbar navigation][wacc] · [GNOME overview][gn] · [Windows audio endpoint volume][sysaudio] · [Apple default audio output][acoreaudio] · [Windows Settings URIs][winsettings] | Stage 4 · `bevel-599h.12` |
| **E09** Shell notices and activity history | Present (was Missing) | Bevel keeps up to 50 notices for this session. Activity covers Filer outcomes, prepared updates and connection repair. Return to a running operation, dismiss an entry or clear history. [Activity panel][historyview] · [Activity history][notices] · [Filer publisher][publication] · [Activity ownership][ledger] | Preserve the boundary around Bevel activity. System-wide notification history stays with the host. [Notification icon and balloon behavior][wball] · [Notifications and Do Not Disturb][w11nt] · [Apple notification center][aauth] | Stage 4 · `bevel-599h.14` |
| **E10** Quiet mode and focus timer | Present (was Missing) | Quiet mode persists. Focus lasts 25 minutes and can end early. Both suppress transient previews and flashing while leaving notices in Activity. [Activity history][notices] · [Activity panel][historyview] · [Activity history tests][summarytest] | Keep errors readable and session timers separate from the persistent preference. [Focus sessions][w11focus] | Stage 4 · `bevel-599h.14` |
| **E11** Call controls and sharing a window | Host-limited | The bar cannot tell which meeting owns a microphone or can accept a window for sharing. [Preview handling][prev] · [Platform contracts][iface] | Only show controls from a consenting meeting provider. Require a clear target, active-sharing indication and a way to stop. Never infer sharing from a thumbnail. [Customize the Windows taskbar][w11] · [Call sharing and mute][wmute] | Explore |
| **E12** Device removal, connectivity and power events | Host-limited | The panel reads basic network and power status independently. No device-ejection interface or device event stream is implemented. [Quick settings][quick] · [Host controls contract][statusapi] · [Core Audio and status][maccontrols] · [Windows status][wincontrols] | Keep hardware management in system settings until a reliable, reversible provider exists. [Plasma Panel][kd] | Stage 4 · `bevel-599h.12` |
| **E13** Notification privacy and sensor state | Host-limited | There is no cross-application notification listener or universal capture or microphone indicator. [Shell UX spec][spec] · [Platform data][pal] | Keep external notifications and sensor privacy under OS control. State the difference between Bevel quiet mode and system-wide Do Not Disturb. [Windows notification listener][wauth] · [Apple notification center][aauth] · [Notifications and Do Not Disturb][w11nt] · [Mac status menus and privacy indicators][amenu] | Explore |
| **E14** Touch keyboard, emoji and pen shortcuts | Missing | Input status and the host keyboard settings link exist. There are no dedicated touch keyboard, emoji or pen shortcuts. [Quick settings][quick] · [Toolbar editor][editbar] | Consider explicit launchers after validating the appropriate entry points and supported devices. [Emoji panel rollout][wemoji] · [Windows Ink Workspace][w10ink] | Later · `bevel-599h.12`, `bevel-599h.16` |

### F · Search, keyboard and accessibility

| Capability | State | Current behavior and code | Limits, next steps and references | Stage |
|---|---|---|---|---|
| **F01** Start menu, program search and Run | Present | Start includes programs, Run, session commands and local search across programs, windows and supported tabs. A prepared update shows the target version in Start. [Start menu][menu] · [Search providers][search] · [Window search][windsearch] · [Update hover][tip] | Keep the ordinary Start path usable when window or tab providers are unavailable. [Customize the Windows taskbar][w11] · [GNOME overview][gn] | Stage 2 · `bevel-599h.15` |
| **F02** Taskbar Search entry and providers | Partial | Type in Start to search apps, windows and supported tabs. The optional Find button opens window search. Filer has its own search command. [Search providers][search] · [Window search][windsearch] · [Keyboard sessions][keyboard] · [Window picker][pick] | Settings search, indexed files in Start and federated providers are separate decisions. [Customize the Windows taskbar][w11] · [GNOME overview][gn] | Stage 2 · `bevel-599h.15`, `bevel-gcd` |
| **F03** Keyboard entry and zone traversal | Present (was Partial) | Focus windows or notification area from the menu or Start. Tab changes area. Use arrows, Home, End, prefix typing, Shift+F10 and Escape. Behavior allows shortcut reassignment. [Keyboard sessions][keyboard] · [Shortcut bindings][bindings] · [Accessibility tests][keytests] | Preserve focus return on cancellation and check reserved chords when remapping. [Keyboard and pointer shortcuts][wk] · [Accessible taskbar navigation][wacc] | Stage 1 · `bevel-599h.5` |
| **F04** Numbered shortcuts and modified clicks | Present (was Missing) | Use 1 through 9 and 0 during keyboard navigation. Shift requests launch, Ctrl opens actions and Ctrl+P shows slot numbers. Ctrl+arrows move pins or cycle a group. [Keyboard sessions][keyboard] · [Pin order and gestures][lp] · [Pin settings][pinprops] | Keep these gestures local and separate from global shortcuts used by the operating system. [Keyboard and pointer shortcuts][wk] · [Cinnamon options][ci] | Stage 2 · `bevel-599h.3`, `bevel-599h.5` |
| **F05** Accessibility of high-density and transient UI | Partial | Keyboard sessions, named controls, reduced motion, fallback titles, search without capture and progress text cover much of the dense UI. [Interaction tests][ltest] · [All-theme render tests][renders] · [Window picker][pick] · [Task button sizing][realbar] | Native screen reader announcements, RTL, large text, physical high-DPI screens and motor accessibility still need device review. [Accessible taskbar navigation][wacc] | Stage 1 · `bevel-599h.5`, `bevel-599h.6` |
| **F06** Start secondary actions and native utilities | Partial | The menu exposes Task Manager, settings, layout controls, Quick settings and Activity. Filer has separate application actions. [Taskbar menus and strip][layout] · [Quick settings][quick] · [Filer destinations][dest] | Offer only well-defined system entry points. Keep administrative escalation outside ordinary shell shortcuts. [Keyboard and pointer shortcuts][wk] · [The Taskbar][wclassic] | Stage 4 · `bevel-599h.8` |
| **F07** Global shortcuts and host switchers | Host-limited | The primary owns the existing Start hotkey and routes it to the focused display. Remappable actions work inside Bevel. The menu remains a fallback without global monitoring. [Display coordinator][displaybars] · [Keyboard sessions][keyboard] · [Shortcut bindings][bindings] | Native system switchers and reserved chords stay under host control. No global interception is required for local shortcuts. [Keyboard and pointer shortcuts][wk] · [GNOME overview][gn] | Stage 1 · `bevel-599h.5` |

### G · Components and optional integrations

| Capability | State | Current behavior and code | Limits, next steps and references | Stage |
|---|---|---|---|---|
| **G01** Reusable modules and applets | Partial | Local renderers host the original clock, desktop action and stacks alongside optional toolbars and status controls. Versioned layout migration retains unknown entries. External components still have no general user-facing host. [Local component host][local] · [Component registration][slots] · [Toolbar schema][layout2] · [Toolbar editor][editbar] · [Component bus][bus] | Keep third-party applets behind a separate permission, lifecycle and resource policy. [Plasma Panel][kd] · [MATE Panel][mate] · [Waybar task list][wb] | Stage 4 · `bevel-599h.10`, `bevel-j9y4` |
| **G02** Widget board and glanceable status | Missing | Quick settings and Activity are focused panels. There is no general Widgets board. [Quick settings][quick] · [Activity panel][historyview] · [Local component host][local] | Consider a board only after a concrete provider, privacy model and user need are established. [Customize the Windows taskbar][w11] · [News and interests][w10news] | Explore · `bevel-gcd` |
| **G03** Session or workspace activity | Optional | Selected window arrangements and Bevel activity live within the current session. There is no synchronized timeline or persistent workspace shelf. [Selected layouts][windowlayouts] · [Activity history][notices] | Revisit saved sets separately from local undo and the activity log. [ChromeOS desk button][cd] · [Windows deprecations][w10retire] · [PowerToys Workspaces][powertoys] | Explore |
| **G04** Assistant, meeting, pen and news launchers | Optional | There are no hard-coded vendor buttons. Modern Windows has offered different integrations by release and device. [Component migration][comp] · [Live component filter][host] | Offer ordinary user-selected launchers, status and progress through the same contracts. Keep vendor feeds and always-on assistants out of the default profile. [Windows Ink Workspace][w10ink] · [News and interests][w10news] · [Windows 11 release overview][w11new] | Explore |
| **G05** Third-party panels and custom status modules | Optional | A transport exists but end-user extension hosting, per-instance permissions and lifecycle controls are incomplete. [Component bus][bus] · [Slot renderer][slot] · [Component design][backup] | Defer arbitrary providers until a built-in survives failure, restart and removal. Require typed state, bounded updates, revocation and no in-process foreign UI. [Waybar task list][wb] · [i3bar workspace protocol][i3] | Explore |
| **G06** Dock-only conveniences | Optional | There is no dedicated trash target, minimized-window shelf, native continuity indicator or application magnifier. [Stack grid][stacks] · [Button menu][actions] | If requested, test shortcuts to Trash, recent files or an explicit minimized-window view. Avoid destructive drop defaults or imitation of private continuity data. [Dock interactions][a1] · [Desktop & Dock settings][a2] | Explore |

## Interpretation and limits

Evidence links in the current-behavior column point to files in the local checkout. External links identify examples to learn from. The limits column distinguishes follow-up ideas from the implementation. No assumption of external API access follows from a screenshot or a host feature. In particular, [Windows document lists][wdoc] expose automatic recent and frequent categories only, [virtual desktop methods][wvd] are narrower than a full workspace manager, and [Apple’s notification API][aauth] is app-scoped. The [Windows listener][wauth] requires explicit access. Activity handles Bevel events only.

[a1]: https://support.apple.com/en-mt/guide/mac-help/-mh35859/mac
[a2]: https://support.apple.com/guide/mac-help/mchlp1119/mac
[a3]: https://support.apple.com/guide/mac-help/view-open-windows-spaces-mission-control-mh35798/mac
[aauth]: https://developer.apple.com/documentation/usernotifications/unusernotificationcenter
[acoreaudio]: https://developer.apple.com/documentation/coreaudio/kaudiohardwarepropertydefaultoutputdevice
[actions]: ../../src/Bevel.Taskbar/TaskButtonMenu.cs
[activity]: ../../src/Bevel.Taskbar/Model/ActivityCenter.cs
[amenu]: https://support.apple.com/guide/mac-help/mchlp1446/mac
[ao]: https://developer.apple.com/documentation/appkit/nsdocktile
[appact]: ../../src/Bevel.Taskbar/TaskbarView.axaml.cs
[aspaces]: https://support.apple.com/guide/mac-help/mh14112/mac
[astacks]: https://support.apple.com/guide/mac-help/use-folders-in-the-dock-mchl231f08fb/mac
[attn]: ../../src/Bevel.Taskbar/Model/TaskAttentionPolicy.cs
[backup]: ../../docs/superpowers/specs/2026-10-03-taskbar-components-design.md
[badge]: ../../src/Bevel.Taskbar/Model/TaskBadges.cs
[bindings]: ../../src/Bevel.Taskbar/TaskbarShortcuts.cs
[bridgecases]: ../../tests/Bevel.Taskbar.Tests/ShellCoreIntegrationTests.cs
[bus]: ../../src/Bevel.ComponentBus/ComponentBusServer.cs
[cache]: ../../src/Bevel.Taskbar/Model/WindowPreviewCache.cs
[cal]: ../../src/Bevel.Taskbar/ClockCalendar.cs
[cd]: https://support.google.com/chromebook/answer/14438762?hl=en
[choicecheck]: ../../tests/Bevel.Taskbar.Tests/ToolbarTests.cs
[ci]: https://raw.githubusercontent.com/linuxmint/cinnamon/master/files/usr/share/cinnamon/applets/grouped-window-list%40cinnamon.org/settings-schema.json
[clock]: ../../src/Bevel.Taskbar/ClockWidget.axaml
[comp]: ../../src/Bevel.Core/Components/TaskbarComponentsMigration.cs
[conventions]: ../../CLAUDE.md
[cs]: https://support.google.com/chromebook/answer/3113576?hl=en
[dash]: https://github.com/home-sweet-gnome/dash-to-panel/blob/master/README.md
[desk]: ../../src/Bevel.Taskbar/Model/DesktopToggle.cs
[dest]: ../../src/Bevel.Taskbar/FilerDestinations.cs
[df]: https://www.displayfusion.com/features/taskbar/
[displaybars]: ../../src/Bevel.Taskbar/TaskbarDisplays.cs
[displaytests]: ../../tests/Bevel.Taskbar.Tests/TaskbarDisplayTests.cs
[dragreveal]: ../../src/Bevel.Taskbar/FileDragReveal.cs
[dragtest]: ../../tests/Bevel.Taskbar.Tests/FileDragRevealTests.cs
[e2]: ../../docs/superpowers/plans/2026-11-18-open-beads/cards-E2-taskbar-customization.md
[editbar]: ../../src/Bevel.Taskbar/OnboardingWindow.Tools.cs
[editundo]: ../../src/Bevel.Taskbar/PropertySheetEdits.cs
[enums]: ../../src/Bevel.Core/SettingsService.cs
[feed]: ../../src/Bevel.Taskbar/Model/TrayFeed.cs
[geometry]: ../../src/Bevel.Taskbar/TaskbarWindow.cs
[geotests]: ../../tests/Bevel.Taskbar.Tests/TaskbarGroupingTests.cs
[gn]: https://help.gnome.org/gnome-help/shell-introduction.html.en
[group]: ../../src/Bevel.Taskbar/Model/TaskbarGrouping.cs
[guide]: ../../docs/user/guide.md
[historyview]: ../../src/Bevel.Taskbar/ActivityView.cs
[hk]: https://raw.githubusercontent.com/haiku/haiku/master/src/apps/deskbar/BarApp.cpp
[host]: ../../src/Bevel.Taskbar/TaskbarView.axaml.cs
[i3]: https://i3wm.org/docs/i3bar-workspace-protocol.html
[iface]: ../../src/Bevel.Pal.Abstractions/Interfaces.cs
[item]: ../../src/Bevel.Taskbar/Model/TaskItemViewModel.cs
[kd]: https://docs.kde.org/stable_kf6/en/plasma-desktop/plasma-desktop/panel.html
[keyboard]: ../../src/Bevel.Taskbar/TaskbarView.Keyboard.cs
[keytests]: ../../tests/Bevel.Taskbar.Tests/TaskbarAccessibilityTests.cs
[launch]: ../../src/Bevel.Core/TaskbarLaunchKeys.cs
[layout]: ../../src/Bevel.Taskbar/TaskbarView.axaml
[layout2]: ../../src/Bevel.Core/Components/TaskbarLayout.cs
[ledger]: ../../src/Bevel.App/ShellCore/ActivityLedger.cs
[local]: ../../src/Bevel.Taskbar/Components/ComponentBarHost.Local.cs
[lp]: ../../src/Bevel.Taskbar/TaskbarView.Pins.cs
[ltest]: ../../tests/Bevel.Taskbar.Tests/TaskbarAccessibilityTests.cs
[macTabs]: ../../src/Bevel.Pal.MacOS/TabBrowserRegistry.cs
[maccontrols]: ../../src/Bevel.Pal.MacOS/MacOSSystemControls.cs
[mate]: https://wiki.mate-desktop.org/mate-desktop/components/mate-panel/
[menu]: ../../src/Bevel.Taskbar/StartMenu.axaml
[metrics]: ../../src/Bevel.Taskbar/Components/BarGeometry.cs
[model]: ../../src/Bevel.Taskbar/Model/ShellModel.cs
[notices]: ../../src/Bevel.Taskbar/Model/ActivityCenter.Notifications.cs
[nudge]: ../../src/Bevel.Taskbar/WorkAreaMitigator.cs
[onboard]: ../../src/Bevel.Taskbar/OnboardingWindow.axaml
[pal]: ../../src/Bevel.Pal.Abstractions/Dtos.cs
[pick]: ../../src/Bevel.Taskbar/WindowPicker.cs
[pickercheck]: ../../tests/Bevel.Taskbar.Tests/WindowPickerTests.cs
[pincheck]: ../../tests/Bevel.Taskbar.Tests/PinnedAppsTests.cs
[pinprops]: ../../src/Bevel.Taskbar/OnboardingWindow.Pins.cs
[pinstart]: ../../src/Bevel.Taskbar/StartMenu.axaml.cs
[place]: ../../src/Bevel.Taskbar/TaskbarPlacement.cs
[platgate]: ../../tests/Bevel.Taskbar.Tests/SettingsPlatformGatingTests.cs
[powertoys]: https://github.com/MicrosoftDocs/windows-dev-docs/blob/docs/hub/powertoys/workspaces.md
[preset]: ../../src/Bevel.Taskbar/OnboardingWindow.Arrangements.cs
[prev]: ../../src/Bevel.Taskbar/TaskbarView.axaml.cs
[progtest]: ../../tests/Bevel.Taskbar.Tests/FileActivityTests.cs
[project]: ../../src/Bevel.Taskbar/Model/TaskbarItemsProjector.cs
[publication]: ../../src/Bevel.App/ShellCore/FilerActivityPublisher.cs
[quick]: ../../src/Bevel.Taskbar/QuickSettingsView.cs
[realbar]: ../../src/Bevel.Taskbar/TaskButton.cs
[reclick]: ../../src/Bevel.Taskbar/Model/TaskButtonClickPolicy.cs
[releaseguard]: ../../src/Bevel.Pal.Windows/WindowsDesktop.cs
[renders]: ../../tests/Bevel.Taskbar.Tests/RenderTaskbarFeaturesTest.cs
[request]: ../../src/Bevel.Pal.Abstractions/LiveWindowAction.cs
[retro]: https://github.com/dremin/RetroBar
[role]: ../../src/Bevel.App/PalSelection.cs
[rows]: ../../src/Bevel.Taskbar/TaskbarView.axaml.cs
[search]: ../../src/Bevel.Taskbar/StartMenuSearchInput.cs
[settings]: ../../src/Bevel.Core/SettingsService.cs
[shellprog]: ../../src/Bevel.App/Program.cs
[sides]: ../../src/Bevel.Taskbar/TaskbarView.Placement.cs
[slot]: ../../src/Bevel.Taskbar/Components/ComponentSlot.cs
[slots]: ../../src/Bevel.Taskbar/TaskbarView.Components.cs
[space]: ../../src/Bevel.Taskbar/TaskbarView.axaml.cs
[spec]: ../../docs/spec/07-shell-ux.md
[stacks]: ../../src/Bevel.Taskbar/StackFlyoutView.axaml
[stardock]: https://www.stardock.com/news/525564/now-on-steam-start11-v2
[statusapi]: ../../src/Bevel.Pal.Abstractions/SystemControls.cs
[statuscheck]: ../../tests/Bevel.Taskbar.Tests/QuickSettingsTests.cs
[strip]: ../../src/Bevel.Taskbar/TaskbarView.axaml
[summarytest]: ../../tests/Bevel.Taskbar.Tests/ActivityCenterTests.cs
[swift]: ../../native/helper-macos/Sources/BevelHelper/TrayServiceImpl.swift
[sysaudio]: https://learn.microsoft.com/en-us/windows/win32/api/endpointvolume/nn-endpointvolume-iaudioendpointvolume
[sysbattery]: https://learn.microsoft.com/en-us/windows/win32/api/winbase/nf-winbase-getsystempowerstatus
[tabs]: ../../src/Bevel.Taskbar/Model/TabsSearchProvider.cs
[targets]: ../../src/Bevel.Taskbar/Model/ToolbarTarget.cs
[tbmap]: ../../src/Bevel.Taskbar/CODEMAP.md
[tests2]: ../../tests/Bevel.Taskbar.Tests/PropertySheetEditsTests.cs
[time]: ../../src/Bevel.Taskbar/ClockWidget.axaml.cs
[tip]: ../../src/Bevel.Taskbar/UpdateTip.cs
[toggletest]: ../../tests/Bevel.Taskbar.Tests/ShellModelTests.cs
[toolbar]: ../../src/Bevel.Taskbar/TaskbarView.Tools.cs
[transport]: ../../src/Bevel.App/ShellCore/ShellCoreClient.cs
[traypolicy]: ../../src/Bevel.Core/TrayPolicy.cs
[trayvm]: ../../src/Bevel.Taskbar/Model/TrayViewModel.cs
[view]: ../../src/Bevel.Taskbar/TaskbarView.axaml.cs
[vm]: ../../src/Bevel.Taskbar/Model/TaskbarViewModel.cs
[w10]: https://blogs.windows.com/windows-insider/2015/01/23/january-build-now-available-to-the-windows-insider-program/
[w10desk]: https://support.microsoft.com/en-us/windows/experience/configure-multiple-desktops-in-windows
[w10ink]: https://blogs.windows.com/windowsexperience/2016/10/10/windows-10-tip-getting-started-with-the-windows-ink-workspace/
[w10news]: https://blogs.windows.com/windowsexperience/2021/04/22/personalized-content-at-a-glance-introducing-news-and-interests-on-the-windows-10-taskbar/
[w10retire]: https://learn.microsoft.com/en-us/windows/whats-new/deprecated-features/
[w10social]: https://blogs.windows.com/windowsexperience/2017/10/17/whats-new-windows-10-fall-creators-update/
[w11]: https://support.microsoft.com/en-us/windows/experience/personalization/customize-the-taskbar-in-windows
[w11dd]: https://blogs.windows.com/windows-insider/2022/02/16/announcing-windows-11-insider-preview-build-22557/
[w11end]: https://blogs.windows.com/windowsdeveloper/2023/09/26/new-experiences-designed-to-make-every-developer-more-productive-on-windows-11/
[w11focus]: https://support.microsoft.com/en-us/windows/experience/focus-stay-on-task-without-distractions-in-windows
[w11new]: https://support.microsoft.com/en-us/windows/deployment/updates-lifecycle/inside-this-update
[w11nt]: https://support.microsoft.com/en-us/windows/experience/notifications-and-do-not-disturb-in-windows
[w11pos]: https://blogs.windows.com/windows-insider/2026/05/15/improving-windows-quality-making-taskbar-and-start-more-personal/
[w11snap]: https://support.microsoft.com/en-us/windows/experience/snap-your-windows
[w2k]: https://www.informit.com/articles/article.aspx?p=411736&seqNum=163
[w31]: https://ftp.zx.net.nz/pub/archive/ftp.microsoft.com/MISC/KB/en-us/112/687.HTM
[w7]: https://learn.microsoft.com/en-us/windows/win32/shell/taskbar-extensions
[w7x]: https://learn.microsoft.com/en-us/windows/win32/uxguide/winenv-taskbar
[w8]: https://www.elktech.org/ITE/Links/WindowsTweaksGuide.pdf#page=167
[w81]: https://blogs.windows.com/windowsexperience/2013/05/30/continuing-the-windows-8-vision-with-windows-8-1/
[w81up]: https://blogs.windows.com/windowsexperience/2014/04/02/windows-8-1-update-important-refinements-to-the-windows-experience/
[w8intro]: https://blogs.windows.com/windowsexperience/2012/03/08/getting-around-in-windows-8/
[w8multi]: https://blogs.windows.com/windowsexperience/2012/12/06/eight-enthusiast-updates-in-windows-8/
[w95]: https://www.hawaii.edu/itsdocs/win/win95/
[wacc]: https://support.microsoft.com/en-us/accessibility/windows/navigate-and-explore-the-windows-taskbar
[wappbar]: https://learn.microsoft.com/en-us/windows/win32/shell/application-desktop-toolbars
[warp]: https://www.os2site.com/sw/info/books/OS2_Warp_Certification_Handbook-SG24-4869-00.pdf#page=200
[wauth]: https://learn.microsoft.com/en-us/uwp/api/windows.ui.notifications.management.usernotificationlistener?view=winrt-28000
[wb]: https://man.archlinux.org/man/waybar-wlr-taskbar.5.en
[wball]: https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shell_notifyicona
[wce]: https://cybarcode.com/sites/cy/files/manuals/teklogix/neo_px750_user_manual-windows_5_version.pdf#page=68
[wclassic]: https://learn.microsoft.com/en-us/windows/win32/shell/taskbar
[wcontracts]: https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-itaskbarlist3
[wctrl]: https://flylib.com/books/en/4.306.1.40/1/
[wdesk]: https://devblogs.microsoft.com/oldnewthing/20040527-00/?p=39153
[wdoc]: https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-iapplicationdocumentlists
[wearly]: https://guidebookgallery.org/articles/historical/microsoftdoeswindows/
[wemoji]: https://support.microsoft.com/en-us/servicing/os/windows-11/2025/03/march-25-2025-kb5053657-os-builds-22621-5126-and-22631-5126-preview
[wicons]: https://devblogs.microsoft.com/oldnewthing/20041028-00/?p=37453
[wie]: https://ftp.zx.net.nz/pub/archive/ftp.microsoft.com/MISC/KB/en-us/165/695.HTM
[wime]: https://learn.microsoft.com/en-gb/windows/apps/design/input/input-method-editor-requirements
[winTabs]: ../../src/Bevel.Pal.Windows/WindowsPal.cs
[winapps]: ../../src/Bevel.Pal.Windows/WindowsAppEnvironment.cs
[wincontrols]: ../../src/Bevel.Pal.Windows/WindowsSystemControls.cs
[windowlayouts]: ../../src/Bevel.Taskbar/Model/WindowLayouts.cs
[windsearch]: ../../src/Bevel.Taskbar/Model/WindowsSearchProvider.cs
[winhost]: ../../src/Bevel.Pal.Windows/WindowsDesktop.cs
[winrestore]: ../../src/Bevel.Pal.Windows/WindowsWindowManager.cs
[winsettings]: https://learn.microsoft.com/en-us/windows/apps/develop/launch/launch-settings-app
[wintray]: ../../src/Bevel.Pal.Windows/WindowsSystemTrayHost.cs
[winwm]: ../../src/Bevel.Pal.Windows/WindowsWindowManager.cs
[wk]: https://support.microsoft.com/en-us/accessibility/windows/keyboard-shortcuts-in-windows
[wme]: https://ftp.zx.net.nz/pub/archive/ftp.microsoft.com/MISC/KB/en-us/143/117.HTM
[wmute]: https://blogs.windows.com/windows-insider/2022/02/10/releasing-windows-11-build-22000-526-to-beta-and-release-preview-channels/
[wnt]: https://ftp.zx.net.nz/pub/Patches/ftp.microsoft.com/MISC/KB/en-us/156/366.HTM
[wnt31]: https://guidebookgallery.org/screenshots/winnt351/
[wof]: https://blogs.windows.com/windows-insider/2022/10/11/releasing-windows-11-build-22621-675-to-the-release-preview-channel/
[wover]: https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nf-shobjidl_core-itaskbarlist3-setoverlayicon
[wphone]: https://learn.microsoft.com/en-us/windows-hardware/design/device-experiences/continuum-phone
[wpol]: https://learn.microsoft.com/en-us/windows/configuration/taskbar/pinned-apps
[wql]: https://ftp.zx.net.nz/pub/Patches/ftp.microsoft.com/MISC/KB/en-us/171/206.HTM
[wserver]: https://learn.microsoft.com/en-us/windows-server/administration/server-core/what-is-server-core
[wshowwindow]: https://learn.microsoft.com/en-us/windows/win32/api/winuser/nf-winuser-showwindow
[wvd]: https://learn.microsoft.com/en-us/windows/win32/api/shobjidl_core/nn-shobjidl_core-ivirtualdesktopmanager
[wvista]: https://download.microsoft.com/download/c/7/a/c7a22018-bb70-49d5-bd64-af3749e82281/windowsguidevista.pdf#page=5
[wxp]: https://flylib.com/books/en/1.386.1.90/1/
[wzone]: https://github.com/MicrosoftDocs/windows-dev-docs/blob/docs/hub/powertoys/fancyzones.md
[xf]: https://raw.githubusercontent.com/xfce-mirror/xfce4-panel/master/plugins/tasklist/tasklist.c
[xf2]: https://raw.githubusercontent.com/xfce-mirror/xfce4-panel/master/plugins/tasklist/tasklist-widget.c
