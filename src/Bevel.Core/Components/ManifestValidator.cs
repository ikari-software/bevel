namespace Bevel.Core.Components;

/// <summary>Outcome of validating one manifest. Errors are collected, never thrown.</summary>
public sealed record ManifestValidation(bool IsValid, IReadOnlyList<string> Errors);

/// <summary>
/// Validates a manifest. Every failure rejects the COMPONENT and leaves the bar intact — an invalid
/// third-party manifest must never be able to take the shell down.
/// </summary>
public static class ManifestValidator
{
    /// <summary>The contract version this build understands.</summary>
    public const int CurrentContractVersion = 1;

    public static ManifestValidation Validate(ComponentManifest m)
    {
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(m.Id)) errors.Add("id must not be empty");
        if (m.ContractVersion > CurrentContractVersion)
            errors.Add($"contractVersion {m.ContractVersion} is newer than this build supports ({CurrentContractVersion})");
        if (m.ContractVersion < 1) errors.Add("contractVersion must be at least 1");
        if (string.IsNullOrWhiteSpace(m.DisplayName)) errors.Add("displayName must not be empty");

        if (m.SettingsSchema is null) errors.Add("settingsSchema must not be null");
        else
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in m.SettingsSchema)
            {
                if (string.IsNullOrWhiteSpace(f.Key)) errors.Add("settings field key must not be empty");
                else if (!seen.Add(f.Key)) errors.Add($"duplicate settings field key '{f.Key}'");
            }
        }

        if (m.View is null) errors.Add("view must not be null");
        else
        {
            // Keys are UNIQUE across the WHOLE view, nesting included — the same obligation the
            // settings schema above already carries, and for a sharper reason. A primitive's key is
            // what a published value is addressed to: the bar records one render target per
            // (instance, key) and routes every ComponentState.Values entry and every
            // DismissFlyoutRequest through that table. Two primitives sharing a key means the second
            // record silently REPLACES the first, so one of them stops responding to publishes
            // altogether — a component that looks correct and is half-dead, with no error anywhere.
            //
            // Reachable in a new way since the anchor landed (stacks-switchover Task 7): an anchor
            // sits inside its own flyout's declaration, so `new FlyoutPrimitive("grid", …,
            // Anchor: new GlyphPrimitive("grid", …))` reads naturally and validated clean. Both then
            // record under "grid" and the flyout's dismiss sink is the one that loses. New vocabulary
            // is where its own invariants belong, rather than in a sweep later.
            ValidateKeysUnique(m.View, new HashSet<string>(StringComparer.Ordinal), errors);
            ValidateView(m.View, errors);
        }

        return new ManifestValidation(errors.Count == 0, errors);
    }

    /// <summary>
    /// Walks the whole declared view — children and anchors alike — reporting any key used twice.
    /// Empty keys are skipped: <see cref="ValidateView"/> already reports those, and counting them
    /// here would add a confusing "duplicate primitive key ''" beside the real diagnostic.
    /// </summary>
    private static void ValidateKeysUnique(
        IReadOnlyList<ComponentPrimitive> view, HashSet<string> seen, List<string> errors)
    {
        foreach (var p in view ?? Array.Empty<ComponentPrimitive>())
        {
            if (!string.IsNullOrWhiteSpace(p.Key) && !seen.Add(p.Key))
                errors.Add($"duplicate primitive key '{p.Key}'");

            if (p is not FlyoutPrimitive f) continue;
            ValidateKeysUnique(f.Children ?? Array.Empty<ComponentPrimitive>(), seen, errors);
            if (f.Anchor is { } anchor) ValidateKeysUnique(new[] { anchor }, seen, errors);
        }
    }

    private static void ValidateView(IReadOnlyList<ComponentPrimitive> view, List<string> errors)
    {
        foreach (var p in view)
        {
            if (string.IsNullOrWhiteSpace(p.Key)) errors.Add("primitive key must not be empty");
            switch (p)
            {
                case SurfacePrimitive s:
                    if (string.IsNullOrWhiteSpace(s.AccessibleName))
                        errors.Add($"surface '{s.Key}' must declare an accessible name");
                    if (string.IsNullOrWhiteSpace(s.AccessibleRole))
                        errors.Add($"surface '{s.Key}' must declare an accessible role");
                    if (s.IntrinsicWidth <= 0 || s.IntrinsicHeight <= 0)
                        errors.Add($"surface '{s.Key}' must declare a positive intrinsic size");
                    break;
                case FlyoutPrimitive f:
                    ValidateView(f.Children ?? Array.Empty<ComponentPrimitive>(), errors);
                    // The anchor is an ordinary primitive in every respect but where it is drawn, so
                    // it carries every obligation its type carries anywhere else — an anchor that is
                    // an unnamed attention cue is exactly as inaccessible as a sibling one.
                    if (f.Anchor is { } anchor) ValidateView(new[] { anchor }, errors);
                    // A flyout cannot anchor itself on another popup: the bar would have to decide
                    // which of the two a click opens, and there is no honest answer.
                    if (f.Anchor is FlyoutPrimitive)
                        errors.Add($"flyout '{f.Key}' must not use another flyout as its anchor");
                    break;
                case AttentionPrimitive a:
                    // Same obligation as SurfacePrimitive's accessible name, and for the same
                    // reason: a purely visual cue with an empty name is invisible to assistive
                    // technology, which would be an accessibility regression versus the legacy dot
                    // it replaces (that dot's "New items" text alternative is not optional).
                    if (string.IsNullOrWhiteSpace(a.AccessibleName))
                        errors.Add($"attention cue '{a.Key}' must declare an accessible name");
                    break;
            }
        }
    }
}
