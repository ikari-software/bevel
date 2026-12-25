# Stacks Switchover Implementation Plan — closing spec §9

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make spec §9's first clause true — *"the bar is composed from a component registry"* — by migrating the Downloads stack onto the component contract **through the third-party path**, deleting the legacy stacks UI, with **zero user-visible regression**.

**Architecture:** The bar gains the three contract capabilities the stack needs and does not have (per-instance identity, a boolean attention cue, surface input coordinates), plus the two the renderer left open (live state updates, and a scale factor reaching the component). The stack then becomes a real component that paints its own preview grid into the surface transport and receives clicks back in painted-space coordinates. Only then does the filter widen and the legacy XAML go.

**Tech Stack:** C# / .NET 10, Avalonia, NetMQ + Google.Protobuf, xUnit + Avalonia.Headless.

**Spec:** [`docs/superpowers/specs/2026-10-03-taskbar-components-design.md`](../specs/2026-10-03-taskbar-components-design.md) — §9 is the target, §2.1 forbids the shortcut, §3.3 governs the surface.

**Predecessor:** [`2026-10-04-component-renderer.md`](2026-10-04-component-renderer.md). That plan built the renderer and deliberately stopped short of this switchover; read its Task 5 scope ruling before touching the filter.

## Why this cannot take the easy route

Spec §2.1 requires the stack become a component **via the third-party path**, on the explicit grounds that doing it the easy way *"stops the contract quietly growing a privileged shortcut."* So: no privileged built-in escape hatch, no bypassing the channel, no rendering the stack's flyout as a bespoke control hung off a manifest. If the contract cannot express the stack, the contract gets extended — in the open, for everyone — which is what Tasks 1-5 do.

That the stack is a *built-in* and will therefore render its previews to a bitmap and ship them through shared memory **back into its own process** is not waste; it is the point. It proves the path a third party would use.

## Three contract decisions, made deliberately

These were judgement calls. Each is recorded with its rejected alternative so a reviewer can argue with the decision rather than guess at it.

**1. The new-item cue is a new primitive, not an overloaded badge.** `AttentionPrimitive(Key, AccessibleName)`. *Rejected:* giving `BadgePrimitive` a dot presentation when its published value is non-numeric-but-truthy. A badge is a **count**; an attention cue is **boolean**. They have different visual treatments in every skin, and the legacy dot carries its own accessible name ("New items") which a count primitive has nowhere to put. Overloading would be exactly the implicit magic this contract has avoided. Cost: one more primitive every theme must interpret — which CLAUDE.md names as the expected cost of a feature, never a reason to omit one.

**2. Per-instance accessible name and tooltip are explicit optional members on `ComponentState`**, not reserved magic keys in `Values`. *Rejected:* `$name` / `$tooltip` conventions inside the free-form dictionary. They must be **per-instance** (the folder name) and **dynamic** (a component may rename itself), which rules out manifest fields; but a reserved-prefix convention inside a dictionary whose keys are otherwise author-chosen is the same implicit magic rejected in decision 1, and would need validator rules to prevent collisions. Explicit optional members are discoverable, typed, and map cleanly onto optional proto fields.

**3. Surface input carries a position in the surface's own painted space.** `ComponentInput` gains an optional position, populated **only** for surface primitives. *Rejected:* a separate message type for surface input. The bar owns placement and scale and the component must never learn its position on the bar (§3.3), so the bar maps the pointer back into painted space before sending. **This is the subtle part and will be wrong by default:** the mapping must divide by the composite scale the component painted at, not the logical layout size, or every click resolves the wrong cell on a non-1.0 display.

## Global Constraints

