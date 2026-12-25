using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media.Imaging;
using Bevel.Core;

namespace Bevel.Taskbar;

/// <summary>
/// Projects the flat, per-window <see cref="TaskItemViewModel"/> collection into the taskbar strip's
/// display items (bevel-m2.10.3), collapsing multi-window apps into <see cref="TaskGroupViewModel"/>s
/// when grouping is enabled. When grouping is off, <see cref="Items"/> mirrors the source 1:1 (the
/// exact same instances, in order), so the ungrouped strip is byte-for-byte the pre-grouping
/// behaviour. Reconciles in place on every source membership change — reusing group view-models by
/// app id so their width/animation state and child subscriptions persist — and never rebuilds on mere
/// focus/title/icon changes (those flow through the shared window instances).
/// </summary>
public sealed class TaskbarItemsProjector : IDisposable
{
    // A view supplies the ungrouped capacity of its own strip. Before first measure keep all rows.
    private int _capacity = int.MaxValue;
    public void SetCapacity(int capacity)
    {
        capacity = Math.Max(0, capacity);
        if (_capacity == capacity) return;
        _capacity = capacity;
        if (_mode == TaskbarGroupingMode.WhenFull) RePlan();
    }

    private readonly ObservableCollection<TaskItemViewModel> _source;
    internal Func<TaskItemViewModel, string?>? ResolvePin { get; set; }
    internal void RefreshPins() => RePlan();
    private Func<TaskItemViewModel, bool>? _displayFilter;
    internal void OnDisplay(Func<TaskItemViewModel, bool>? include)
    {
        if (_displayFilter == null && include == null) return;
        _displayFilter = include;
        RePlan();
    }

    private bool _anchorPins;
    public void SetAnchorPins(bool enabled)
    {
        if (_anchorPins == enabled) return;
        _anchorPins = enabled;
        RePlan();
    }
    private TaskbarGroupingMode _mode;
    private TaskbarWindowSort _sort = TaskbarWindowSort.OpenOrder;
    private bool _windowlessLast;
    private bool _showOtherSpaces = true;
    /// <summary>bevel-be86: pinned bundle ids in pin order. A pin whose app already has a source entry
    /// (a real window or a running-windowless presence entry) is covered by that entry — never duplicated.</summary>
    private IReadOnlyList<string> _pinnedApps = Array.Empty<string>();
    /// <summary>bevel-be86: factory for the synthetic button of a pinned app with no source entry.</summary>
    private Func<string, TaskItemViewModel>? _createPinned;
    /// <summary>bevel-be86: pinned-button VMs by bundle id, reused across re-plans so the button keeps
    /// its identity (width/animation state, loaded icon) instead of rebuilding on every plan.</summary>
    private readonly Dictionary<string, TaskItemViewModel> _pinnedItems = new(StringComparer.Ordinal);

    public TaskbarItemsProjector(ObservableCollection<TaskItemViewModel> source, TaskbarGroupingMode mode = TaskbarGroupingMode.Never)
    {
        _source = source;
        _mode = mode;
        _source.CollectionChanged += OnSourceChanged;
        RePlan();
    }

    /// <summary>The display items — a mix of single-window buttons and app groups. Bound by the view.</summary>
    public ObservableCollection<ITaskbarItem> Items { get; } = new();

    /// <summary>Sets the grouping mode and re-plans immediately.</summary>
    public void SetGrouping(TaskbarGroupingMode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        RePlan();
    }

    /// <summary>Sets the button sort mode + the windowless-apps-last toggle and re-plans immediately.</summary>
    public void SetSort(TaskbarWindowSort sort, bool windowlessLast)
    {
        if (_sort == sort && _windowlessLast == windowlessLast) return;
        _sort = sort;
        _windowlessLast = windowlessLast;
        RePlan();
    }

    /// <summary>bevel-jt30: whether windows on other Spaces get a button. Applies live; a windowless
    /// app-presence entry is never filtered. Re-plans immediately.</summary>
    public void SetShowOtherSpaces(bool show)
    {
        if (_showOtherSpaces == show) return;
        _showOtherSpaces = show;
        RePlan();
    }

