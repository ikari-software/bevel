# Component Renderer Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Render the primitive vocabulary the component contract already specifies — including arbitrary bitmap streaming via `surface` — so a manifest-declared component actually appears on the bar, proven end-to-end through the production entry point.

**Explicitly NOT in scope:** replacing the legacy stacks UI with the component path. That needs contract additions the renderer does not supply (a per-instance accessible name, a boolean attention cue, a declared "Open folder" affordance) plus something that actually paints the preview surface. Attempting it here would re-ship the regression `bevel-k3pr` exists to close. See Task 5's scope ruling; the switchover is `bevel-5nx3`.

**Architecture:** `ComponentSlot` walks `ComponentManifest.View` and builds one themed Avalonia control per primitive, binding values from `ComponentState.Values` by primitive key. `surface` regions are `Image`s whose pixels arrive through the existing `MmfBgraPool` shared-memory transport, notified by a `FrameReady` envelope. Theme and colourway changes push tokens to the component and bump a revision it repaints against. Input is forwarded back as a semantic `ComponentInput`.

**Tech Stack:** C# / .NET 10, Avalonia, NetMQ + Google.Protobuf, xUnit + Avalonia.Headless.

**Spec:** [`docs/superpowers/specs/2026-10-03-taskbar-components-design.md`](../specs/2026-10-03-taskbar-components-design.md) — §3.3 is the authority for this plan.

## Why this plan exists, stated accurately