- **Task tracking is `bd` (beads), never TodoWrite.** Parent: `bevel-5nx3`; closes `bevel-k3pr` (P0), `bevel-4jmz`, `bevel-me9b`, and the scale and `StateChanged` beads.
- **NEVER block the Avalonia UI thread** — no `.Result`/`.Wait()`/`.GetAwaiter().GetResult()`. `ComponentBarHost.ApplyCoreAsync` runs off-thread via `Task.Run` and builds controls only inside its single `Dispatcher.UIThread.InvokeAsync` hop.
- **Locks:** exactly one pair may be held simultaneously — `SurfaceHost._gate → SurfaceOwnership._gate`, one direction. No monitor across an `await`, across a `Dispatcher` call, or while waiting on the UI thread. `_applyGate` is a `SemaphoreSlim` deliberately and must stay one. The predecessor's whole-branch review verified all 20 monitor sites; do not break that.
- **Contract changes are implemented twice** — `LocalComponentChannel` and `RemoteComponentChannel` — and asserted by the conformance suite with **identical assertions on both legs** (§7). A conformance test that passes trivially on both paths is worse than none.
- **Bus security is not negotiable:** `ComponentBusServer.InstanceOf` must name every payload carrying an `instance_id` (an omission returns null and *silently* disables peer→instance binding — that shipped once for `InputEvent`); `ThemePush` is bar→component only; identity is checked before binding. Any new payload or field goes through the same gate, with a test proving **discrimination, not blanket dropping**.
- Theme colours via `DynamicResource` tokens, never literals. Vector-only assets; never disable antialiasing.
- Tests: xUnit + Avalonia.Headless. `[AvaloniaFact]`; theme-mutating classes share `[Collection("TaskbarTheme")]`; `ComponentBusServer` users join `[Collection("NetMQ")]`.
- **Measured baseline:** full solution **1510 passed, 1 failed, 2 skipped**. The failure is `Bevel.Core.Tests.SymlinkCopyTest` (needs a Windows create-symlink privilege); `SettingsServiceSqliteTests.Concurrent_readers_and_writers_never_hit_database_is_locked` is load-dependent and passes in isolation. Neither is yours. Per-project: `Bevel.Taskbar.Tests` 662, `Bevel.UI.Tests` 80, `Bevel.ComponentBus.Tests` 15.
- Build: `dotnet build Bevel.sln -clp:ErrorsOnly`. Conventional commits. **Explicit `git add <paths>` only** — never `git add -A`; never stage `.beads/issues.jsonl` or `docs/superpowers/`.
- **Run the mutation before writing the sentence that claims it.** Three reports in the predecessor plan asserted coverage that did not exist; each was caught by deleting a line and watching the suite stay green.

## Review Focus

Five conditions this plan's changes imply that no happy path exercises.

1. **A component publishing state faster than the UI thread drains it** — live updates must coalesce like the frame path does, or a per-second clock floods the dispatcher. — Task 1.
2. **A state arriving with `Inert: true` after the slot is live** — the slot must move to its placeholder, which today only happens at apply time. — Task 1.
3. **A surface click on a non-1.0 scale display** — must resolve the same cell it resolves at 1.0, or every HiDPI user clicks the wrong file. — Task 5.
4. **A component that publishes no accessible name** — the slot must fall back to the manifest's `DisplayName` rather than announcing empty. — Task 2.
5. **The stack's folder becoming unreadable while live** (deleted, permissions revoked) — the component must degrade to an honest empty grid rather than throwing on the bus poller thread. — Task 6.

---

## File Structure

| File | Responsibility |
|---|---|
| **Modify** `src/Bevel.Taskbar/Components/ComponentBarHost.cs` | Subscribes `StateChanged`; re-renders in place; maps and forwards surface coordinates; pushes scale |
| **Create** `src/Bevel.Taskbar/Components/SlotRenderTargets.cs` | Per-slot map from primitive key to the control rendering it, so updates are in-place rather than rebuilds |
| **Modify** `src/Bevel.Core/Components/ComponentPrimitive.cs` | Adds `AttentionPrimitive` |
| **Modify** `src/Bevel.Taskbar/Components/IComponentChannel.cs` | `ComponentState` gains accessible name + tooltip; `ComponentInput` gains an optional position |
| **Modify** `proto/components/bevel.components.v1.proto` | Optional fields on `StatePublish` and `InputEvent`; scale on `ThemePush` |
| **Create** `src/Bevel.Taskbar/Components/StackComponent.cs` | The stack as a real component: publishes state, paints its preview grid, handles input |
| **Modify** `src/Bevel.Taskbar/TaskbarView.axaml` | Legacy stacks `ItemsControl` deleted (Task 7 only) |

