using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Bevel.Taskbar;

/// <summary>
/// The Start menu's type-to-search strip (bevel-pr4l, extracted from StartMenu.axaml): the live query +
/// match count shown above the menu body while the user types with the menu open. One control, two
/// frames switched by <see cref="Avalonia.StyledElement.Classes"/> — "classic" (the Win2000 sunken field)
/// or "luna" (the rounded Luna field). The host sets <see cref="Query"/> / <see cref="CountText"/> per
/// keystroke and toggles <c>IsVisible</c>; both layouts host their own instance.
/// </summary>
public partial class StartSearchStrip : UserControl
{
    public static readonly StyledProperty<string?> QueryProperty =
        AvaloniaProperty.Register<StartSearchStrip, string?>(nameof(Query));

    public static readonly StyledProperty<string?> CountTextProperty =
        AvaloniaProperty.Register<StartSearchStrip, string?>(nameof(CountText));

    /// <summary>The live query text shown in the field.</summary>
    public string? Query
    {
        get => GetValue(QueryProperty);
        set => SetValue(QueryProperty, value);
    }

    /// <summary>The match count ("2 matches", "no matches") shown beside the query.</summary>
    public string? CountText
    {
        get => GetValue(CountTextProperty);
        set => SetValue(CountTextProperty, value);
    }

    /// <summary>bevel-vzku: raised when the user edits the field itself (typing once it holds focus,
    /// paste, IME, clicking in and deleting). The host feeds this back as the query. NOT raised for the
    /// host's own <see cref="Query"/> writes — those are echoes, not edits.</summary>
    public event Action<string>? QueryEdited;

    private bool _echoing;

    /// <summary>The field of the visible frame (the classic or luna one, per class).</summary>
    private TextBox? ActiveBox => Classes.Contains("luna") ? Blue2001SearchText : ClassicSearchText;

    /// <summary>bevel-vzku: move keyboard focus into the visible field, caret at the end, so the NEXT
    /// keystroke lands in it. Called when a search starts: the first letter hides the menu column that held
    /// focus, and without this focus fell out of the popup and every later letter was lost.</summary>
    public void FocusField()
    {
        if (ActiveBox is not { } box) return;
        // The strip was made visible in the same pass that calls this, and a control that is not yet
        // effectively visible refuses focus. Focus now if it can, and again once layout has realised it.
        if (!FocusAtEnd(box))
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (IsEffectivelyVisible) FocusAtEnd(box);
            }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Focus with the caret after the text and NOTHING selected. Not NavigationMethod.Tab: a
    /// TextBox select-alls on a Tab focus, so the next keystroke would REPLACE the first letter instead of
    /// following it ("cal" typed → "al").</summary>
    private static bool FocusAtEnd(TextBox box)
    {
        if (!box.Focus(NavigationMethod.Unspecified)) return false;
        var end = box.Text?.Length ?? 0;
        box.SelectionStart = end;
        box.SelectionEnd = end;
        box.CaretIndex = end;
        return true;
    }

    public StartSearchStrip()
    {
        InitializeComponent();
        foreach (var box in new[] { ClassicSearchText, Blue2001SearchText })
            box.TextChanged += (_, _) => { if (!_echoing) QueryEdited?.Invoke(box.Text ?? ""); };
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // Both frames carry their own field (only one is visible per class); keep both in sync so
        // switching the class mid-search never shows a stale query. The named fields can still be null
        // before InitializeComponent runs, so guard each write.
        if (change.Property == QueryProperty)
        {
            _echoing = true;
            try
            {
                Echo(ClassicSearchText, Query);
                Echo(Blue2001SearchText, Query);
            }
            finally { _echoing = false; }
        }
        else if (change.Property == CountTextProperty)
        {
            if (ClassicSearchCount is not null) ClassicSearchCount.Text = CountText;
            if (Blue2001SearchCount is not null) Blue2001SearchCount.Text = CountText;
        }
    }

    /// <summary>Writes the host's query into a field without disturbing an edit in progress: an unchanged
    /// text keeps the caret where the user put it; a changed one (a keystroke the menu took before the field
    /// had focus) parks the caret at the end, where the next letter belongs.</summary>
    private static void Echo(TextBox? box, string? text)
    {
        if (box is null || box.Text == text) return;
        box.Text = text;
        box.CaretIndex = text?.Length ?? 0;
    }
}