Sub-project 1 (PR #3) built the contract, both channel paths, the bus, persistence and the bar host — and left `ComponentSlot.Live` rendering `new Button { Content = state.Values.First().Value }`. Nothing read `ComponentManifest.View`, so the whole vocabulary was declarable, validated, and discarded.

A review of that branch concluded the stack *could not* be expressed through the contract, because `StackFlyoutView` is a bespoke control. **That was wrong and was accepted without checking the spec.** §3.3 says a component may be *"entirely bar-rendered, entirely a surface, or — the useful case — a surface for the one thing that needs arbitrary pixels with ordinary primitives for its label, tooltip and flyout."* Bitmap streaming was always in the design, as a primitive rather than a parallel mode. `StackComponentManifest` already declares `GlyphPrimitive("icon","folder")` plus `FlyoutPrimitive("grid", [SurfacePrimitive("previews", 320, 98, …)])` — a themed flyout containing a component-painted region, which *is* the preview grid.

So the contract is not insufficient. It is unimplemented. The lesson carried into this plan: **a claim about design intent gets checked against the design, not against the artefact that happens to exist.**

## Global Constraints

- **Task tracking is `bd` (beads), never TodoWrite.** Parent: `bevel-g7wa` (frame/theme seam) and the renderer bead.
- **NEVER block the Avalonia UI thread** — no `.Result`/`.Wait()`/`.GetAwaiter().GetResult()`, no inline I/O in handlers. `ComponentBarHost.ApplyAsync` runs off-thread via `Task.Run`; **all control construction happens inside the `Dispatcher.UIThread.InvokeAsync` hop, from `Func<ComponentSlot>` plans.** Building a control on a pool thread throws "Call from invalid thread" — this already shipped once as a crash-on-first-launch.
- **Vector-only assets for primitives.** `GlyphPrimitive` resolves through `Glyphs.Icon(size, IconKey)`; never a bitmap, never disabled antialiasing. The ONE exception is `SurfacePrimitive`, whose whole purpose is component-supplied pixels — and even then the bar owns its placement and scale.
- **Theme colours via `DynamicResource` tokens, never literals.**
- Every type crossing `System.Text.Json` goes through a source-generated `JsonSerializerContext`.
- Package versions are centrally managed; a `PackageReference` never carries a `Version`.
- Tests: xUnit + Avalonia.Headless. `[AvaloniaFact]`; theme/resource-mutating classes share `[Collection("TaskbarTheme")]`; any class creating a `ComponentBusServer` joins `[Collection("NetMQ")]` (one `NetMqAssemblyFixture` per assembly, already present in both test projects).
- Build: `dotnet build Bevel.sln -clp:ErrorsOnly`. Conventional commits. Do NOT commit `.beads/issues.jsonl` or `bin/`/`obj/`.
- **Measured baseline:** 1411 passed, 1 failed — `SymlinkCopyTest` needs the Windows create-symlink privilege and predates all of this. `SettingsServiceSqliteTests.Concurrent_readers_and_writers_never_hit_database_is_locked` is load-dependent and passes in isolation. Neither is yours.
- **Machine-config gap — work around, do NOT persist:** the global `nuget.config` has an empty package-source list, so restore may need `--source https://api.nuget.org/v3/index.json`.

## Review Focus

Five conditions the spec implies that no happy path exercises. Each gets a test in the task that owns the code.

1. **A manifest whose `view` references a primitive key absent from `ComponentState.Values`** — a label or badge with no published value must render its declared default or empty, never throw or show "null". — Task 1.
2. **A `surface` whose component never publishes a frame, or publishes one larger than `MmfBgraPool.MaxBgraBytes`** — the slot must show its themed placeholder at the declared intrinsic size rather than collapsing to zero or tearing the bar's layout. — Task 3.
3. **A frame arriving for a slot after its component was marked inert** — already refused by `SurfaceHost.TryAcceptFrame`; the renderer must also not paint it, and must not keep the last image on screen (a stale image is indistinguishable from a working component). — Task 3.
4. **A theme switch while a surface has no live component** — the revision bumps, nobody repaints, and the bar must not blank the region or throw. — Task 4.
5. **A glyph whose `glyphId` maps to no known `SemanticId`** — a third party will typo one; it must fall back to a visible generic icon, not an empty hole. — Task 1.

---

## File Structure

| File | Responsibility |
|---|---|
| **Create** `src/Bevel.Taskbar/Components/PrimitiveRenderer.cs` | Walks a `ComponentPrimitive` tree into controls; the one place the vocabulary is interpreted |
| **Create** `src/Bevel.Taskbar/Components/SurfaceFrameReader.cs` | Reads a published BGRA frame out of `MmfBgraPool` into a `WriteableBitmap` |
| **Modify** `src/Bevel.Taskbar/Components/ComponentSlot.cs` | `Live` delegates to `PrimitiveRenderer`; wires input to `SendAsync` |
| **Modify** `src/Bevel.Taskbar/Components/IComponentChannel.cs` | Adds the frame and theme members the surface path needs |
| **Modify** `src/Bevel.Taskbar/Components/LocalComponentChannel.cs`, `RemoteComponentChannel.cs` | Implement those members; remote dispatches `FrameReady`/`ThemePush`/`Heartbeat` |
| **Modify** `src/Bevel.Taskbar/Components/ComponentBarHost.cs` | Routes frames to `SurfaceHost`, pushes theme on switch, forwards input |
| **Modify** `src/Bevel.Taskbar/Components/SurfaceHost.cs` | Hands out the `WriteableBitmap` a slot paints into |
| **Modify** `src/Bevel.Taskbar/TaskbarView.axaml.cs` | Comment only. The filter deliberately stays empty until `bevel-5nx3`: a stock install already yields one Stack instance, so widening it while the legacy block remains would render the stack twice |

---

### Task 1: Render glyph, label, badge and separator, and forward input

**Files:**
- Create: `src/Bevel.Taskbar/Components/PrimitiveRenderer.cs`
- Modify: `src/Bevel.Taskbar/Components/ComponentSlot.cs`
- Test: `tests/Bevel.Taskbar.Tests/PrimitiveRendererTests.cs`

**Interfaces:**
- Consumes: `ComponentPrimitive` + `GlyphPrimitive(Key, GlyphId)`, `LabelPrimitive(Key, Text)`, `BadgePrimitive(Key, Count)`, `SeparatorPrimitive(Key)`, `FlyoutPrimitive(Key, Children)`, `SurfacePrimitive(Key, IntrinsicWidth, IntrinsicHeight, AccessibleName, AccessibleRole)` (all `Bevel.Core.Components`); `ComponentState(InstanceId, Values, Inert)`; `ComponentInput(InstanceId, PrimitiveKey, Kind)`; `Glyphs.Icon(int size, IconKey key)` and `IconKey(string? SemanticId, string? NativeRef, int Size)` from `Bevel.Core.Vfs`.
- Produces: `PrimitiveRenderer.Render(ComponentPrimitive primitive, ComponentState state, int glyphSize, Action<string, string> onInput) → Control`, and `PrimitiveRenderer.RenderAll(IReadOnlyList<ComponentPrimitive>, ComponentState, int, Action<string,string>) → Control` (a horizontal `StackPanel`). `onInput` receives `(primitiveKey, kind)`.

**How values bind.** A primitive's *declared* content is its fallback; the live value comes from `state.Values[primitive.Key]` when present. So `LabelPrimitive("time", "Time")` shows `state.Values["time"]` if published, else `"Time"`. That is what makes a manifest declarative and a component's state the thing that changes.

- [ ] **Step 1: Write the failing tests**

Create `tests/Bevel.Taskbar.Tests/PrimitiveRendererTests.cs`:

```csharp
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The one place the primitive vocabulary is interpreted. Spec §3.3: a component declares a tree of
/// Bevel-provided primitives and the BAR renders them, so a theme switch recolours a third-party
/// component for free. Before this existed, every primitive was declarable, validated, and discarded.
/// </summary>
[Collection("TaskbarTheme")]
public class PrimitiveRendererTests
{
    private static ComponentState State(params (string Key, string Value)[] values)
    {
        var d = new Dictionary<string, string>();
        foreach (var (k, v) in values) d[k] = v;
        return new ComponentState("inst-1", d, Inert: false);
    }

    private static Control Render(ComponentPrimitive p, ComponentState? state = null)
        => PrimitiveRenderer.Render(p, state ?? State(), glyphSize: 16, onInput: (_, _) => { });

    [AvaloniaFact]
    public void A_label_shows_the_published_value_over_its_declared_default()
    {
        var c = Render(new LabelPrimitive("time", "Time"), State(("time", "14:32")));
        Assert.Equal("14:32", Assert.IsType<TextBlock>(c).Text);
    }

    [AvaloniaFact]
    public void A_label_falls_back_to_its_declared_text_when_nothing_is_published()
        => Assert.Equal("Time", Assert.IsType<TextBlock>(Render(new LabelPrimitive("time", "Time"))).Text);

    // Review Focus 1
    [AvaloniaFact]
    public void A_label_with_neither_a_value_nor_a_default_renders_empty_rather_than_null()
        => Assert.Equal("", Assert.IsType<TextBlock>(Render(new LabelPrimitive("x", ""))).Text);

    [AvaloniaFact]
    public void A_glyph_renders_a_control_for_a_known_semantic_id()
        => Assert.NotNull(Render(new GlyphPrimitive("icon", "folder")));

    // Review Focus 5 — a third party WILL typo a glyph id. This pins behaviour Glyphs already
    // guarantees (BuildGlyph's final fall-through is DocGlyph), so the renderer must NOT add a
    // null-coalescing fallback of its own: Glyphs.Icon returns a non-nullable Control and never
    // returns null, so `?? something` would be dead code. The test exists because nothing currently
    // stops a future refactor of BuildGlyph from making an unknown id render empty.
    [AvaloniaFact]
    public void An_unknown_glyph_id_falls_back_to_a_visible_icon_rather_than_an_empty_hole()
    {
        var c = Render(new GlyphPrimitive("icon", "not.a.real.glyph"));
        var box = Assert.IsType<Viewbox>(c);
        Assert.Equal(16, box.Width);                      // sized, not collapsed
        var canvas = Assert.IsType<Canvas>(box.Child);
        Assert.NotEmpty(canvas.Children);                 // real geometry, not an empty hole
    }

    [AvaloniaFact]
    public void A_badge_reads_its_count_from_state_and_hides_at_zero()
    {
        var shown = Render(new BadgePrimitive("unread", 0), State(("unread", "3")));
        Assert.True(shown.IsVisible);
        var hidden = Render(new BadgePrimitive("unread", 0), State(("unread", "0")));
        Assert.False(hidden.IsVisible);
    }

    [AvaloniaFact]
    public void A_badge_with_an_unparseable_count_hides_rather_than_throwing()
        => Assert.False(Render(new BadgePrimitive("unread", 0), State(("unread", "lots"))).IsVisible);

    [AvaloniaFact]
    public void A_separator_renders_a_themed_divider()
        => Assert.NotNull(Render(new SeparatorPrimitive("div")));

    [AvaloniaFact]
    public void RenderAll_lays_the_tree_out_in_declared_order()
    {
        var panel = Assert.IsType<StackPanel>(PrimitiveRenderer.RenderAll(
            new ComponentPrimitive[] { new GlyphPrimitive("i", "folder"), new LabelPrimitive("l", "L") },
            State(), 16, (_, _) => { }));
        Assert.Equal(2, panel.Children.Count);
    }

    [AvaloniaFact]
    public void A_tapped_primitive_reports_its_own_key_and_kind()
    {
        string? key = null, kind = null;
        var c = PrimitiveRenderer.Render(new LabelPrimitive("l", "L"), State(), 16,
            (k, n) => { key = k; kind = n; });
        // Invokes the SAME delegate the gesture handlers call, read back off the control. Raising a
        // synthetic TappedEventArgs is avoided deliberately — its constructor wants a real
        // PointerEventArgs, so a test that fabricated one would be testing Avalonia, not this code.
        Assert.True(PrimitiveRenderer.TryInvokeInput(c, "tapped"));
        Assert.Equal("l", key);
        Assert.Equal("tapped", kind);
    }

    [AvaloniaFact]
    public void Each_primitive_in_a_tree_reports_its_OWN_key_not_the_roots()
    {
        string? key = null;
        var panel = Assert.IsType<StackPanel>(PrimitiveRenderer.RenderAll(
            new ComponentPrimitive[] { new GlyphPrimitive("i", "folder"), new LabelPrimitive("l", "L") },
            State(), 16, (k, _) => key = k));
        Assert.True(PrimitiveRenderer.TryInvokeInput((Control)panel.Children[1], "tapped"));
        Assert.Equal("l", key);
    }
}
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj --filter PrimitiveRendererTests`
Expected: FAIL — `PrimitiveRenderer` not defined.

- [ ] **Step 3: Implement the renderer**

Create `src/Bevel.Taskbar/Components/PrimitiveRenderer.cs`:

```csharp
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Bevel.Core.Components;
using Bevel.Core.Vfs;
using Bevel.UI;

namespace Bevel.Taskbar.Components;

/// <summary>
/// Turns a component's declared primitive tree into themed Avalonia controls. This is the ONLY place
/// the vocabulary is interpreted, which is what lets a theme or colourway switch recolour a
/// third-party component for free — the component ships data, the bar ships pixels (spec §3.3).
///
/// A primitive's declared content is its FALLBACK; the live value comes from
/// <c>state.Values[primitive.Key]</c> when published. That is what makes the manifest declarative
/// and the component's state the thing that changes.
/// </summary>
public static class PrimitiveRenderer
{
    /// <summary>Renders one primitive. <paramref name="onInput"/> receives (primitiveKey, kind).</summary>
    public static Control Render(
        ComponentPrimitive primitive, ComponentState state, int glyphSize, Action<string, string> onInput)
    {
        var control = Build(primitive, state, glyphSize, onInput);
        Attach(control, primitive.Key, onInput);
        return control;
    }

    /// <summary>Renders a whole tree in declared order into a horizontal strip.</summary>
    public static Control RenderAll(
        IReadOnlyList<ComponentPrimitive> primitives, ComponentState state, int glyphSize,
        Action<string, string> onInput)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3,
                                     VerticalAlignment = VerticalAlignment.Center };
        foreach (var p in primitives ?? Array.Empty<ComponentPrimitive>())
            panel.Children.Add(Render(p, state, glyphSize, onInput));
        return panel;
    }

    private static Control Build(
        ComponentPrimitive primitive, ComponentState state, int glyphSize, Action<string, string> onInput)
    {
        switch (primitive)
        {
            case LabelPrimitive label:
            {
                var text = Value(state, label.Key) ?? label.Text ?? "";
                var t = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };
                t[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("Bevel.Brush.TrayText");
                return t;
            }

            case GlyphPrimitive glyph:
                // The manifest's glyphId IS the semantic id, so a third party names icons in the same
                // vocabulary Bevel's own themes map. No fallback is written here on purpose:
                // Glyphs.Icon returns a non-nullable Control, and BuildGlyph's final fall-through is
                // already DocGlyph, so an unknown id renders the generic document glyph rather than
                // an empty hole. A `??` here would be dead code.
                return Glyphs.Icon(glyphSize, new IconKey(SemanticId: glyph.GlyphId, Size: glyphSize));

            case BadgePrimitive badge:
            {
                var raw = Value(state, badge.Key);
                var count = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                    ? n : badge.Count;
                var host = new ContentControl { Content = count, VerticalAlignment = VerticalAlignment.Center };
                host[!ContentControl.ThemeProperty] = new DynamicResourceExtension("Bevel.Theme.TaskBadge");
                // Hidden at zero, and hidden for an unparseable value — a badge is a count or nothing.
                host.IsVisible = count > 0;
                return host;
            }

            case SeparatorPrimitive:
            {
                var d = new Border { Width = 1, Margin = new Avalonia.Thickness(2, 2) };
                d[!Border.BackgroundProperty] = new DynamicResourceExtension("Bevel.Brush.ButtonShadow");
                return d;
            }

            // Flyout and surface are Task 2 and Task 3. Until then a declared one renders a themed
            // placeholder at its intrinsic size rather than vanishing, so layout stays honest.
            case SurfacePrimitive surface:
                return Placeholder(surface.IntrinsicWidth, surface.IntrinsicHeight, surface.AccessibleName);

            case FlyoutPrimitive:
                return Placeholder(glyphSize, glyphSize, "Flyout");

            default:
                // An unrecognised primitive — a third party deriving from the open hierarchy — renders
                // a placeholder rather than nothing, so the gap is visible instead of silent.
                return Placeholder(glyphSize, glyphSize, "Unsupported component element");
        }
    }

    private static Control Placeholder(int w, int h, string accessibleName)
    {
        var b = new Border { Width = w, Height = h, VerticalAlignment = VerticalAlignment.Center };
        b[!Border.BackgroundProperty] = new DynamicResourceExtension("Bevel.Brush.TrayWell");
        b[!Border.BorderBrushProperty] = new DynamicResourceExtension("Bevel.Brush.ButtonShadow");
        b.BorderThickness = new Avalonia.Thickness(1);
        AutomationProperties.SetName(b, accessibleName);
        return b;
    }

    private static string? Value(ComponentState state, string key)
        => state.Values is not null && state.Values.TryGetValue(key, out var v) ? v : null;

    /// <summary>
    /// The input binding for one primitive, stored ON the control so the gesture handlers and the
    /// test seam invoke the same delegate. An attached property rather than a closure-only handler
    /// because a test cannot fabricate a TappedEventArgs without a real PointerEventArgs.
    /// </summary>
    private static readonly AttachedProperty<Action<string>?> InputSinkProperty =
        AvaloniaProperty.RegisterAttached<Control, Action<string>?>("InputSink", typeof(PrimitiveRenderer));

    private static void Attach(Control control, string key, Action<string, string> onInput)
    {
        Action<string> sink = kind => onInput(key, kind);
        control.SetValue(InputSinkProperty, sink);
        control.Tapped += (_, _) => sink("tapped");
        control.KeyDown += (_, e) =>
        {
            if (e.Key is Key.Enter or Key.Space) { sink("tapped"); e.Handled = true; }
        };
    }

    /// <summary>
    /// Delivers <paramref name="kind"/> through the control's own input binding. Returns false when
    /// the control carries none. Used by tests, and by any caller that must raise input without a
    /// pointer gesture.
    /// </summary>
    internal static bool TryInvokeInput(Control control, string kind)
    {
        var sink = control.GetValue(InputSinkProperty);
        if (sink is null) return false;
        sink(kind);
        return true;
    }
}
```

- [ ] **Step 4: Run the tests**

Run: `dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj --filter PrimitiveRendererTests`
Expected: PASS (11 tests). If `Glyphs.Icon` returns non-null for an unknown semantic id, the fallback branch is unreachable — say so in your report rather than deleting the test; the behaviour still needs pinning.

- [ ] **Step 5: Delegate `ComponentSlot.Live` to the renderer**

In `src/Bevel.Taskbar/Components/ComponentSlot.cs`, replace `Live`'s body so it renders the manifest's view instead of stringifying a state value, and forwards input. The existing signature is `Live(ComponentInstance, ComponentManifest, ComponentState, ComponentSizing effectiveSizing)` — **keep the parameter named `effectiveSizing`** and keep its doc comment, which records why it is not `type.Sizing` (whole-branch review Fix 3). Add the two new parameters after it:

```csharp
    /// <summary>
    /// A live slot rendering the component's DECLARED view (spec §3.3) — not a stringified state
    /// value, which is what this did before the renderer existed. Input is forwarded to the
    /// component as a semantic <see cref="ComponentInput"/>; the bar has already handled the gesture.
    /// </summary>
    /// <param name="effectiveSizing">[KEEP THE EXISTING DOC COMMENT FOR THIS PARAMETER VERBATIM]</param>
    /// <param name="glyphSize">The bar's current task-icon size, from <c>BarGeometry.TaskIconSize</c>,
    /// so a glyph tracks the configured button size instead of a hardcoded 16.</param>
    public static ComponentSlot Live(
        ComponentInstance inst, ComponentManifest type, ComponentState state,
        ComponentSizing effectiveSizing, int glyphSize, Action<ComponentInput> onInput)
    {
        var content = PrimitiveRenderer.RenderAll(
            type.View, state, glyphSize,
            (primitiveKey, kind) => onInput(new ComponentInput(inst.InstanceId, primitiveKey, kind)));

        var host = new Border
        {
            Child = content,
            Padding = new Avalonia.Thickness(3, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Focusable = true,
        };
        AutomationProperties.SetName(host, type.DisplayName);
        TaskbarComponentsPanel.SetSizing(host, effectiveSizing);
        return new ComponentSlot(inst.InstanceId, inst.TypeId, inert: false, host);
    }
```

Then update the ONE call site, in `ComponentBarHost.ApplyCoreAsync` — currently `plans.Add(() => ComponentSlot.Live(inst, type, state, sizing));`, in the `else` branch after the hung-component check. Pass `_geometry().TaskIconSize` for `glyphSize`, and for `onInput` a callback that forwards to **this instance's** channel:

```csharp
                    var channelForInput = channel;   // capture per iteration, not the loop variable
                    plans.Add(() => ComponentSlot.Live(inst, type, state, sizing,
                        _geometry().TaskIconSize,
                        input => _ = SendInputAsync(channelForInput, input)));
```

and add the forwarder, which exists so a component that faults on input costs its own input event rather than an unobserved task exception:

```csharp
    private static async Task SendInputAsync(IComponentChannel channel, ComponentInput input)
    {
        try { await channel.SendAsync(input, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) { TaskbarLog.Swallowed($"component input {input.PrimitiveKey}", ex); }
    }
```

**Read `_geometry()` inside the plan lambda, not outside it** — the plan runs on the UI thread hop where the live geometry is current, and `_geometry` is a `Func<BarGeometry>` precisely because `TaskbarWindow.SetRows` replaces the instance on every row-count change (whole-branch review Fix 4).

- [ ] **Step 6: Run the full taskbar assembly**

Run: `dotnet build Bevel.sln -clp:ErrorsOnly && dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj`
Expected: all pass. `ComponentBarHostTests` and `ComponentRegionFilterTests` exercise `Live`, so they are the net for this change.

- [ ] **Step 7: Commit**

```bash
git add src/Bevel.Taskbar/Components/PrimitiveRenderer.cs src/Bevel.Taskbar/Components/ComponentSlot.cs src/Bevel.Taskbar/Components/ComponentBarHost.cs tests/Bevel.Taskbar.Tests/PrimitiveRendererTests.cs
git commit -m "feat(components): render glyph, label, badge and separator from the manifest, and forward input"
```

---

### Task 2: Render `FlyoutPrimitive` as a themed flyout with recursive children

**Files:**
- Modify: `src/Bevel.Taskbar/Components/PrimitiveRenderer.cs`
- Test: `tests/Bevel.Taskbar.Tests/PrimitiveRendererFlyoutTests.cs`

**Interfaces:**
- Consumes: Task 1's `PrimitiveRenderer`.
- Produces: `FlyoutPrimitive` rendering — a `Button` carrying an Avalonia `Flyout` whose content is `RenderAll` over the primitive's children.

The flyout chrome is Bevel's (so it is themed, and a colourway switch recolours it); the *content* is whatever the component declared, which may itself include a `surface`. That combination is what spec §3.3 calls "the useful case".

**Carried ruling from Task 1's fix round — read before writing the arm.** Task 1 originally attached gesture handlers directly to each primitive's bare control. That left keyboard activation dead, because `KeyDown` bubbles *upward* from the focused element and a bare `TextBlock` is not focusable. The fix: an interactive primitive's visual becomes the `Content` of a borderless themed `Button`, which inherits hover, pressed, focus adorner, Space/Enter activation and `ControlType=Button` from the active skin. Two consequences for this task:

- The `FlyoutPrimitive` arm returns **its own** `Button` already. It must **not** be wrapped a second time — one `Button` per interactive primitive, never nested. Check how the interactive wrapper is applied in `PrimitiveRenderer` as it now stands and make sure the flyout arm opts out of it.
- Nested interactive primitives *inside* a flyout's content are fine and get their own wrappers. A `Button` inside a `Flyout`'s content is not a nested-button problem, because the flyout's content is in a separate popup visual tree, not inside the anchor button.

- [ ] **Step 1: Write the failing tests**

Create `tests/Bevel.Taskbar.Tests/PrimitiveRendererFlyoutTests.cs`:

```csharp
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// A flyout's CHROME is Bevel's, so a theme switch recolours it; its CONTENT is whatever the
/// component declared, which may include a surface. Spec §3.3 calls that combination the useful case,
/// and it is exactly what the Downloads stack declares.
/// </summary>
[Collection("TaskbarTheme")]
public class PrimitiveRendererFlyoutTests
{
    private static ComponentState Empty() => new("inst-1", new Dictionary<string, string>(), false);

    private static Control Render(ComponentPrimitive p)
        => PrimitiveRenderer.Render(p, Empty(), 16, (_, _) => { });

    [AvaloniaFact]
    public void A_flyout_primitive_renders_a_button_carrying_a_flyout()
    {
        var c = Render(new FlyoutPrimitive("grid", new ComponentPrimitive[] { new LabelPrimitive("l", "L") }));
        var button = Assert.IsType<Button>(c);
        Assert.NotNull(button.Flyout);
    }

    [AvaloniaFact]
    public void The_flyout_content_is_the_declared_children_rendered_in_order()
    {
        var c = Render(new FlyoutPrimitive("grid", new ComponentPrimitive[]
        {
            new LabelPrimitive("a", "A"), new LabelPrimitive("b", "B"),
        }));
        var flyout = Assert.IsType<Flyout>(Assert.IsType<Button>(c).Flyout);
        var panel = Assert.IsType<StackPanel>(flyout.Content);
        Assert.Equal(2, panel.Children.Count);
    }

    [AvaloniaFact]
    public void A_flyout_with_null_children_renders_without_throwing()
        => Assert.NotNull(Render(new FlyoutPrimitive("grid", null!)));

    [AvaloniaFact]
    public void A_flyout_nested_in_a_flyout_still_renders_its_depth()
    {
        var inner = new FlyoutPrimitive("inner", new ComponentPrimitive[] { new LabelPrimitive("l", "L") });
        var c = Render(new FlyoutPrimitive("outer", new ComponentPrimitive[] { inner }));
        var panel = Assert.IsType<StackPanel>(Assert.IsType<Flyout>(Assert.IsType<Button>(c).Flyout).Content);
        Assert.IsType<Button>(panel.Children[0]);
    }

    // The stack's real declared shape: a glyph beside a flyout containing a surface.
    [AvaloniaFact]
    public void The_stack_manifests_declared_tree_renders_a_glyph_and_a_flyout()
    {
        var manifest = StackComponentManifest.Create();
        var strip = Assert.IsType<StackPanel>(
            PrimitiveRenderer.RenderAll(manifest.View, Empty(), 16, (_, _) => { }));
        Assert.Equal(2, strip.Children.Count);
        Assert.IsType<Button>(strip.Children[1]);
    }
}
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj --filter PrimitiveRendererFlyoutTests`
Expected: FAIL — the `FlyoutPrimitive` arm currently returns a placeholder, so the cast to `Button` fails.

- [ ] **Step 3: Implement the flyout arm**

Replace `PrimitiveRenderer`'s `case FlyoutPrimitive:` placeholder arm with:

```csharp
            case FlyoutPrimitive flyout:
            {
                // Chrome is Bevel's (so a theme switch recolours it); content is the component's
                // declared children, which may include a surface — spec §3.3's "useful case".
                var content = RenderAll(
                    flyout.Children ?? Array.Empty<ComponentPrimitive>(), state, glyphSize, onInput);
                var button = new Button
                {
                    Content = Value(state, flyout.Key) ?? "",
                    Padding = new Avalonia.Thickness(1),
                    BorderThickness = default,
                    Background = null,
                    VerticalAlignment = VerticalAlignment.Center,
                    Flyout = new Flyout { Content = content, Placement = PlacementMode.Top },
                };
                return button;
            }
```

`using Avalonia.Controls.Primitives;` (for `PlacementMode`) is already in the file's using block from Task 1 — do not add it twice.

- [ ] **Step 4: Run the tests**

Run: `dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj --filter "PrimitiveRendererFlyoutTests|PrimitiveRendererTests"`
Expected: PASS (5 + 11).

- [ ] **Step 5: Commit**

```bash
git add src/Bevel.Taskbar/Components/PrimitiveRenderer.cs tests/Bevel.Taskbar.Tests/PrimitiveRendererFlyoutTests.cs
git commit -m "feat(components): render FlyoutPrimitive as a themed flyout over declared children"
```

---

### Task 3: The surface path — frame seam, ownership gate, and the blit (transport corrected in Task 3b)

**Files:**
- Create: `src/Bevel.Taskbar/Components/SurfaceFrameReader.cs`
- Modify: `src/Bevel.Taskbar/Components/SurfaceHost.cs`, `PrimitiveRenderer.cs`, `IComponentChannel.cs`, `LocalComponentChannel.cs`, `RemoteComponentChannel.cs`, `ComponentBarHost.cs`
- Test: `tests/Bevel.Taskbar.Tests/SurfaceFrameTests.cs`

**Interfaces:**
- Consumes: `MmfBgraPool.CreateOrOpen(path, slotCapacity, maxBgraBytes, isWriter)`, `TryGet(string key, out PalImage image)`, `MaxBgraBytes`; `PalImage(int Width, int Height, byte[] Bgra)`; `SurfaceHost.TryAcceptFrame(instanceId, slot, frame)`, `SlotOf`, `MarkInert`.
- Produces: `SurfaceFrameReader(MmfBgraPool pool)` with `bool TryReadInto(string key, WriteableBitmap target)`; `SurfaceHost.BitmapFor(string instanceId, string primitiveKey) → WriteableBitmap`; `IComponentChannel.FrameReady` event carrying `(string instanceId, string primitiveKey, uint slot, ulong frame, uint width, uint height)`.

**The frame path, end to end.** The component writes BGRA into the shared pool under a key derived from its instance and primitive, then sends a `FrameReady` envelope naming the slot and frame number. The bar validates ownership and ordering through `SurfaceHost.TryAcceptFrame`, reads the pixels with `SurfaceFrameReader`, and blits them into the `WriteableBitmap` the slot's `Image` already shows. **Pixels never traverse the bus** — only the notification does.

**Security context, verified against source before this task was written — do not re-derive it, and do not weaken it.**

- `ComponentBusServer.InstanceOf` **already** covers `PayloadOneofCase.FrameReady` and `Heartbeat`, so the bus-level peer→instance binding check is in force for frames the moment you dispatch them. You do not need to add a case there. Read its doc comment before touching that file: the invariant is that *every* non-Hello payload carrying an `instance_id` must appear in that switch, because an omission returns null and **silently** disables binding rather than failing loudly. That exact omission shipped once for `Input` and let an authenticated peer claim any instance.
- `RemoteComponentChannel.OnBusMessage` currently reads `if (identity != _peerIdentity) return;` then `if (env.PayloadCase != State) return;`. You will restructure the second check into a switch to admit `FrameReady`, `Theme` and `Heartbeat`. **Keep the `identity` check first and unchanged**, and keep the channel's own per-instance binding check that follows the `State` decode — the channel re-checks what the bus already checked on purpose, because the two run in different processes in some configurations.
- `FrameReady` carries `instance_id`, `primitive_key`, `slot`, `frame`, `width`, `height`. A frame naming a `(instance, primitive)` pair this channel does not own must be dropped, not merely ignored by `SurfaceHost` — `TryAcceptFrame` is the ownership gate, so route every frame through it and paint only on a `true` return.
- `ThemePush` is **bar→component only** and carries no `instance_id`. `ComponentBusServer` drops it by `PayloadCase` before `InstanceOf` is consulted, precisely because the generic binding check structurally cannot validate it. Your outbound `PushThemeAsync` sends it downward via the server's `SendTo`; nothing may accept one travelling upward.

- [ ] **Step 1: Write the failing tests**

Create `tests/Bevel.Taskbar.Tests/SurfaceFrameTests.cs`:

```csharp
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Bevel.Core.Components;
using Bevel.Pal.Abstractions;
using Bevel.Taskbar.Components;
using Bevel.UI;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// The surface path: a component paints its own pixels into shared memory and the bar blits them.
/// Spec §3.3 makes this a PRIMITIVE rather than a parallel mode, so a component can be entirely
/// bar-rendered, entirely a surface, or a surface for the one region that needs arbitrary pixels.
/// Pixels never traverse the bus — only the FrameReady notification does.
/// </summary>
[Collection("TaskbarTheme")]
public class SurfaceFrameTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"bevel-surf-{Guid.NewGuid():n}");
    private readonly MmfBgraPool _writer;
    private readonly MmfBgraPool _reader;

    public SurfaceFrameTests()
    {
        _writer = MmfBgraPool.CreateOrOpen(_path, slotCapacity: 8, maxBgraBytes: 4 * 64 * 64, isWriter: true);
        _reader = MmfBgraPool.CreateOrOpen(_path, slotCapacity: 8, maxBgraBytes: 4 * 64 * 64, isWriter: false);
    }

    public void Dispose() { _writer.Dispose(); _reader.Dispose(); try { File.Delete(_path); } catch { } }

    private static PalImage Solid(int w, int h, byte b, byte g, byte r, byte a = 255)
    {
        var px = new byte[w * h * 4];
        for (var i = 0; i < px.Length; i += 4) { px[i] = b; px[i + 1] = g; px[i + 2] = r; px[i + 3] = a; }
        return new PalImage(w, h, px);
    }

    [AvaloniaFact]
    public void A_published_frame_is_read_into_the_bitmap()
    {
        Assert.True(_writer.TryAdd("inst-1:previews", Solid(8, 8, 10, 20, 30)));
        var target = new WriteableBitmap(new Avalonia.PixelSize(8, 8), new Avalonia.Vector(96, 96));
        Assert.True(new SurfaceFrameReader(_reader).TryReadInto("inst-1:previews", target));
    }

    [AvaloniaFact]
    public void An_unpublished_key_reads_false_without_throwing()
        => Assert.False(new SurfaceFrameReader(_reader).TryReadInto(
            "nobody:here", new WriteableBitmap(new Avalonia.PixelSize(8, 8), new Avalonia.Vector(96, 96))));

    // Review Focus 2 — a surface whose component never publishes must keep its declared size.
    [AvaloniaFact]
    public void A_surface_with_no_frame_keeps_its_declared_intrinsic_size()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var view = host.CreateView(
            new SurfacePrimitive("previews", 320, 98, "Recent items", "List"), "inst-1");
        Assert.Equal(320, view.Width);
        Assert.Equal(98, view.Height);
    }

    // Review Focus 2 — oversized frames must be refused, not torn.
    [AvaloniaFact]
    public void A_frame_larger_than_the_pool_allows_is_refused()
        => Assert.False(_writer.TryAdd("inst-1:huge", Solid(256, 256, 1, 2, 3)));

    // Review Focus 3 — a dead component's last image must not persist.
    [AvaloniaFact]
    public void A_frame_for_an_inert_instance_is_refused_by_the_host()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        host.CreateView(new SurfacePrimitive("previews", 32, 16, "P", "Image"), "inst-1");
        var slot = host.SlotOf("inst-1", "previews");
        Assert.True(host.TryAcceptFrame("inst-1", slot, 1));
        host.MarkInert("inst-1");
        Assert.False(host.TryAcceptFrame("inst-1", slot, 2));
    }

    [AvaloniaFact]
    public void A_surface_view_is_the_bitmap_the_reader_paints_into()
    {
        var host = new SurfaceHost(new SurfaceOwnership());
        var primitive = new SurfacePrimitive("previews", 8, 8, "P", "Image");
        host.CreateView(primitive, "inst-1");
        Assert.NotNull(host.BitmapFor("inst-1", "previews"));
    }
}
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj --filter SurfaceFrameTests`
Expected: FAIL — `SurfaceFrameReader` and `SurfaceHost.BitmapFor` not defined.

- [ ] **Step 3: Implement the frame reader**

Create `src/Bevel.Taskbar/Components/SurfaceFrameReader.cs`:

```csharp
using Avalonia.Media.Imaging;
using Bevel.UI;

namespace Bevel.Taskbar.Components;

/// <summary>
/// Reads a component-published BGRA frame out of the shared pool and blits it into the bitmap a
/// slot's Image already shows. The pool is the same <see cref="MmfBgraPool"/> the shell already uses
/// for icons, so surfaces cost no new transport — and pixels never traverse the component bus, which
/// carries only the FrameReady notification.
/// </summary>
public sealed class SurfaceFrameReader(MmfBgraPool pool)
{
    /// <summary>
    /// Copies the frame published under <paramref name="key"/> into <paramref name="target"/>.
    /// Returns false when nothing is published, or when the frame's dimensions do not match the
    /// target — a mismatched blit would tear rather than fail, so it is refused.
    /// </summary>
    public bool TryReadInto(string key, WriteableBitmap target)
    {
        if (!pool.TryGet(key, out var image) || image is null) return false;
        if (image.Width != target.PixelSize.Width || image.Height != target.PixelSize.Height) return false;

        using var buf = target.Lock();
        var stride = image.Width * 4;
        for (var y = 0; y < image.Height; y++)
        {
            var src = y * stride;
            var dst = buf.Address + y * buf.RowBytes;
            System.Runtime.InteropServices.Marshal.Copy(image.Bgra, src, dst, stride);
        }
        return true;
    }

    /// <summary>The pool key for one instance's surface primitive.</summary>
    public static string KeyFor(string instanceId, string primitiveKey) => $"{instanceId}:{primitiveKey}";
}
```

- [ ] **Step 4: Give `SurfaceHost` the bitmap a slot paints into**

In `src/Bevel.Taskbar/Components/SurfaceHost.cs`, keep a `WriteableBitmap` per surface alongside its slot, create it in `CreateView` at the declared intrinsic size, set it as the `Image`'s `Source`, and expose it:

```csharp
    private readonly Dictionary<(string Instance, string Key), WriteableBitmap> _bitmaps = new();

    /// <summary>The bitmap a slot's Image shows, which the frame reader blits into. Null if unknown.</summary>
    public WriteableBitmap? BitmapFor(string instanceId, string primitiveKey)
    {
        lock (_gate)
            return _bitmaps.TryGetValue((instanceId, primitiveKey), out var b) ? b : null;
    }
```

In `CreateView`, inside the existing lock, create the bitmap at `primitive.IntrinsicWidth × IntrinsicHeight`, store it, and assign `image.Source`. Keep `Width`/`Height` set to the intrinsic size so Review Focus 2 holds with no frame.

- [ ] **Step 5: Add the frame seam to the channel contract**

In `IComponentChannel.cs` add, with the reasoning in a doc comment:

```csharp
    /// <summary>
    /// Raised when the component has published a new frame for one of its surfaces. Carries only the
    /// NOTIFICATION — the pixels are already in shared memory. Fires on the bus poller thread for a
    /// remote component, so a handler must marshal before touching UI.
    /// </summary>
    event Action<SurfaceFrame>? FrameReady;

    /// <summary>Pushes the active theme's tokens to the component so a surface can paint in-skin.</summary>
    Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, CancellationToken ct);
```

with `public sealed record SurfaceFrame(string InstanceId, string PrimitiveKey, uint Slot, ulong Frame, uint Width, uint Height);`

`LocalComponentChannel` implements both as no-ops (a built-in that wants a surface can raise `FrameReady` itself). `RemoteComponentChannel.OnBusMessage` gains a `FrameReady` case translating the envelope and a `Heartbeat` case, and `PushThemeAsync` sends a `ThemePush`.

- [ ] **Step 6: Route frames in `ComponentBarHost`**

Subscribe each channel's `FrameReady`; on each, call `_surfaces.TryAcceptFrame(instanceId, slot, frame)` and, if accepted, marshal to the UI thread and `TryReadInto` the slot's bitmap, then `InvalidateVisual()` on the `Image`. **Marshal — the event fires on the poller thread.**

- [ ] **Step 7: Run the tests**

Run: `dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj --filter "SurfaceFrameTests|SurfaceHostTests"`
Expected: PASS (6 + 7).

- [ ] **Step 8: Commit**

```bash
git add src/Bevel.Taskbar/Components tests/Bevel.Taskbar.Tests/SurfaceFrameTests.cs
git commit -m "feat(components): stream surface pixels through MmfBgraPool, notified over the bus"
```

---

### Task 3b: A surface transport that can actually stream

**Files:**
- Create: `src/Bevel.UI/SurfaceFrameBuffer.cs`
- Modify: `src/Bevel.Taskbar/Components/SurfaceFrameReader.cs`, `src/Bevel.Taskbar/Components/ComponentBarHost.cs`
- Test: `tests/Bevel.UI.Tests/SurfaceFrameBufferTests.cs`, `tests/Bevel.Taskbar.Tests/SurfaceFrameTests.cs`

**Why this task exists.** Task 3 was written against `MmfBgraPool` and that was my error. The pool is **append-only**: `TryAdd` with an existing key is a no-op returning `true` (`MmfBgraPool.cs:263`, `// already there — idempotent`), and `SurfaceFrameReader.KeyFor` is per-surface rather than per-frame, so **a surface displays exactly one frame for the life of the pool**. Verified empirically and at source.

The failure mode is the dangerous kind: `_lastFrame` advances, `TryAcceptFrame` returns `true`, and a blit is posted for every frame, so the bus, the ordering gate and the component all behave as if streaming works while the screen is frozen.

**Do not fix this by changing `MmfBgraPool`.** Its correctness argument is that published entries are immutable, so a reader that observes slot N observes a *whole* blob. In-place overwrite breaks that, and the pool is shared across processes and load-bearing for every icon in the shell. Per-frame keys are also a dead end: each frame burns a slot, there is no eviction, and `TryAdd` returns `false` permanently once `slotCapacity` is reached. Surfaces need their own transport; the icon pool keeps its simple immutability.

**Architecture: one double-buffered, seqlock-versioned region per surface.**

A surface's region holds a small header plus **two** pixel buffers, each `maxBgraBytes`. The writer always writes the buffer the readers are *not* reading, then flips an index. A sequence counter makes a torn read detectable rather than merely unlikely.

```
header (one per surface region):
  uint32 magic            // identifies the layout; reject anything else
  uint32 layoutVersion    // bump on any header change
  uint64 seq              // EVEN = stable, ODD = a flip is in progress
  uint32 front            // 0 or 1: the buffer readers should read
  uint64 frame            // frame number of the front buffer
  int32  width[2], height[2], bgraLen[2]
pixels: 2 x maxBgraBytes
```

**Writer protocol** (single writer per surface — the component; document that concurrent writers are unsupported, as `MmfBgraPool` already does):
1. Write pixels into the back buffer, `1 - front`, and its `width`/`height`/`bgraLen`.
2. `seq++` to odd, with a **release** barrier.
3. Set `front = 1 - front` and `frame = n`.
4. `seq++` to even, with a **release** barrier.

**Reader protocol:**
1. `s1 = seq` with an **acquire** barrier. If odd, a flip is in progress — retry.
2. Read `front`, `frame`, dimensions; copy the pixels out of the front buffer. **Readers never alias the shared pages** — copy, exactly as `MmfBgraPool.TryGet` does.
3. `s2 = seq` with an **acquire** barrier. If `s2 != s1`, the frame was flipped mid-read: discard and retry.
4. Retry a **bounded** number of times. On exhaustion return false and keep the last good image on screen — a brief stale frame under a fast writer is correct behaviour; a torn one never is.

Two buffers plus a seqlock means a slow reader racing a fast writer *detects* the loss rather than rendering garbage. That is the property that matters; dropping a frame is fine.

**Also fix Finding 12 here, because coalescing is a property of the transport.** Task 3 posts one dispatcher job per accepted frame, each doing a full-surface `Marshal.Copy` on the UI thread. A component publishing faster than the UI thread drains will flood the queue and starve the bar. Keep **at most one pending blit per surface**: if a frame arrives while a blit is already queued for that surface, mark it dirty rather than queueing a second job, and let the queued job pick up the newest frame when it runs. The transport is designed for exactly this — the reader always takes the current front buffer, so a coalesced job naturally renders the latest frame rather than a backlog.

**Deferred deliberately, with the answer recorded so it is not re-litigated.** How a *remote* component learns which region to write is not settled in this task, because nothing in production sets `FrameReader` yet. The intended answer, which needs no new proto message: derive the region's name deterministically on both sides from the session secret the bus handshake already establishes, plus `instanceId` and `primitiveKey`. The component knows all three. Including the session secret is what stops an unrelated process from guessing a region name — the same discipline as the HMAC nonce and the 0700 socket directory. Record this in the new file's doc comment; implement only the explicit-name constructor the bar uses.

- [ ] **Step 1: Write the failing transport tests**

Create `tests/Bevel.UI.Tests/SurfaceFrameBufferTests.cs`. These are plain unit tests with no Avalonia dependency — the transport is pixels and memory, so test it without a UI. Cover:

1. **The defect that produced this task:** write frame 1, read it, write frame 2 with *different* pixels, read again, and assert the second read returns frame 2's pixels. This is the test whose absence let the pool's append-only semantics go unnoticed; it must fail against any transport that cannot overwrite.
2. Monotonic `frame` numbers are visible to the reader, and the reader reports which frame it got.
3. A reader opened on a region nothing has written yet returns false rather than throwing or returning garbage.
4. A frame exceeding `maxBgraBytes` is refused by the writer, leaving the **previous** frame intact and readable — a rejected oversized frame must not destroy a good one.
5. Dimensions that do not match the reader's expectation are refused rather than copied.
6. **A real concurrency test**, which Task 3's suite lacked entirely: a writer thread publishing continuously while a reader thread reads continuously, for a bounded number of iterations. Assert every successful read returns a *self-consistent* frame — a single solid colour written per frame makes this checkable, since a torn read shows two colours in one buffer. Assert no exception, and assert at least one read succeeded (a test where every read fails proves nothing).
7. Reject a region whose `magic` or `layoutVersion` does not match, rather than interpreting foreign bytes as pixels.

- [ ] **Step 2: Run to verify they fail**

Run: `dotnet test tests/Bevel.UI.Tests/Bevel.UI.Tests.csproj --filter SurfaceFrameBufferTests`
Expected: FAIL — `SurfaceFrameBuffer` not defined.

- [ ] **Step 3: Implement `SurfaceFrameBuffer`**

Write it in `src/Bevel.UI/SurfaceFrameBuffer.cs`, following `MmfBgraPool`'s existing conventions for memory-mapped layout, acquire/release accessors, and writer/reader role separation — read that file first and match its idiom rather than inventing a second style. Use `Volatile`/`Interlocked` for the sequence and index; a plain field read is not a barrier.

Validate every value read out of shared memory before trusting it: a negative or oversized `bgraLen`, a `front` outside {0,1}, or dimensions inconsistent with `bgraLen` all mean a corrupt or hostile writer, and must be refused rather than used to index into memory. **This is a parsing boundary for untrusted input, even though the writer is nominally cooperative.**

- [ ] **Step 4: Point `SurfaceFrameReader` at the new transport**

Replace its `MmfBgraPool` dependency with `SurfaceFrameBuffer`. Keep `TryReadInto(key, target)`'s shape so `ComponentBarHost`'s call site changes as little as possible, and keep the dimension-match refusal. `KeyFor` stays as the surface's identity — it now names a region rather than a pool entry.

- [ ] **Step 5: Add blit coalescing in `ComponentBarHost`**

At most one pending dispatcher job per surface, as described above. Add a test that posts many frames before draining the dispatcher and asserts the number of blits performed is far smaller than the number of frames accepted, and that the pixels finally on screen are the **last** frame's rather than an earlier one.

- [ ] **Step 6: Run everything**

Run: `dotnet build Bevel.sln -clp:ErrorsOnly && dotnet test Bevel.sln`
Expected: only the two documented pre-existing failures.

- [ ] **Step 7: Commit**

```bash
git add src/Bevel.UI/SurfaceFrameBuffer.cs src/Bevel.Taskbar/Components tests/Bevel.UI.Tests tests/Bevel.Taskbar.Tests
git commit -m "feat(components): a double-buffered seqlock surface transport that can stream more than one frame"
```

### Task 4: Push theme on switch, and prove a surface repaints

**Files:**
- Modify: `src/Bevel.Taskbar/Components/ComponentBarHost.cs`
- Test: `tests/Bevel.Taskbar.Tests/ComponentThemePushTests.cs`

**Interfaces:**
- Consumes: `SurfaceHost.PushTheme`/`Revision`, `IComponentChannel.PushThemeAsync` (Task 3), `Glyphs.ThemeCacheInvalidated`.
- Produces: `ComponentBarHost.OnThemeChanged()` — bumps the surface revision and pushes tokens to every live channel.

This closes the `bevel-voqo` class: a component painting its own pixels must be told the palette changed, or its surface is stale the moment a theme or colourway switches. A colourway re-hue produces the *same* token keys with *different* values, so the push must never coalesce on key equality.

- [ ] **Step 1: Write the failing tests**

Create `tests/Bevel.Taskbar.Tests/ComponentThemePushTests.cs`:

```csharp
using Avalonia.Headless.XUnit;
using Bevel.Core.Components;
using Bevel.Taskbar.Components;
using Xunit;

namespace Bevel.Taskbar.Tests;

/// <summary>
/// A component that paints its own pixels must be told when the palette changed, or its surface is
/// stale on the next theme or colourway switch — the bevel-voqo failure class, which already bit the
/// macOS tray mirror. A colourway re-hue yields the SAME token keys with DIFFERENT values, so a push
/// must never coalesce on key equality.
/// </summary>
[Collection("TaskbarTheme")]
public class ComponentThemePushTests
{
    private sealed class RecordingChannel : IComponentChannel
    {
        public readonly List<int> Revisions = new();
        public event Action<ComponentState>? StateChanged;
        public event Action<SurfaceFrame>? FrameReady;
        public Task<ComponentState> ConnectAsync(ComponentInstance i, CancellationToken ct)
        {
            var s = new ComponentState(i.InstanceId, new Dictionary<string, string>(), false);
            StateChanged?.Invoke(s);
            return Task.FromResult(s);
        }
        public Task SendAsync(ComponentInput input, CancellationToken ct) => Task.CompletedTask;
        public Task PushThemeAsync(IReadOnlyDictionary<string, string> argb, int revision, CancellationToken ct)
        {
            Revisions.Add(revision);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [AvaloniaFact]
    public async Task A_theme_change_pushes_a_rising_revision_to_every_live_channel()
    {
        var ch = new RecordingChannel();
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        registry.Register(StackComponentManifest.Create(), _ => ch);
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));

        await host.ApplyAsync(new[] { new ComponentInstance(
            ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
            new Dictionary<string, string> { ["folder"] = "/d" }, true) }, CancellationToken.None);

        host.OnThemeChanged();
        host.OnThemeChanged();

        Assert.Equal(2, ch.Revisions.Count);
        Assert.True(ch.Revisions[1] > ch.Revisions[0]);
    }

    // Review Focus 4 — a switch with no live component must not blank the region or throw.
    [AvaloniaFact]
    public async Task A_theme_change_with_no_live_component_is_a_no_op_rather_than_a_throw()
    {
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));
        await host.ApplyAsync(Array.Empty<ComponentInstance>(), CancellationToken.None);

        host.OnThemeChanged();   // must not throw

        Assert.NotNull(host.View);
        Assert.Empty(host.Slots);
    }

    [AvaloniaFact]
    public async Task Two_identical_pushes_still_bump_the_revision()
    {
        var ch = new RecordingChannel();
        var registry = new ComponentRegistry(new HashSet<string>(StringComparer.Ordinal));
        registry.Register(StackComponentManifest.Create(), _ => ch);
        var host = new ComponentBarHost(registry, new ComponentHealth(), () => new BarGeometry(1));
        await host.ApplyAsync(new[] { new ComponentInstance(
            ComponentInstance.NewId(), TaskbarComponentTypes.Stack,
            new Dictionary<string, string>(), true) }, CancellationToken.None);

        host.OnThemeChanged();
        host.OnThemeChanged();
        Assert.NotEqual(ch.Revisions[0], ch.Revisions[1]);
    }
}
```

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj --filter ComponentThemePushTests`
Expected: FAIL — `ComponentBarHost.OnThemeChanged` not defined.

- [ ] **Step 3: Implement the push**

Add to `ComponentBarHost`:

```csharp
    /// <summary>
    /// Call on every theme AND colourway change. Bumps the surface revision and pushes the active
    /// palette to each live component, so a component painting its own pixels repaints in the new
    /// skin instead of going stale (the bevel-voqo failure class).
    /// </summary>
    public void OnThemeChanged()
    {
        _surfaces.PushTheme(CurrentTokens());
        var revision = _surfaces.Revision;
        foreach (var ch in _channels.ToArray())
        {
            // Fire-and-forget, fault observed: a component that refuses a theme push must not stall
            // a theme switch for the whole bar. TaskbarLog.Swallowed, not Debug — Debug is gated on
            // BEVEL_DEBUG_TASKBAR=1, which would make a real failure invisible on a user's machine.
            _ = ch.PushThemeAsync(CurrentTokens(), revision, CancellationToken.None)
                  .ContinueWith(t => TaskbarLog.Swallowed("component theme push", t.Exception!),
                                TaskContinuationOptions.OnlyOnFaulted);
        }
    }
```

`CurrentTokens()` reads the handful of `Bevel.Brush.*` tokens a surface plausibly needs from `Application.Current.Resources` as ARGB hex. Keep the set small and documented; a component does not need the whole theme.

**Where to subscribe — verified against source, use this and do not go looking for a view-level hook.** Subscribe to **`Glyphs.ThemeCacheInvalidated`** (in `Bevel.UI`). It is the one event that already fires for every recolour path in the app, because all three engines call `Glyphs.InvalidateThemeCache()`, which raises it:

| Engine | Call site | What changed |
|---|---|---|
| `ThemeService` | `ThemeService.cs:143` | the whole token bundle was swapped (theme change) |
| `LunaVariant` | `LunaVariant.cs:200` | a Luna variant's colours (colourway re-hue) |
| `ColorSchemeService` | `ColorSchemeService.cs:81` | classic colour-scheme colours (colourway re-hue) |

This matters because spec §7 requires the push on **every theme AND colourway change**, and the two runtime recolour engines *override* static theme tokens — so a colourway re-hue produces the same token keys with different values and is as much a repaint trigger as a theme swap. Subscribing to a theme-variant event alone would miss both colourway engines, which is precisely the `bevel-voqo` staleness class.

`GlyphIcon.cs:52-62` is the existing worked example of this exact subscription, including unsubscribing on detach. **Follow its lifecycle discipline** — and note the complication, verified against source:

**`ComponentBarHost` has NO disposal member today.** It disposes its *channels* inside `ApplyCoreAsync` (so a re-apply tears down the old ones), but the host itself implements neither `IDisposable` nor `IAsyncDisposable`. An earlier draft of this task said "unsubscribe in the existing disposal path"; there is no such path, and that instruction was wrong.

This is not a tidiness point. `ThemeCacheInvalidated` is a **static** event, so a host that subscribes and never unsubscribes is rooted for the process lifetime and keeps pushing themes to channels it has already disposed. It is worse in tests: every `ComponentBarHost` any test ever constructs stays subscribed, so one theme mutation fans out to every leaked host from every prior test in the `[Collection("TaskbarTheme")]` suite. That is a cross-test interference bug waiting to be blamed on something else.

So this task must **add** disposal:

- Make `ComponentBarHost` implement `IAsyncDisposable` — it already `await`s channel disposal inside `ApplyCoreAsync`, so the async shape is the honest one and the teardown logic can be shared rather than duplicated.
- Unsubscribe from `Glyphs.ThemeCacheInvalidated` there, and dispose live channels.
- **Wire the one production call site.** `TaskbarView.axaml.cs` constructs the host in `InitComponentRegion`; it must dispose it when the view is torn down. Find how that view already releases other resources and follow it. A disposal method nothing calls leaves the production leak exactly where it was while making the tests pass — which would be a worse outcome than not adding it, because it reads as fixed.
- Add a test proving a disposed host stops receiving theme pushes, and one proving disposal does not throw when no channels are live.

The event is documented as raised on the UI thread, so `OnThemeChanged` may touch `_channels` directly — but it must not *await* anything, which is why the pushes are fire-and-forget with their faults observed.

- [ ] **Step 4: Run the tests**

Run: `dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj --filter ComponentThemePushTests`
Expected: PASS (3 tests).

- [ ] **Step 5: Commit**

```bash
git add src/Bevel.Taskbar/Components/ComponentBarHost.cs tests/Bevel.Taskbar.Tests/ComponentThemePushTests.cs
git commit -m "feat(components): push theme tokens and a rising revision on every switch"
```

---

### Task 5: Prove the renderer end-to-end through the production host entry point

**Files:**
- Modify: `src/Bevel.Taskbar/TaskbarView.axaml` (comment only), `src/Bevel.Taskbar/TaskbarView.axaml.cs` (comment only)
- Test: `tests/Bevel.Taskbar.Tests/RenderComposedStackTest.cs`, `tests/Bevel.Taskbar.Tests/ComponentRegionFilterTests.cs`

**Scope ruling — read this first; it has been corrected twice and the second correction is load-bearing.**

The first draft said "widen `ApplyComponentRegion`'s filter to `Stack` and delete the legacy stacks `ItemsControl`". That would re-ship the regression `bevel-k3pr` exists to close, because the manifest cannot yet express the new-item cue, a per-instance accessible name, painted previews, or the "Open folder" row. The switchover is `bevel-5nx3`, which enumerates all four gaps.

The second draft said "widen the filter but keep the legacy block". **That is also wrong, and here is the fact that settles it:** `BevelSettings.DefaultStacks` is `[~/Downloads]` (`SettingsService.cs:866-869`), and `TaskbarComponentsMigration` emits one `ComponentInstance` of `TaskbarComponentTypes.Stack` per entry (`TaskbarComponentsMigration.cs:81-85`). So on a **stock install** the persisted component list contains exactly one Stack instance. Widening the filter with the legacy block still present renders the Downloads stack **twice** — once properly by the legacy block, once as a bare vector glyph beside an empty placeholder flyout. A visible duplicate on every default install is a worse regression than the one we are avoiding.

**So: do not widen the filter, and do not touch the legacy block.** `ApplyComponentRegion` keeps returning `Array.Empty<ComponentInstance>()` until `bevel-5nx3`.

**What this task delivers instead.** The filter is a one-line predicate whose widening is meaningless until the switchover. The *risky* production path is `ComponentBarHost.ApplyAsync` — it runs off-thread via `Task.Run` and must build every control inside a single `Dispatcher.UIThread.InvokeAsync` hop, and an off-thread control construction already shipped once in this project as a crash-on-first-launch. That is what must be proven, with the real manifest and the real registry wiring from production code rather than test fixtures.

- [ ] **Step 1: Write the failing render test**

Create `tests/Bevel.Taskbar.Tests/RenderComposedStackTest.cs`. Model it on `RenderStackGridTest.cs` for harness shape — `TestAppBuilder` already configures `UseSkia()` with `UseHeadlessDrawing=false`, so `CaptureRenderedFrame()` yields real pixels.

Drive **`ComponentBarHost.ApplyAsync`**, not `ComponentSlot.Live` and not a hand-built slot list. Build the registry the way `TaskbarView.axaml.cs`'s `InitComponentRegion` builds it, registering `StackComponentManifest.Create()` — if you construct a bespoke manifest inline, the test stops proving anything about the real component. Then assert:

1. Applying one `ComponentInstance` of `TaskbarComponentTypes.Stack` yields exactly one non-inert slot.
2. Its visual tree contains a `Button` whose `Content` is the glyph's visual shape (a `Viewbox` over a non-empty `Canvas`) and whose `Flyout` is null.
3. It also contains a `Button` with a non-null `Flyout`, and that flyout's content contains the surface's `Image` at the manifest's declared 320×98.
4. Rendering the host's `View` produces **non-background pixels within the glyph's bounds** — count them. A glyph that renders blank satisfies every structural assertion above, which is exactly why this step exists.
5. `ApplyAsync` is awaited from a non-UI-thread context, the way production reaches it, and does not throw. If the harness makes that awkward, say precisely what you tried rather than quietly dropping it — the off-thread path is the whole reason this test is worth writing.

- [ ] **Step 2: Run to verify it fails**

Run: `dotnet test tests/Bevel.Taskbar.Tests/Bevel.Taskbar.Tests.csproj --filter RenderComposedStackTest`
Expected: FAIL. Note *why* it fails and say so in your report — if it fails on harness setup rather than on the behaviour under test, fix the harness first, because a test that has never failed for the right reason proves nothing.

- [ ] **Step 3: Make it pass**

If Tasks 1-3b did their job, this may need no production change at all — in which case **say so plainly and do not invent one**. A passing test over unchanged code is a legitimate and valuable outcome here: it converts "we believe the renderer works" into "the renderer is proven through the path production uses". If it does *not* pass, the gap it exposes is a real defect in the renderer and fixing it is this task's actual work.

- [ ] **Step 4: Pin the filter's deliberate state**

In `ComponentRegionFilterTests`, assert `ApplyComponentRegion` composes **no** slots for the full migrated list — including the Stack instance a stock install produces — and name `bevel-5nx3` in the test's own comment as the work that changes this. Right now nothing distinguishes "deliberately not wired yet" from "accidentally broken", and the next person to read it deserves to know which it is.

- [ ] **Step 5: Correct the two stale comments**

`TaskbarView.axaml:340-342` says "the component substrate has no renderer yet". That is now false — the renderer exists and is tested. Reword it to say the renderer works, the legacy block remains because the manifest cannot yet express the new-item cue, per-instance accessible name, painted previews or the "Open folder" row, and that widening the filter before those land would render the stack twice on a stock install. Name `bevel-5nx3`. Check `TaskbarView.axaml.cs`'s `ApplyComponentRegion` for the same staleness and fix it too. CLAUDE.md requires comments stay honest; a comment that is now false is a defect.

- [ ] **Step 6: Verify by eye as well as by test**

Harvest the composed region's render to a PNG and look at it. A pixel count passes on a glyph drawn in the wrong place. Attach the path to your report.

- [ ] **Step 7: Run everything**

Run: `dotnet build Bevel.sln -clp:ErrorsOnly && dotnet test Bevel.sln`
Expected: only the documented pre-existing failures.

- [ ] **Step 8: Commit**

```bash
git add src/Bevel.Taskbar/TaskbarView.axaml src/Bevel.Taskbar/TaskbarView.axaml.cs tests/Bevel.Taskbar.Tests/RenderComposedStackTest.cs tests/Bevel.Taskbar.Tests/ComponentRegionFilterTests.cs
git commit -m "test(components): prove the composed stack renders through ComponentBarHost.ApplyAsync"
```

## Deferred, with reasons

| Deferred | Why |
|---|---|
| A component *process* that actually paints a surface (so the stack's previews come from a real third-party component rather than a built-in writing the pool) | Needs sub-project 2's component launcher. The renderer must work for built-ins first; the conformance suite already asserts both channel paths. |
| Bus security hardening — revoke-on-disconnect, challenge-bound handshake, unguessable identities, flood limiting, endpoint-file ACL | `ComponentBusServer` is still not constructed in production. All of it must close before the first `BindLoopback()` in a release. |
| `MarkInert`/`Revive` asymmetry (`bevel-l1xd`) | Becomes load-bearing once frames flow; pair it with the first real component process. |
| `TaskbarTheme` facade removal (98 references) and spec §4.4's measurement pass | Unchanged by this plan. |
| The watchdog loop, and skipping reconnects for a quarantined component | Filed; needs the heartbeat path this plan only half-opens. |