---

### Task 1: Live state — a rendered component must update

**Closes `bevel-4jmz`.** Nothing subscribes to `IComponentChannel.StateChanged`, so every value-bearing primitive is frozen at the state `ConnectAsync` returned. Labels never change, badges never change. The renderer resolves `state.Values[primitive.Key]` correctly — it is simply never asked a second time.

**Files:** Create `src/Bevel.Taskbar/Components/SlotRenderTargets.cs`; modify `ComponentBarHost.cs`, `PrimitiveRenderer.cs`; test `tests/Bevel.Taskbar.Tests/ComponentLiveStateTests.cs`.

**Interfaces:**
- Produces: `SlotRenderTargets` mapping `(instanceId, primitiveKey) → Control`, populated as `PrimitiveRenderer` builds each primitive; `ComponentBarHost.OnStateChanged(ComponentState)`.

**Do not rebuild the slot.** A rebuild discards focus, an open flyout, and the surface `Image` the slot owns, and churns controls on every clock tick. Update in place: look up the control for each published key and set its value.

- [ ] **Step 1: Write the failing tests**

In `ComponentLiveStateTests.cs`, with a channel double that can publish on demand:
1. A label updates when its component publishes a new value for its key.
2. A badge's visibility and count follow published values, including dropping back to hidden at zero.
3. A key with no corresponding primitive is ignored rather than throwing.
4. **Review Focus 1:** 200 states published before the dispatcher drains result in far fewer than 200 re-renders, and the final rendered value is the **last** published one — not an earlier one.
5. **Review Focus 2:** a state with `Inert: true` moves the slot to its placeholder, and the placeholder is the same visible, focusable one `ComponentSlot.Inert` produces.
6. A state published **off the UI thread** is applied without a cross-thread exception. Drive this with a real thread, not `Task.Run` from a UI-thread context — the predecessor plan shipped tests that named a race and never ran one.
7. After the host is disposed, a late publish changes nothing and does not throw.

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj --filter ComponentLiveStateTests`
Expected: FAIL — no subscriber exists. Record which assertion failed first.

- [ ] **Step 3: Record render targets as primitives are built**

`PrimitiveRenderer` already attaches an input sink per primitive via an attached property; use the same mechanism to record the rendered control against its key. Keep the renderer pure — it should populate a map it is handed, not own one.

- [ ] **Step 4: Subscribe and apply in place**

In `ComponentBarHost`, subscribe each channel's `StateChanged` at the same point `FrameReady` is wired, and unsubscribe in the shared teardown helper that already does `FrameReady -=` before disposing. **Copy the frame path's discipline exactly** — it solved this shape already: marshal to the UI thread, coalesce to at most one pending update per instance, and have the queued job read the newest state rather than a captured one.

- [ ] **Step 5: Run the tests, then mutate**

Run the filter, then delete the coalescing and confirm test 4 fails; restore. Report the observed failure.

- [ ] **Step 6: Commit**

```bash
git add src/Bevel.Taskbar/Components/SlotRenderTargets.cs src/Bevel.Taskbar/Components/ComponentBarHost.cs src/Bevel.Taskbar/Components/PrimitiveRenderer.cs tests/Bevel.Taskbar.Tests/ComponentLiveStateTests.cs
git commit -m "feat(components): apply published state to a live slot in place"
```

---

### Task 2: Per-instance accessible name and tooltip

**Contract decision 2.** `ComponentSlot.Live` currently sets the slot's automation name to `type.DisplayName`, so every stack announces as "Folder stack" — the exact defect `bevel-k3pr` named.

**Files:** modify `IComponentChannel.cs`, `LocalComponentChannel.cs`, `RemoteComponentChannel.cs`, `ComponentSlot.cs`, `proto/components/bevel.components.v1.proto`; tests in `ComponentConformanceTests.cs`, `TaskbarAccessibilityTests.cs`.

**Interfaces:**
- `ComponentState(string InstanceId, IReadOnlyDictionary<string,string> Values, bool Inert, string? AccessibleName = null, string? Tooltip = null)` — optional, so every existing construction site keeps compiling.
- `StatePublish` gains two `optional string` fields. Keep field numbers stable and additive.

- [ ] **Step 1: Write the failing tests**

1. A slot announces the component's published `AccessibleName`.
2. **Review Focus 4:** with none published, it falls back to the manifest's `DisplayName` — never empty, never the raw reverse-DNS `typeId` (a screen reader should not read `run.bevel.stack` aloud).
3. The tooltip follows `Tooltip`, and is absent rather than empty when unpublished.
4. A *later* state updates both (this depends on Task 1).
5. **Conformance, identical on both legs:** a component publishing a name has it observable through the local path and the remote path alike.

- [ ] **Step 2: Run to verify they fail** · **Step 3: Implement** · **Step 4: Run**

Implement the record change, the proto fields, both channel paths, and `ComponentSlot.Live`'s use of them. Regenerate protos the way the repo already does; do not hand-edit generated code.

- [ ] **Step 5: Commit**

```bash
git commit -m "feat(components): a component publishes its own accessible name and tooltip"
```

---

### Task 3: `AttentionPrimitive` — a boolean cue, themed in every skin

**Contract decision 1.** The legacy stack draws a 6px dot on `HasNew` with the accessible name "New items". The vocabulary has no boolean cue.

**Files:** modify `ComponentPrimitive.cs`, `ManifestValidator.cs`, `PrimitiveRenderer.cs`; create `src/Bevel.Taskbar/TaskAttention.axaml` and include it from `TaskbarView.axaml`; tests in `PrimitiveRendererTests.cs`, `ManifestValidatorTests.cs`.

**Where theming actually lives — verified against source, and an earlier draft of this task got it wrong.** This does **not** mean editing `Bevel.Themes.Win2000` and `Bevel.Themes.Luna`. The established idiom for a taskbar-local control is a **single** `ControlTheme` in `src/Bevel.Taskbar/`, bound entirely to theme tokens, included via `ResourceInclude` in `TaskbarView.axaml`. `src/Bevel.Taskbar/TaskBadge.axaml` is the worked example — **read it first and follow it**, including its reasoning:

- *"All colour comes from theme tokens, never a hardcoded macOS red: the fill is the active skin's SELECTION colour and the text its selection foreground, so the pill is the Win2000 scheme's highlight under Win2000, the variant's blue/olive/silver under Luna — and both runtime recolor engines (ColorSchemeService via SchemeAliases, LunaVariantService) already own these two keys, so it follows a live scheme/variant switch with nothing extra to `Clear()`."*

That is why one theme suffices and why it is the *right* answer rather than a shortcut: the token indirection is what makes it correct under both skins and under a live colourway re-hue. Use `Bevel.Brush.Highlight` for the cue's fill for the same reason the badge does — it is already owned by both recolour engines.

Two further details worth copying from `TaskBadge.axaml`: geometry is **code-drawn and antialiased as Avalonia draws it by default** (a 14px shape with AA off would be a mess, and CLAUDE.md forbids disabling it anyway), and it deliberately does **not** set `FontSize`/fixed size so it scales with the bar. The legacy dot this replaces is a 6px `Ellipse` filled `#2E86D8` with a white stroke — a hardcoded blue that must **not** survive into the component path.

