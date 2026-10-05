namespace Bevel.Core.Components;

/// <summary>
/// One node of a component's view. The BAR renders these with its own themed controls — a
/// component never ships pixels except through <see cref="SurfacePrimitive"/>, because a themable
/// shell cannot let a component paint chrome that goes stale on the next theme switch.
/// </summary>
public abstract record ComponentPrimitive(string Key);

/// <summary>A themed vector glyph, named from the component's own glyph set.</summary>
public sealed record GlyphPrimitive(string Key, string GlyphId) : ComponentPrimitive(Key);

/// <summary>A run of text. <paramref name="Text"/> is the initial value; state updates replace it.</summary>
public sealed record LabelPrimitive(string Key, string Text) : ComponentPrimitive(Key);

/// <summary>An unread/attention count drawn in the active skin's badge treatment.</summary>
public sealed record BadgePrimitive(string Key, int Count) : ComponentPrimitive(Key);

/// <summary>A themed divider.</summary>
public sealed record SeparatorPrimitive(string Key) : ComponentPrimitive(Key);

/// <summary>
/// A boolean attention cue — "this needs a look", distinct from <see cref="BadgePrimitive"/>'s
/// count. Visible exactly when the published value for <see cref="ComponentPrimitive.Key"/> parses
/// as a truthy flag (see <c>PrimitiveRenderer</c>'s single definition of "truthy" for the exact
/// rule); hidden otherwise, including when nothing has been published yet or the value fails to
/// parse. Generalizes the legacy folder stack's "New items" dot, which a count primitive has
/// nowhere to carry — a boolean and a count are different affordances with different visual
/// treatments in every skin, so this is its own primitive rather than an overload of
/// <see cref="BadgePrimitive"/> (plan contract decision 1).
/// </summary>
/// <param name="AccessibleName">
/// Mandatory, like <see cref="SurfacePrimitive.AccessibleName"/>: a purely visual cue is invisible
/// to assistive technology, and the legacy dot it replaces has a text alternative ("New items")
/// today. <see cref="ManifestValidator"/> rejects an empty one.
/// </param>
public sealed record AttentionPrimitive(string Key, string AccessibleName) : ComponentPrimitive(Key);

/// <summary>A popup whose children are themselves primitives.</summary>
public sealed record FlyoutPrimitive(string Key, IReadOnlyList<ComponentPrimitive> Children)
    : ComponentPrimitive(Key);

/// <summary>
/// A pixel region the component paints itself, delivered through a per-surface, double-buffered
/// shared-memory region (<c>SurfaceFrameBuffer</c>) — NOT the append-only icon pool. Accessibility
/// and theming degrade only INSIDE this region, which is why both accessible fields are mandatory
/// and the bar pushes theme tokens to the component (see the spec, §3.3).
/// </summary>
public sealed record SurfacePrimitive(
    string Key,
    int IntrinsicWidth,
    int IntrinsicHeight,
    string AccessibleName,
    string AccessibleRole) : ComponentPrimitive(Key);