    /// <summary>bevel-be86: sets the pinned apps (bundle ids, pin order) and re-plans immediately.
    /// Pinned apps with no window in the source get a synthetic button from <paramref name="createPinned"/>;
    /// pins covered by a real window or a running-windowless presence entry add nothing (no duplicate).
    /// An empty/null list unpins everything (the synthetic buttons leave the strip).
    /// Note on ORDER: pin order is only preserved while the sort is <see cref="TaskbarWindowSort.OpenOrder"/> —
    /// any other sort (Name/Colour) or windowless-last re-orders the whole strip INCLUDING the synthetic
    /// pin buttons (<see cref="SortItems"/> does not exempt pins).</summary>
    public void SetPinnedApps(IEnumerable<string>? pins, Func<string, TaskItemViewModel>? createPinned)
    {
        _pinnedApps = pins?.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.Ordinal).ToArray()
            ?? Array.Empty<string>();
        _createPinned = createPinned;
        // Drop cached buttons for pins that are gone — their next RePlan removes them from Items.
        foreach (var gone in _pinnedItems.Keys.Where(k => !_pinnedApps.Contains(k)).ToList())
            _pinnedItems.Remove(gone);
        RePlan();
    }

    private void OnSourceChanged(object? sender, NotifyCollectionChangedEventArgs e) => RePlan();

    private void RePlan()
    {
        UpdateHueSubscriptions();   // keep colour-sort re-ordering fresh as icons load
        // bevel-jt30: filter in the PROJECTION (the helper keeps sending everything — activation and
        // WorkAreaMitigator still need other-Space windows). App-presence entries are never filtered.
        IReadOnlyList<TaskItemViewModel> visible = _showOtherSpaces && _displayFilter == null
            ? _source
            : _source.Where(w => w.IsAppPresence || ((_showOtherSpaces || !w.IsOnOtherSpace)
                && (_displayFilter == null || _displayFilter(w)))).ToArray();
        string[] uncovered = [];
        if (_pinnedApps.Count > 0 && _createPinned != null)
        {
            var covered = new HashSet<string>(StringComparer.Ordinal);
            foreach (var w in visible)
            {
                var pin = ResolvePin == null ? w.BundleId ?? w.AppId : ResolvePin(w);
                if (pin != null) covered.Add(pin);
            }
            uncovered = _pinnedApps.Where(p => !covered.Contains(p)).ToArray();
        }
        var plan = TaskbarGrouping.Plan(visible, _mode != TaskbarGroupingMode.Never,
            _mode == TaskbarGroupingMode.WhenFull ? Math.Max(0, _capacity - uncovered.Length) : 0);

        // Reuse existing group view-models by key so width/animation + child subscriptions survive.
        var existingGroups = Items.OfType<TaskGroupViewModel>().ToDictionary(g => g.GroupKey);

        var desired = new List<ITaskbarItem>(plan.Count);
        foreach (var entry in plan)
        {
            if (entry.IsGroup)
            {
                if (!existingGroups.TryGetValue(entry.Key, out var group))
                    group = new TaskGroupViewModel(entry.AppId!, entry.Key);
                group.SyncChildren(entry.Windows);
                desired.Add(group);
            }
            else
            {
                desired.Add(entry.Windows[0]);   // the window's own VM — identity preserved
            }
        }

        // bevel-be86: pinned apps render as buttons even with no window. A pin whose app already has a
        // live VISIBLE entry (a real window or a running-windowless presence entry, matched on bundle id
        // or app id) is covered by that entry — the pin only guarantees the button exists, it never
        // duplicates it. So "pin while running" adds no button, and "unpin a running app" leaves the
        // window's button in place. The covered set is built from the VISIBLE items (respecting
        // showOtherSpaces), not the unfiltered source — a window hidden by the other-Spaces filter must
        // not cover its pin (bevel-be86 review). A CLOSING window still covers its pin until the removal
        // commits, so its exit animation never flashes a duplicate synthetic button.
        foreach (var pin in uncovered)
        {
            if (!_pinnedItems.TryGetValue(pin, out var pinned))
                _pinnedItems[pin] = pinned = _createPinned!(pin);
            desired.Add(pinned);
        }

        // Order the strip per the user's sort + windowless-last preference (bevel-ww71 follow-up). Stable:
        // within an equal key items keep their open order, so the classic positional feel survives when
        // sort is OpenOrder, and Name/windowless-last only reorder what they must.
        if (_windowlessLast || _sort != TaskbarWindowSort.OpenOrder)
            desired = SortItems(desired);

        if (_anchorPins && _pinnedApps.Count > 0)
        {
            // Reserve exactly one representative for each pin. Extra windows keep their normal order.
            var slots = new Dictionary<string, ITaskbarItem>(StringComparer.Ordinal);
            foreach (var item in desired)
            {
                var member = item is TaskGroupViewModel g ? g.Windows.FirstOrDefault() : item as TaskItemViewModel;
                if (member == null) continue;
                var key = ResolvePin != null ? ResolvePin(member) : member.BundleId ?? member.AppId;
                if (key != null && _pinnedApps.Contains(key)) slots.TryAdd(key, item);
            }
            var ordered = _pinnedApps.Where(slots.ContainsKey).Select(k => slots[k]).ToList();
            var claimed = ordered.ToHashSet();
            ordered.AddRange(desired.Where(i => !claimed.Contains(i)));
            desired = ordered;
        }

        // Apply in place: remove vanished items (detaching group child subscriptions), then move/insert
        // to match desired order. A full clear would drop bindings and restart the width animations.
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (!desired.Contains(Items[i]))
            {
                if (Items[i] is TaskGroupViewModel g)
                    g.SyncChildren(Array.Empty<TaskItemViewModel>());   // unsubscribe its children
                Items.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var cur = Items.IndexOf(desired[i]);
            if (cur == i) continue;
            if (cur >= 0) Items.Move(cur, i);
            else Items.Insert(i, desired[i]);
        }
    }

    /// <summary>Stable sort: primary = windowless (app-presence) buttons last when enabled; secondary =
    /// the sort mode; tertiary = original (open) order, so equal-key items don't shuffle.</summary>
    private List<ITaskbarItem> SortItems(List<ITaskbarItem> items)
        => items
            .Select((it, i) => (it, i))
            .OrderBy(x => _windowlessLast && IsWindowless(x.it) ? 1 : 0)
            .ThenBy(x => _sort == TaskbarWindowSort.Name ? SortName(x.it) : string.Empty, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => _sort == TaskbarWindowSort.Colour ? IconHue(x.it) : 0d)
            .ThenBy(x => x.i)
            .Select(x => x.it)
            .ToList();

    /// <summary>A group always has windows, so only a single app-presence button counts as windowless.</summary>
    private static bool IsWindowless(ITaskbarItem it) => it is TaskItemViewModel { IsAppPresence: true };

    /// <summary>App name for the Name sort, falling back to a window's title.</summary>
    private static string SortName(ITaskbarItem it) => it switch
    {
        TaskGroupViewModel g => g.DisplayName,
        TaskItemViewModel t => string.IsNullOrEmpty(t.AppId) ? t.Title : t.AppName,
        _ => string.Empty,
    };

    // ── Colour sort (a rainbow taskbar) ─────────────────────────────────────

    /// <summary>Icon hue (0–360, red→violet) for the Colour sort; items with no colourful icon (still
    /// loading, greyscale, transparent) sort to the end.</summary>
    private static double IconHue(ITaskbarItem it) => it switch
    {
        TaskItemViewModel t => HueOf(t.IconSource),
        TaskGroupViewModel g => HueOf(g.IconSource),
        _ => double.MaxValue,
    };

    // Icons are cached per bundle id and reused, so cache the hue per Bitmap and only pixel-scan once.
    private static readonly ConditionalWeakTable<Bitmap, object> _hueCache = new();

    private static double HueOf(Bitmap? bmp)
    {
        if (bmp is null) return double.MaxValue;
        if (_hueCache.TryGetValue(bmp, out var cached)) return (double)cached;
        var hue = ComputeHue(bmp);
        _hueCache.AddOrUpdate(bmp, hue);
        return hue;
    }

    /// <summary>Dominant hue of an icon: the saturation-and-alpha-weighted average of its opaque pixels,
    /// so a mostly-grey icon with one coloured accent sorts by the accent, not muddy grey.</summary>
    internal static double ComputeHue(Bitmap bmp)
    {
        try
        {
            var size = bmp.PixelSize;
            if (size.Width <= 0 || size.Height <= 0) return double.MaxValue;
            int stride = size.Width * 4;
            var buffer = new byte[stride * size.Height];
            var handle = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try { bmp.CopyPixels(new PixelRect(0, 0, size.Width, size.Height), handle.AddrOfPinnedObject(), buffer.Length, stride); }
            finally { handle.Free(); }

            double r = 0, g = 0, b = 0, wsum = 0;
            for (int i = 0; i + 3 < buffer.Length; i += 4)   // BGRA
            {
                byte a = buffer[i + 3];
                if (a < 32) continue;
                double bb = buffer[i] / 255.0, gg = buffer[i + 1] / 255.0, rr = buffer[i + 2] / 255.0;
                double max = Math.Max(rr, Math.Max(gg, bb)), min = Math.Min(rr, Math.Min(gg, bb));
                double sat = max <= 0 ? 0 : (max - min) / max;
                double w = sat * (a / 255.0);
                r += rr * w; g += gg * w; b += bb * w; wsum += w;
            }
            if (wsum < 1e-6) return double.MaxValue;   // greyscale / transparent → sort last
            return RgbToHue(r / wsum, g / wsum, b / wsum);
        }
        catch { return double.MaxValue; }
    }

    /// <summary>RGB (0–1) → hue in degrees (0–360). Grey returns 0.</summary>
    internal static double RgbToHue(double r, double g, double b)
    {
        double max = Math.Max(r, Math.Max(g, b)), min = Math.Min(r, Math.Min(g, b)), d = max - min;
        if (d < 1e-6) return 0;
        double h = max == r ? ((g - b) / d) % 6 : max == g ? (b - r) / d + 2 : (r - g) / d + 4;
        h *= 60;
        return h < 0 ? h + 360 : h;
    }

    // When ordering by colour, an icon that loads AFTER the plan must re-order the strip — subscribe to
    // each source item's IconSource change while (and only while) colour sort is active.
    private readonly HashSet<TaskItemViewModel> _hueSubs = new();

    private void UpdateHueSubscriptions()
    {
        // Always subscribed: besides the colour-sort icon re-plan, bevel-jt30 needs IsOnOtherSpace
        // changes to re-plan the projection when other-Space filtering is on.
        var current = new HashSet<TaskItemViewModel>(_source);
        foreach (var gone in _hueSubs.Where(t => !current.Contains(t)).ToList())
        {
            gone.PropertyChanged -= OnItemPropertyChanged;
            _hueSubs.Remove(gone);
        }
        foreach (var t in _source)
            if (_hueSubs.Add(t)) t.PropertyChanged += OnItemPropertyChanged;
    }

    private void OnItemPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_sort == TaskbarWindowSort.Colour && e.PropertyName == nameof(TaskItemViewModel.IconSource))
            RePlan();
        if (_sort == TaskbarWindowSort.Name && e.PropertyName == nameof(TaskItemViewModel.AppName))
            RePlan();
        // bevel-jt30: a window that moved spaces appears/vanishes from the strip (when filtering).
        if (_displayFilter != null && e.PropertyName == nameof(TaskItemViewModel.Bounds))
            RePlan();
        if (!_showOtherSpaces && e.PropertyName == nameof(TaskItemViewModel.IsOnOtherSpace))
            RePlan();
        // bevel-be86 review: a window's bundle id can be LEARNED after its VM was built (the platform
        // attaches it late) — Update re-keys the VM in place, and the changed key decides which pin the
        // window covers, so re-plan: a duplicate synthetic pin button heals (or a newly-covered pin
        // drops out of the strip).
        if (e.PropertyName == nameof(TaskItemViewModel.BundleId))
            RePlan();
    }

    public void Dispose()
    {
        _source.CollectionChanged -= OnSourceChanged;
        foreach (var t in _hueSubs) t.PropertyChanged -= OnItemPropertyChanged;
        _hueSubs.Clear();
        foreach (var g in Items.OfType<TaskGroupViewModel>())
            g.SyncChildren(Array.Empty<TaskItemViewModel>());
        Items.Clear();
        _pinnedItems.Clear();   // bevel-be86
    }
}