**Interfaces:**
- `public sealed record AttentionPrimitive(string Key, string AccessibleName) : ComponentPrimitive(Key);`
- Visible when `state.Values[key]` parses as a truthy flag; hidden otherwise. Define "truthy" **once**, explicitly, and document it — do not scatter `== "true"` comparisons.

**It must carry an accessible name**, like `SurfacePrimitive` does, and the validator must reject an empty one. A purely visual cue is invisible to assistive technology, and the legacy dot it replaces *has* a text alternative today — losing that would be an accessibility regression dressed as a feature.

**Both skins get a real interpretation for free, via tokens** — which is the point of the single-ControlTheme idiom above, not an excuse to skip design work. CLAUDE.md is explicit that absence of 1999 precedent increases the design work rather than shrinking scope, so the SHAPE is still yours to design: decide what an attention cue looks like in a bar that already draws a count as a pill, and say why. What you must not do is hardcode a colour or author two divergent themes.

- [ ] **Step 1: Write the failing tests** — renders when truthy; hidden when not; hidden (not thrown) on an unparseable value; carries its accessible name; validator rejects an empty name; renders under **both** themes with its brush resolved from a `DynamicResource`, not a literal.
- [ ] **Step 2: Run to verify they fail** · **Step 3: Implement** · **Step 4: Run**
- [ ] **Step 5: Commit** — `feat(components): an attention primitive, themed in Win2000 and Luna`

