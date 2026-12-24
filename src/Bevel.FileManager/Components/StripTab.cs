using Avalonia.Automation;
using Avalonia.Automation.Peers;
using Avalonia.Automation.Provider;
using Avalonia.Controls;

namespace Bevel.FileManager.Components;

/// <summary>One tab in <see cref="TabStrip"/>. Tells a screen reader that it is a tab and whether it is the active one.</summary>
internal sealed class StripTab : Border
{
    private bool _isActive;

    public required Action Activate { get; init; }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            ControlAutomationPeer.FromElement(this)?.RaisePropertyChangedEvent(
                SelectionItemPatternIdentifiers.IsSelectedProperty, !value, value);
        }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(StripTab owner) : ControlAutomationPeer(owner), ISelectionItemProvider
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TabItem;
        public bool IsSelected => owner.IsActive;
        public ISelectionProvider? SelectionContainer => null;
        public void Select() => owner.Activate();
        public void AddToSelection() => Select();
        public void RemoveFromSelection() { }
    }
}
