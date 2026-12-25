using Avalonia.Controls;

namespace Bevel.Taskbar.Components;

/// <summary>
/// Maps (instanceId, primitiveKey) to the control that renders it, so a published
/// <see cref="ComponentState"/> can be applied to an EXISTING control rather than rebuilding the
/// slot (Task 1, bevel-4jmz). A rebuild would discard focus, close an open flyout, and throw away a
/// surface's <c>Image</c>/<c>WriteableBitmap</c> — update in place instead.
///
/// <para>Populated by <see cref="PrimitiveRenderer"/> as it builds each primitive, which is handed
/// an instance of this type rather than owning one itself — the renderer stays the ONLY place the
/// primitive vocabulary is interpreted (spec §3.3), with no state of its own that would survive
/// between builds.</para>
///
/// <para>Touched only from the Avalonia UI thread: <see cref="PrimitiveRenderer"/> builds controls
/// only inside <c>ComponentBarHost</c>'s single UI-thread apply hop, and <c>ComponentBarHost</c>
/// reads this map only from its own UI-thread-marshalled state-apply job (see
/// <c>ComponentBarHost.OnStateChanged</c>). Unlike <c>_channelsGate</c>/<c>_pendingGate</c>, which
/// guard state touched from both the UI thread and a background/poller thread, nothing here is ever
/// read or written off the UI thread, so no lock is needed.</para>
/// </summary>
public sealed class SlotRenderTargets
{
    private readonly Dictionary<(string InstanceId, string Key), Control> _targets = new();

    /// <summary>Records the control that renders <paramref name="key"/> for <paramref name="instanceId"/>.</summary>
    public void Record(string instanceId, string key, Control control)
        => _targets[(instanceId, key)] = control;

    /// <summary>
    /// The control rendering <paramref name="key"/> for <paramref name="instanceId"/>, if any was
    /// recorded. A published key with no corresponding primitive is a normal, silent miss — not
    /// every key a component publishes need correspond to something on screen.
    /// </summary>
    public bool TryGet(string instanceId, string key, out Control control)
        => _targets.TryGetValue((instanceId, key), out control!);

    /// <summary>
    /// Drops every entry for one instance. Called when that instance's slot moves to the inert
    /// placeholder, so stale entries cannot point a later publish at a control no longer on the bar.
    /// </summary>
    public void Remove(string instanceId)
    {
        List<(string InstanceId, string Key)>? toRemove = null;
        foreach (var k in _targets.Keys)
        {
            if (k.InstanceId != instanceId) continue;
            (toRemove ??= new()).Add(k);
        }
        if (toRemove is null) return;
        foreach (var k in toRemove) _targets.Remove(k);
    }

    /// <summary>Drops every entry — a full re-apply is about to rebuild every slot from scratch.</summary>
    public void Clear() => _targets.Clear();
}