---

### Task 4: The bar tells a component the scale it paints at

**Closes the scale bead.** §3.3 rule 3 says the bar owns placement **and scale**; no scale reaches a component today, and `SurfaceHost.CreateView` hardcodes 96 dpi. A surface painted at 1x on a 150% display is soft where every other bar element is crisp — conspicuous in a shell whose north star is vector assets and never-disabled antialiasing.

**Files:** modify `proto/.../bevel.components.v1.proto`, `IComponentChannel.cs`, both channels, `ComponentBarHost.cs`, `SurfaceHost.cs`; tests in `ComponentConformanceTests.cs`, `SurfaceHostTests.cs`.

Extend the existing theme push rather than adding a message: it already fans out on every theme and colourway change, and a scale change is the same class of event — "repaint, the world changed under you". Rename it in the contract to reflect that it carries presentation context, or document plainly why the name stays.

**`SurfaceHost` must build its `WriteableBitmap` at the real scale**, with the surface's declared intrinsic size staying **logical**: the component paints `intrinsic × scale` device pixels, the bar lays out `intrinsic` logical units. `SurfaceFrameBuffer`'s header already carries per-buffer width and height, so the transport needs no change — only the signalling.

- [ ] **Step 1: Write the failing tests** — a component receives the scale on connect *and* on change (note the late-joiner hole: pushing only on change leaves a component that connects afterwards with nothing); the bitmap is created at `intrinsic × scale`; a frame at the wrong device size is refused; conformance asserts it identically on both legs.
- [ ] **Step 2-4** as usual.
- [ ] **Step 5: Commit** — `feat(components): the bar pushes its composite scale to each component`

---

### Task 5: Surface input coordinates

**Closes `bevel-me9b`.** `ComponentInput(InstanceId, PrimitiveKey, Kind)` identifies *which* primitive, never *where*. For a 320×98 preview grid the bar can only say "the previews surface was tapped" — never which of up to 16 items.

**Files:** modify `IComponentChannel.cs`, both channels, `proto/...`, `PrimitiveRenderer.cs`, `ComponentBarHost.cs`; tests in `ComponentConformanceTests.cs`, `ComponentBusAuthTests.cs`, `PrimitiveRendererTests.cs`.

**Interfaces:**
- `ComponentInput(string InstanceId, string PrimitiveKey, string Kind, SurfacePoint? Position = null)` with `public readonly record struct SurfacePoint(int X, int Y);`
- Populated **only** for surface primitives; null for every other.

