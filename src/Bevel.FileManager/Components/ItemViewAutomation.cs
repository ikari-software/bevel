using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;
using Avalonia.VisualTree;

namespace Bevel.FileManager.Components;

/// <summary>
/// Layout-transparent wrapper placed at the root of every ItemView row template. Its sole job is to
/// carry accessibility semantics the bare Border/StackPanel/Grid roots could not: a ListItem control
/// type, an accessible name (bound to <see cref="ItemViewModel.DisplayName"/>), and a SelectionItem
/// pattern reflecting <see cref="ItemViewModel.IsSelected"/> — so a screen reader announces each row's
/// name and selected state (bevel-6zs6). Before this the file list was a bare ItemsControl of
/// non-control elements and was unusable via assistive tech.
///
/// <see cref="Decorator"/> adds no border/padding and arranges its single child to fill its own bounds,
/// so it is visually and behaviourally invisible — the row templates' layout, the marquee/Hit rect
/// testing (which measures the realized <c>ContentPresenter</c>, not this child), and rename all work
/// unchanged.
/// </summary>
internal sealed class ItemRow : Decorator
{
    public ItemRow()
    {
        Focusable = true;      // a screen reader follows the focus; ItemView moves it with the cursor
        IsTabStop = false;     // Tab stops at the list, not at each row
        FocusAdorner = null;   // the highlight shows it
    }

    /// <summary>Runs when the row loses the focus, also when it does so by leaving the tree, where events no longer
    /// reach the list.</summary>
    public Action? FocusLost { get; set; }

    protected override void OnLostFocus(Avalonia.Interactivity.RoutedEventArgs e)
    {
        base.OnLostFocus(e);
        FocusLost?.Invoke();
    }

    /// <summary>Tells a screen reader that is listening that the row was selected or deselected.</summary>
    public void AnnounceSelection(bool selected)
        => ControlAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
            SelectionItemPatternIdentifiers.IsSelectedProperty, !selected, selected);

    protected override AutomationPeer OnCreateAutomationPeer() => new ItemRowAutomationPeer(this);
}

/// <summary>Reports a row as an accessible ListItem whose name is the file's DisplayName and whose
/// SelectionItem state mirrors the view-model's IsSelected. Selection here is Bevel's own rect/marquee
/// model (not an Avalonia <c>Selector</c>), so the built-in <see cref="ListItemAutomationPeer"/> — which
/// reads a parent Selector — cannot be reused; this minimal peer bridges to <see cref="ItemView"/>.</summary>
internal sealed class ItemRowAutomationPeer : ControlAutomationPeer, ISelectionItemProvider
{
    public ItemRowAutomationPeer(ItemRow owner) : base(owner) { }

    private ItemViewModel? Vm => Owner.DataContext as ItemViewModel;
    private ItemView? View => Owner.FindAncestorOfType<ItemView>();

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

    protected override string GetNameCore()
    {
        var name = base.GetNameCore();   // AutomationProperties.Name (bound to DisplayName) when applied
        return string.IsNullOrEmpty(name) ? Vm?.DisplayName ?? string.Empty : name;
    }

    // ── ISelectionItemProvider ────────────────────────────────────────
    public bool IsSelected => Vm?.IsSelected == true;

    // Bevel's selection isn't an ISelectionProvider container; a null container is valid and macOS
    // AX still surfaces IsSelected (AXSelected) from the item pattern.
    public ISelectionProvider? SelectionContainer => null;

    public void Select()
    {
        if (Vm is { } vm) View?.SelectPath(vm.Path);
    }

    // Single-item actuation: focusing/selecting a row moves selection to it. Bevel exposes no public
    // "add one path to the current selection" primitive, so AddToSelection degrades to Select and
    // RemoveFromSelection is a no-op rather than a fabricated behaviour.
    public void AddToSelection() => Select();
    public void RemoveFromSelection() { }
}

/// <summary>The Filer file list. A trivial <see cref="ItemsControl"/> subclass that only overrides its
/// automation peer to report a List control type, so the rows' ListItem peers sit under a proper List
/// container. No behavioural change — virtualization, panels, templates and selection are untouched.</summary>
internal sealed class ItemList : ItemsControl
{
    // Avalonia resolves a control's default ControlTheme/template by its StyleKey (exact type). Without
    // this, the ItemList subclass would find no ItemsControl theme, get no template/ItemsPresenter, and
    // realize no containers — so keep using ItemsControl's theme.
    protected override System.Type StyleKeyOverride => typeof(ItemsControl);

    protected override AutomationPeer OnCreateAutomationPeer() => new ItemListAutomationPeer(this);

    /// <summary>The revealed item's whole name draws over the rows below it, so its container paints
    /// above its siblings (bevel-m9jy). Hooked per item via <see cref="Bevel.UI.InpcBind"/> (AOT-safe,
    /// no reflection Binding — bevel-gww.9), so a recycled container picks up the right value for
    /// its new item and detaches cleanly when recycled. Recycled containers stay attached in the
    /// virtualizing panel, so the previous item's handle is disposed before re-attaching — otherwise
    /// each recycle would stack another handler onto the view-model.</summary>
    // Last InpcBind handle per container; the container itself is the weak key, so entries die with it.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Control, IDisposable> s_handles = new();

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        base.PrepareContainerForItemOverride(container, item, index);
        if (container.DataContext is ItemViewModel vm)
        {
            if (s_handles.TryGetValue(container, out var previous))
                previous.Dispose();   // recycled container: drop the old item's subscription first
            s_handles.AddOrUpdate(container, Bevel.UI.InpcBind.Attach(container, vm, nameof(ItemViewModel.ShowFullName),
                () => container.ZIndex = vm.ShowFullName ? 1 : 0));
        }
    }
}

internal sealed class ItemListAutomationPeer : ItemsControlAutomationPeer
{
    public ItemListAutomationPeer(ItemsControl owner) : base(owner) { }

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;
}