**The mapping is the part that will be wrong by default.** Take the pointer position relative to the surface's `Image`, then convert into the **painted** space the component rendered at — which means dividing by the layout size and multiplying by the painted device size, *not* assuming they match. **Review Focus 3** exists for exactly this: a click at the same visual spot must resolve the same cell at 1.0 and at 2.0 scale.

A surface becomes interactive again as a result (it was deliberately non-interactive in the predecessor plan precisely because coordinates were missing). It therefore needs keyboard access too — decide how a keyboard user reaches a cell and say what you chose; "mouse only" is not acceptable for a shipped affordance.

**Security:** the new field rides `InputEvent`, which already carries `instance_id` and is already in `InstanceOf`. Add a test that a peer cannot send input for an instance it did not claim, **proving discrimination** — a legitimate input of the same type still arrives.

- [ ] **Step 1-5** in the usual shape; the scale test is the one that matters.
- [ ] Commit — `feat(components): surface input carries a position in painted space`

---

### Task 6: The stack becomes a real component

**Files:** create `src/Bevel.Taskbar/Components/StackComponent.cs`; modify `StackComponentManifest.cs`; tests in `tests/Bevel.Taskbar.Tests/StackComponentTests.cs`.

The component owns a `StackViewModel` per instance (`StackViewModel` already exposes `Name`, `HasNew`, `Items` with `PreviewSource`/`HasContentPreview`, `OpenFolderCommand`, `RefreshAsync`) and:

1. **Publishes state:** `AccessibleName` = folder name, `Tooltip` = folder name, an attention value from `HasNew`, and re-publishes when the folder changes. This is why Task 1 comes first.
2. **Paints the preview grid** into its `SurfaceFrameBuffer` at the pushed scale, via `RenderTargetBitmap` over the existing preview controls — `ToolbarIcons.cs:120` and `Bevel.IconPreview` are the worked examples of that technique in this repo. Reuse `StackFlyoutView`'s visual tree rather than re-implementing thumbnails.
3. **Handles input:** a surface tap resolves a cell from its painted-space position and opens that file; the "Open folder" row runs `OpenFolderCommand`.
4. **Declares the full tree** in the manifest: glyph, attention cue, flyout containing the previews surface **and** an "Open folder" row.

**Review Focus 5:** if the folder is deleted or becomes unreadable while live, publish an honest empty grid — never throw on the bus poller thread, which under §6 must not take the bar down.

- [ ] Steps in the usual shape. The acceptance test: construct the component, let it publish, and assert the surface receives a frame whose pixels are not uniformly background — a blank grid passes every structural assertion.
- [ ] Commit — `feat(taskbar): the Downloads stack as a real component`

---

### Task 6b: the metadata channel the stack proved missing

**Closes `bevel-gfsi`, `bevel-pka3` and `bevel-kn5g`. All three required before Task 7.** Task 6 built the stack as a real component and, in doing so, discovered three things the contract cannot express. Spec §2.1 is explicit about what that obliges: *"If the stack cannot be expressed as a third-party component, the contract is wrong."* Filing them is not the permitted response.

**Message A — bar→component slot assignment (`bevel-gfsi`), and this is the §2.1 one.** `FrameReady` requires the component to name its shared-memory slot; `SurfaceHost.CreateView` assigns that slot **bar-side**; `SurfaceOwnership.Assign` is a bar-private monotonic counter derivable from nothing a component knows; and `TryAcceptFrame` refuses any other value. No message carries it back. The built-in stack works around this with an injected `Func<string,uint?>` over the bar's own `SurfaceHost` plus a bounded wait — **an option no third-party process has, which makes the surface primitive built-in-only today.** A reviewer judged this the privileged shortcut §2.1 forbids, on the grounds that §5.1 licenses in-process *binding* so the operative test is capability parity rather than process boundary.

**The gap is ordering as well as absence.** The connect-time push fires *before* `CreateView` assigns the slot, so adding a `slot` field to the existing push would not work unchanged — the contract needs the field **and** a post-`CreateView` delivery. That ordering is exactly what the 500 ms bounded wait is papering over, so removing the wait is the test that the fix is real.

Fold in the region-naming question deferred in `SurfaceFrameBuffer`'s doc: both are "how does a component find its own region/slot", and both want this same message. Resolve them together or the next person solves half of it again.

**Message C — component→bar intrinsic size change (`bevel-kn5g`).** The painter emits a fixed 316x396 even for two files, where the legacy flyout auto-sized. The bar sizes BOTH the `WriteableBitmap` and the `Image`'s logical footprint from the manifest's declared intrinsic size, and `SurfaceFrameReader` refuses any other size by design, so a shorter frame is impossible. Every alternative within the current contract is worse: painting only the occupied rows leaves the identical empty region, centring splits the empty space, and a one-row surface with paging hides 12 of 16 files behind navigation the bar cannot drive and the component cannot draw a themed scrollbar for. Regression scope is folders under roughly 13 items — i.e. most of them.

Spec reading, which matters because it looks like a §3.3 violation and is not: §3.3's "never positions itself" governs **layout and placement**. Reporting content size is not placement, and `SurfaceHost` already holds most of the machinery.

**These three are one missing channel, not three features — design them together.** A is bar→component; B and C are component→bar; all three are "tell the other side something about this instance that is not state, not input, and not pixels". Three ad-hoc messages would be the contract growing by accretion, which is how it ends up with the inconsistencies this plan has spent six tasks discovering. Decide whether one envelope with a discriminated payload serves all three, and say why if you conclude it does not.

**Message B — component→bar flyout dismissal (`bevel-pka3`).**

**The defect.** The legacy stack's flyout closes itself when a file is opened: `StackFileViewModel` raises `Opened` and `StackFlyoutView`'s host dismisses the popup. A component has no equivalent. The **bar** owns the `Flyout` (`PrimitiveRenderer` builds it), and nothing in `ComponentState`, `ComponentInput` or any bus message lets a component say "close the flyout you opened for me". So after Task 7, clicking a thumbnail opens the file and **leaves the flyout open** — worse than the legacy behaviour it replaces, and a direct violation of `bevel-5nx3`'s "no user-visible regression" acceptance criterion.

**Files:** modify `src/Bevel.Taskbar/Components/IComponentChannel.cs`, both channel implementations, `proto/components/bevel.components.v1.proto`, `src/Bevel.Taskbar/Components/PrimitiveRenderer.cs`, `src/Bevel.Taskbar/Components/ComponentBarHost.cs`, `StackComponent.cs`; tests in `ComponentConformanceTests.cs`, `PrimitiveRendererFlyoutTests.cs`, `StackComponentTests.cs`.

**Pick the shape deliberately; the obvious one is probably wrong.** Three candidates:

1. **An implicit rule in `PrimitiveRenderer`: a surface tap dismisses the enclosing flyout.** Cheapest, no contract change — and wrong, because it is a policy the *bar* invents on the component's behalf. A component whose surface is a palette, a scrubber, or anything you interact with repeatedly would have its flyout yanked shut on every tap, with no way to opt out. The bar does not know which taps are terminal.
2. **A reserved value in `ComponentState`.** Avoid, for the reason decision 2 of this plan already rejected reserved keys in `Values`: implicit magic inside an author-keyed dictionary, needing validator rules to prevent collisions. It also abuses *state* (a description of what is) to carry a *command* (do this once), so a re-publish or a late-joining subscriber could re-trigger it.
3. **An explicit bar-ward message — the recommended shape.** A component asks the bar to dismiss the flyout it owns for that instance. It is a command, modelled as one; it is per-instance, so it rides the existing peer→instance binding; and it leaves the bar free to refuse (a flyout that is not open, an instance that is not live).

**Direction matters and is the security-relevant part.** Every existing component→bar message carries `instance_id` and passes through `ComponentBusServer.InstanceOf`'s binding check — **your new message must appear in that switch**. An omission there returns null and *silently* disables binding for that payload type; that exact bug shipped once for `InputEvent`. Conversely `ThemePush` is bar→component only and is dropped by `PayloadCase` *before* the binding check because it structurally cannot be validated. Your message is component→bar, so it belongs in `InstanceOf`, and a peer must not be able to dismiss **another instance's** flyout.

- [ ] **Step 1: Write the failing tests**
  1. A component requesting dismissal closes the flyout the bar opened for it.
  2. A request for an instance whose flyout is not open is a no-op, not a throw.
  3. **Discrimination, not blanket dropping:** a peer cannot dismiss another instance's flyout, **and** a legitimate dismissal of its own still works — in the same test or an adjacent one.
  4. Conformance: identical assertions on **both** channel legs (§7), using the `LastPushed`/`LastInput` capture pattern already established for exactly this.
  5. The stack: a positioned surface tap opens the file **and** dismisses the flyout — the parity behaviour this task exists for. Assert both, since asserting only the open leaves the regression uncaught.
- [ ] **Step 2: Run to verify they fail**, and record which assertion fails first.
- [ ] **Step 3: Implement**, additively in the proto with stable field numbers via the existing MSBuild `<Protobuf>` pipeline.
- [ ] **Step 4: Run, then mutate** — remove the `InstanceOf` arm and confirm the discrimination test fails; remove the dismissal call and confirm the stack parity test fails.
- [ ] **Step 5: Commit** — `feat(components): a component can ask the bar to dismiss its flyout`

### Task 7: Switch over

**Only after Tasks 1-6 are green.** This is the task that makes §9's first clause true and closes `bevel-k3pr`.

- [ ] **Step 1: Harvest a before-image.** Render the legacy stacks region and save it. You are about to delete the thing that produces it, and the comparison in Step 4 is the whole safety net.
- [ ] **Step 2: Widen `ApplyComponentRegion`'s filter to `TaskbarComponentTypes.Stack`.**
- [ ] **Step 3: Delete the legacy stacks `ItemsControl`** from `TaskbarView.axaml`, and restore `TaskbarViewModel`'s `StacksViewModel` construction and `TaskbarViewModelSubscriptionOrderTests` to match (`bevel-3yf7` covers removing the machinery entirely; do not do that here).
- [ ] **Step 4: Prove no regression, by image and by assertion.** Harvest the composed region and compare against Step 1's: folder icon present, new-item dot present when `HasNew`, per-folder accessible name, preview grid with real thumbnails, "Open folder" row. **Look at both images yourself** and attach both paths. A pixel count passes on a glyph in the wrong place.
- [ ] **Step 5: Re-harvest `site/shots/stack-grid.png`** from the new path. CLAUDE.md requires the landing page's screenshots be real renders of what ships, and that page currently advertises this flyout with a caption about "real thumbnails, with an honest type icon where there is no preview" — which must remain literally true.
- [ ] **Step 6:** `dotnet test Bevel.sln` — only the documented pre-existing failures.
- [ ] **Step 7: Commit** — `feat(taskbar): compose the stacks region from the component registry`

---

## Deferred, with reasons

| Deferred | Why |
|---|---|
| Migrating Tasks, Tray, Clock, Start to components | §9's *"adding a taskbar feature means adding a component"* is proven by one real migration through the contract; the rest is mechanical repetition and belongs to later sub-projects. |
| `StacksViewModel` machinery removal (`bevel-3yf7`) | Task 7 disconnects its last consumer; deleting it is a separate, purely subtractive change. |
| The component **launcher** (out-of-process components) | Sub-project 2. The stack proves the contract in-process first; the conformance suite already asserts both channel paths. |
| Bus security hardening | `ComponentBusServer` is still not constructed in production. All of it must close before the first `BindLoopback()` in a release. |
| `ManifestValidator` hardening (`bevel-dmox`) | Unknown subtypes, nesting depth, cycles — one pass, triggered by manifests loading from disk, which this plan does not add. |
