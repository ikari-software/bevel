using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Bevel.Core.Vfs;
using Bevel.Pal.Abstractions;
using Bevel.UI;

namespace Bevel.FileManager.Components;

public partial class ItemView : UserControl
{
    public static readonly StyledProperty<ViewMode> ViewModeProperty =
        AvaloniaProperty.Register<ItemView, ViewMode>(nameof(ViewMode), ViewMode.LargeIcons);

    public static readonly StyledProperty<IReadOnlyList<IVfsNode>?> ItemsProperty =
        AvaloniaProperty.Register<ItemView, IReadOnlyList<IVfsNode>?>(nameof(Items));

    public static readonly StyledProperty<ItemViewModel?> SelectedItemProperty =
        AvaloniaProperty.Register<ItemView, ItemViewModel?>(nameof(SelectedItem));

    // Details-view column widths — shared source of truth so the header and every row
    // stay aligned, and a header drag-grip can resize both live (see OnColResize).
    public static readonly StyledProperty<GridLength> SizeColWidthProperty =
        AvaloniaProperty.Register<ItemView, GridLength>(nameof(SizeColWidth), new GridLength(80));
    public static readonly StyledProperty<GridLength> TypeColWidthProperty =
        AvaloniaProperty.Register<ItemView, GridLength>(nameof(TypeColWidth), new GridLength(120));
    public static readonly StyledProperty<GridLength> DateColWidthProperty =
        AvaloniaProperty.Register<ItemView, GridLength>(nameof(DateColWidth), new GridLength(140));

    public ViewMode ViewMode { get => GetValue(ViewModeProperty); set => SetValue(ViewModeProperty, value); }
    public IReadOnlyList<IVfsNode>? Items { get => GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    public ItemViewModel? SelectedItem { get => GetValue(SelectedItemProperty); set => SetValue(SelectedItemProperty, value); }
    public GridLength SizeColWidth { get => GetValue(SizeColWidthProperty); set => SetValue(SizeColWidthProperty, value); }
    public GridLength TypeColWidth { get => GetValue(TypeColWidthProperty); set => SetValue(TypeColWidthProperty, value); }
    public GridLength DateColWidth { get => GetValue(DateColWidthProperty); set => SetValue(DateColWidthProperty, value); }

    /// <summary>The full multi-selection in click order (last = focus). Read by the controller at command time.</summary>
    public IReadOnlyList<ItemViewModel> SelectedItems => _selectedOrder;

    /// <summary>Select a single item by path (controller/agent-driven selection; also used to
    /// preview selection in the render harness). No-op if the path isn't present.</summary>
    public void SelectPath(VfsPath path)
    {
        var vm = _viewModels.FirstOrDefault(v => v.Path == path);
        if (vm is null) return;
        SelectOne(vm);
        ShowAfterLayout(vm);
    }

    /// <summary>Select every listed path (controller/agent-driven, e.g. reveal). Paths not present
    /// are skipped; the last one present becomes the focus/anchor.</summary>
    public void SelectPaths(IEnumerable<VfsPath> paths)
    {
        ClearSel();
        ItemViewModel? last = null;
        foreach (var path in paths)
        {
            var vm = _viewModels.FirstOrDefault(v => v.Path == path);
            if (vm is not null) { AddSel(vm); last = vm; }
        }
        SelectedItem = last;
        _anchor = _cursor = last;
        RaiseSelection();
        ShowAfterLayout(last);
    }

    /// <summary>Scrolls a row into view once the current changes have been laid out.</summary>
    void ShowAfterLayout(ItemViewModel? vm)
    {
        if (vm is null) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (Idx(vm) is var i and >= 0) ScrollToIndex(i);
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>Edit → Select All (also Ctrl+A). Clears first so the order list can't gather dupes.</summary>
    public void SelectAll()
    {
        ClearSel();
        foreach (var vm in _viewModels) AddSel(vm);
        SelectedItem = _selectedOrder.Count > 0 ? _selectedOrder[^1] : null;
        RaiseSelection();
    }

    /// <summary>Edit → Invert Selection: select everything currently unselected and vice-versa.</summary>
    public void InvertSelection()
    {
        foreach (var vm in _viewModels.ToList())
        {
            if (vm.IsSelected) RemSel(vm); else AddSel(vm);
        }
        SelectedItem = _selectedOrder.Count > 0 ? _selectedOrder[^1] : null;
        RaiseSelection();
    }

    private readonly SortedItemList _viewModels = new();
    // List-view column width follows the names (bevel-3fgd); fed every DisplayName that enters the list.
    private readonly NameColumnSizer _nameSizer = new();
    private readonly HashSet<ItemViewModel> _selected = new();
    private readonly List<ItemViewModel> _selectedOrder = new();
    private ItemViewModel? _anchor;
    private ItemViewModel? _cursor;   // bevel-onyp item 6: the cursor is the ROW, not an index — streamed
    // inserts above it can't shift what the next key targets. Index computed on demand via Idx(_cursor).
    private bool _cursorUnvisited;   // the cursor row took the place of a removed one: the next key goes to it, not past it

    private readonly Stopwatch _typeClock = Stopwatch.StartNew();
    private const int TypeResetMs = 700;
    private readonly Bevel.Core.Input.TypeToFind _typeToFind;

    // Real icons and content previews (bevel-ioxx). The icon pipeline is per window;
    // the preview cache is per LISTING (ResetItems builds a fresh one) so a folder's
    // decoded thumbnails die with the folder instead of accumulating for the process.
    private IconLoader? _iconLoader;
    private IThumbnailProvider? _thumbnailProvider;
    private PreviewLoader? _previewLoader;

    /// <summary>Give the rows an icon pipeline and a thumbnail backend (bevel-ioxx). Pass null for
    /// either to keep vector glyphs; only Thumbnails view ever asks for a content preview.</summary>
    public void SetImageLoaders(IconLoader? icons, IThumbnailProvider? thumbnails)
    {
        _iconLoader = icons;
        _thumbnailProvider = thumbnails;
        _previewLoader = null;
    }

    /// <summary>Thumbnails view decodes at 2× its 96 DIP cell so previews stay crisp on Retina.</summary>
    const int PreviewPixelSize = 192;

    /// <summary>The native path behind a row, when it is a local file (the only thing the PAL can load).</summary>
    static string? LocalPathOf(ItemViewModel vm) => vm.Path.Scheme == "file" ? vm.Path.Value : null;

    /// <summary>A row's icon: a real bitmap where the file owns one, else the theme's glyph. Only the
    /// Thumbnails template asks for a preview.</summary>
    ItemImage Image(ItemViewModel vm, int size, bool preview = false) => new(_iconLoader, _previewLoader)
    {
        Key = vm.IconKey,
        Size = size,
        LocalPath = LocalPathOf(vm),
        Stamp = vm.Modified?.UtcTicks ?? 0,
        WantPreview = preview,
    };

    private Point _marqueeOrigin;    // where the band started, in ItemsPresenter (scrolled content) coordinates
    private Point _marqueePointer;   // the pointer, in ItemsScroller coordinates
    private Rect _marqueeBand;       // in ItemsPresenter coordinates
    private bool _marqueeDragging;
    private readonly Avalonia.Threading.DispatcherTimer _marqueeScroll = new() { Interval = TimeSpan.FromMilliseconds(30) };

    private Point _dragStart;
    private bool _dragArmed;
    private ItemViewModel? _narrowTo;   // the item a click on a multi-selection ends up selecting
    /// <summary>The selection's IStorageItems, resolved from the PRESS so the OS file list is ready
    /// before the drag threshold is crossed (bevel-u2x6).</summary>
    private System.Threading.Tasks.Task<IStorageItem[]>? _dragStorageTask;
    /// <summary>The selection being dragged out of THIS view, for the life of the drag session; null
    /// otherwise. Each Filer window is its own process, so this identifies a within-window drag only.</summary>
    private List<VfsPath>? _ownDragPaths;

    private TextBox? _renameBox;
    private ItemViewModel? _renaming;
    private ScrollViewer? _renameScroller;
    private readonly FuncDataTemplate<ItemViewModel> _detailsTpl;

    private SortColumn _sortCol = SortColumn.Name;
    private bool _sortAsc = true;

    public event EventHandler<ItemActivatedEventArgs>? ItemActivated;

    /// <summary>Space on a selection asks for a lightweight preview (macOS Quick Look), distinct from
    /// activation (Enter / double-click), which opens the file or navigates the folder.</summary>
    public event EventHandler<ItemActivatedEventArgs>? PreviewRequested;
    public event EventHandler<DropEventArgs>? DropRequested;
    public event EventHandler<RenameCommittedEventArgs>? RenameCommitted;
    public event EventHandler<FileContextRequestedEventArgs>? ItemContextRequested;

    // Expose named controls for tests
    public Avalonia.Controls.ItemsControl ItemsControl => ItemsPresenter;
    public Avalonia.Controls.Border ColumnHeaderBorder => ColumnHeaders;
    public Grid DetailsHeaderGrid => HeaderGrid;

    internal enum SortColumn { Name, Size, Type, Modified }

    public ItemView()
    {
        InitializeComponent();
        PointerPressed += OnBgPointerPressed;
        PointerMoved += OnBgPointerMoved;
        PointerReleased += OnBgPointerReleased;
        PointerCaptureLost += (_, _) => FinishMarquee();
        DetachedFromVisualTree += (_, _) => EndMarquee();
        _marqueeScroll.Tick += (_, _) => ScrollMarquee();
        KeyDown += OnKeyDown;
        // A focused row sits inside the scroller, which would take PageUp and PageDown for itself.
        ItemsPresenter.KeyDown += (s, e) => { if (e.Source is ItemRow) OnKeyDown(s, e); };
        TextInput += OnTextInput;   // type-ahead reads real characters (digits/accents), not Key decoding
        // Focus-visible cue: a low-vision keyboard user needs to see WHERE focus is even before they
        // move the selection. Show a subtle dotted rectangle whenever the list holds focus with nothing
        // selected; it disappears the moment a selection exists (the navy highlight then shows focus).
        ItemsScroller.ScrollChanged += OnItemsScrollChanged;
        GotFocus += (_, _) => UpdateFocusCue();
        LostFocus += (_, _) => UpdateFocusCue();
        _typeToFind = new(() => _typeClock.ElapsedMilliseconds, TypeResetMs);
        // Without AllowDrop the OS never routes drag events here — DragOver/Drop handlers below
        // would be dead code and every drop would silently do nothing (bevel-u2x6).
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(ContextRequestedEvent, OnContextRequested);

        // Details columns: bind the header's Size/Type/Date widths to the shared properties
        // and let the header grips resize them. Rows bind the same way (BuildDetailsTemplate).
        BuildTemplates();
        _detailsTpl = BuildDetailsTemplate();
        HeaderGrid.ColumnDefinitions[1].Bind(ColumnDefinition.WidthProperty, this.GetObservable(SizeColWidthProperty));
        HeaderGrid.ColumnDefinitions[2].Bind(ColumnDefinition.WidthProperty, this.GetObservable(TypeColWidthProperty));
        HeaderGrid.ColumnDefinitions[3].Bind(ColumnDefinition.WidthProperty, this.GetObservable(DateColWidthProperty));
        SizeGrip.DragDelta += OnColResize;
        TypeGrip.DragDelta += OnColResize;
        DateGrip.DragDelta += OnColResize;
    }

    /// <summary>Drag a header grip to resize its column (min 28px); header and all rows follow.</summary>
    private void OnColResize(object? sender, VectorEventArgs e)
    {
        switch ((sender as Thumb)?.Name)
        {
            case "SizeGrip": SizeColWidth = ClampCol(SizeColWidth.Value + e.Vector.X); break;
            case "TypeGrip": TypeColWidth = ClampCol(TypeColWidth.Value + e.Vector.X); break;
            case "DateGrip": DateColWidth = ClampCol(DateColWidth.Value + e.Vector.X); break;
        }
    }

    private static GridLength ClampCol(double px) => new(Math.Max(28, px));

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);
        ApplyViewMode(ViewMode);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ViewModeProperty)
            ApplyViewMode((ViewMode)change.NewValue!);
        else if (change.Property == ItemsProperty)
            RebuildItems();
        else if (change.Property == IsKeyboardFocusWithinProperty)
            UpdateFullNameReveal();
    }

    // ── View modes ────────────────────────────────────────────────────

    private void ApplyViewMode(ViewMode mode)
    {
        // Keep the user's place: the selected item, or else what was at the top.
        ShowAfterLayout(_selectedOrder.Count > 0 ? _selectedOrder[^1] : FirstVisible());
        ColumnHeaders.IsVisible = mode == ViewMode.Details;
        RefreshSortIndicators();

        switch (mode)
        {
            case ViewMode.Details:
                // Vertical list at the pane's width. No horizontal scroll: the column header sits outside
                // the scroller and never scrolls, so a scrollable row could only drift out of line with
                // it, and an unconstrained width let a long name widen every row instead of trimming in
                // the star (Name) column (bevel-3fgd).
                SetScroll(horizontal: ScrollBarVisibility.Disabled, vertical: ScrollBarVisibility.Auto);
                ItemsPresenter.ItemsPanel = new FuncTemplate<Panel>(() =>
                    new VirtualizingStackPanel { Orientation = Orientation.Vertical });
                ItemsPresenter.ItemTemplate = _detailsTpl;
                break;
            case ViewMode.LargeIcons:
                GridScroll();
                ItemsPresenter.ItemsPanel = Wrap(CellSize(mode), Orientation.Horizontal);
                ItemsPresenter.ItemTemplate = LargeIconTpl;
                break;
            case ViewMode.SmallIcons:
                GridScroll();
                ItemsPresenter.ItemsPanel = Wrap(CellSize(mode), Orientation.Horizontal);
                ItemsPresenter.ItemTemplate = SmallIconTpl;
                break;
            case ViewMode.List:
                // Vertical flow: items fill a column top-to-bottom, then wrap to the next column.
                // Height is constrained (no vertical scroll) so it wraps into columns and the
                // overflow scrolls horizontally — the classic Filer "List" view.
                SetScroll(horizontal: ScrollBarVisibility.Auto, vertical: ScrollBarVisibility.Disabled);
                // Column width comes from the names, not the table (CellSize gives the row height).
                ItemsPresenter.ItemsPanel = Wrap(new Size(ListColumnWidth(), CellSize(mode).Height), Orientation.Vertical);
                ItemsPresenter.ItemTemplate = ListTpl;
                break;
            case ViewMode.Thumbnails:
                GridScroll();
                ItemsPresenter.ItemsPanel = Wrap(CellSize(mode), Orientation.Horizontal);
                ItemsPresenter.ItemTemplate = ThumbTpl;
                break;
        }
        _pinnedToReadingStart = true;
        UpdateFullNameReveal();
    }

    ItemViewModel? FirstVisible()
    {
        if (ItemsPresenter.ItemsPanelRoot is null || ItemsScroller.Offset == default) return null;
        var layout = CurrentLayout();
        var (line, last) = layout.LinesIn(InReadingOrder(new Rect((Point)ItemsScroller.Offset, ItemsScroller.Viewport), layout));
        int i = line * layout.PerLine;
        return line <= last && i < _viewModels.Count ? _viewModels[i] : null;
    }

    /// <summary>Mirrors a content rectangle under RTL when lines are columns, so that <see cref="WrapLayout.LinesIn"/>
    /// counts them from the reading start.</summary>
    Rect InReadingOrder(Rect r, WrapLayout layout)
        => layout.Horizontal || FlowDirection != Avalonia.Media.FlowDirection.RightToLeft ? r
            : r.WithX((ItemsPresenter.ItemsPanelRoot?.Bounds.Width ?? 0) - r.Right);

    /// <summary>RTL List view (bevel-2ncr): the panel mirrors columns inside its extent, so the reading
    /// start (index 0) is at the far RIGHT, but a ScrollViewer opens at offset 0, the far left. Keep the
    /// reading start in view while the extent grows (folder open, streaming batches) until the user
    /// scrolls away from it: only an offset that was at the old maximum (or a list that fitted) is
    /// re-pinned, so a position the user chose is left alone. Nothing to do under LTR.</summary>
    void OnItemsScrollChanged(object? _, ScrollChangedEventArgs e)
    {
        if (ViewMode != ViewMode.List || FlowDirection != Avalonia.Media.FlowDirection.RightToLeft) return;
        var sv = ItemsScroller;
        double max = Math.Max(0, sv.Extent.Width - sv.Viewport.Width);
        if (e.ExtentDelta.X != 0 || e.ViewportDelta.X != 0)
        {
            // The list grew or the pane was resized: keep the reading start in view if we were there.
            if (_pinnedToReadingStart && sv.Offset.X != max) sv.Offset = new Vector(max, sv.Offset.Y);
        }
        else if (e.OffsetDelta.X != 0)
        {
            // Only the offset moved: the user scrolled (or a key scrolled the selection into view).
            _pinnedToReadingStart = sv.Offset.X >= max - 1;
        }
    }

    /// <summary>RTL List only: the view is showing its reading start (the far right), so growth and
    /// resizes keep it there. Set on a reset or view switch; cleared when the user scrolls away
    /// (review #2: the old handler ignored viewport-only resizes).</summary>
    bool _pinnedToReadingStart = true;

    // Horizontal-flow icon grids wrap to the viewport WIDTH, so horizontal scroll must be off
    // (otherwise the panel is measured at infinite width and never wraps); overflow scrolls down.
    private void GridScroll() => SetScroll(horizontal: ScrollBarVisibility.Disabled, vertical: ScrollBarVisibility.Auto);

    private void SetScroll(ScrollBarVisibility horizontal, ScrollBarVisibility vertical)
    {
        ItemsScroller.HorizontalScrollBarVisibility = horizontal;
        ItemsScroller.VerticalScrollBarVisibility = vertical;
    }

    private static FuncTemplate<Panel> Wrap(Size cell, Orientation flow)
        => new(() => new VirtualizingWrapPanel { ItemWidth = cell.Width, ItemHeight = cell.Height, Orientation = flow });

    /// <summary>The List column width the current names need (100 to 360 px).</summary>
    double ListColumnWidth() => _nameSizer.Width(MeasureName);

    /// <summary>The drawn width of a name in the item label's font (FontSize 11, see NameCell).</summary>
    double MeasureName(string name)
    {
        using var layout = new Avalonia.Media.TextFormatting.TextLayout(
            name, new Typeface(FontFamily, FontStyle, FontWeight), 11, null);
        return layout.WidthIncludingTrailingWhitespace;
    }

    /// <summary>After names entered the list: in List view, widen the columns to fit them. Between
    /// resets the width only grows, so columns do not jitter while a folder streams in;
    /// <paramref name="reset"/> starts again from the current names.</summary>
    void FitListColumns(bool reset)
    {
        if (ViewMode != ViewMode.List || ItemsPresenter.ItemsPanelRoot is not VirtualizingWrapPanel p) return;
        double w = ListColumnWidth();
        p.ItemWidth = reset ? w : Math.Max(p.ItemWidth, w);
    }

    /// <summary>The cell of each view mode: the ONLY place cell sizes are written (List's column width
    /// is the exception: it follows the names, see <see cref="ListColumnWidth"/>). The wrap panels are
    /// built from it and the Details row height comes from it; navigation and scroll-into-view read
    /// the panel's <see cref="WrapLayout"/>, never these numbers directly. Details is one row per item
    /// across the pane, so its width is NaN.</summary>
    internal static Size CellSize(ViewMode mode) => mode switch
    {
        ViewMode.LargeIcons => new Size(80, 72),     // 4 margin + 32 icon + 2 spacing + 30 (two text lines) + 4 margin
        ViewMode.SmallIcons => new Size(180, 20),
        ViewMode.List => new Size(180, 18),
        ViewMode.Thumbnails => new Size(120, 142),   // 2 margin + 106 frame (1 + 4 + 96 + 4 + 1) + 2 + 30 caption + 2 margin
        _ => new Size(double.NaN, 22),   // Details
    };

    // ── Templates ─────────────────────────────────────────────────────

    // Win2000 selection: the filename label gets a Highlight-coloured bar with HighlightText text; the
    // icon is left un-highlighted, exactly like classic Filer. The colours are NOT brush objects resolved
    // here: the name cell carries the "namecell" class (plus "selected", bound to IsSelected) and the
    // styles in ItemView.axaml paint it with DynamicResource tokens, so a live theme or colour-scheme
    // switch recolours every realized row in place (bevel-5rel). No per-row event subscriptions.
    /// <summary>The filename label wrapped in a selection-highlight border (navy bar + white text
    /// when selected, plus a dotted focus outline). Used by every view mode's template. The
    /// selection/reveal state is hooked with <see cref="Bevel.UI.InpcBind"/> (AOT-safe, no
    /// reflection Binding — bevel-gww.9), not a DataContext binding.</summary>
    static Control NameCell(ItemViewModel vm, string text, TextWrapping wrap = TextWrapping.NoWrap, double maxW = 0,
        TextAlignment align = TextAlignment.Left)
    {
        var label = new NameLabel
        {
            Text = text, FontSize = 11,
            TextWrapping = wrap, TextAlignment = align,
            MaxWidth = maxW > 0 ? maxW : double.MaxValue,
            // Every cut-off name ends in an ellipsis. Wrapped names (icon views) stop at two lines of a
            // fixed 15 px, so the cell height in CellSize does not depend on the font's own metrics
            // (bevel-m9jy); NameLabel adds the ellipsis Avalonia skips when the cut falls between words.
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        // Live rename / hide-extensions: the label tracks DisplayName (bevel-onyp item 5), via the same
        // AOT-safe InpcBind as the selection highlight.
        Bevel.UI.InpcBind.Attach(label, vm, nameof(ItemViewModel.DisplayName), () => label.Text = vm.DisplayName);
        if (wrap != TextWrapping.NoWrap)
        {
            label.LineHeight = 15;
            // Two lines, or the whole name while this is the revealed item (MaxLines 0 = no limit).
            Bevel.UI.InpcBind.Attach(label, vm, nameof(ItemViewModel.ShowFullName),
                () => label.MaxLines = vm.ShowFullName ? 0 : 2);
        }

        var highlight = new Border { Child = label, Padding = new(2, 0) };
        highlight.Classes.Add("namecell");
        Bevel.UI.InpcBind.Attach(highlight, vm, nameof(ItemViewModel.IsSelected),
            () => highlight.Classes.Set("selected", vm.IsSelected));
        return highlight;
    }

    /// <summary>Icon docked left, name filling the rest of the row (bevel-3fgd). A horizontal StackPanel
    /// measured the name at unlimited width, so it never trimmed and drew over the next column; the
    /// DockPanel gives it the cell's remaining width to trim to. The highlight hugs the text (Left), so
    /// the selection bar is only as wide as the visible name.</summary>
    static Control IconAndName(Control icon, Control nameCell, Thickness margin = default)
    {
        icon.Margin = new Thickness(0, 0, 4, 0);
        DockPanel.SetDock(icon, Dock.Left);
        nameCell.HorizontalAlignment = HorizontalAlignment.Left;
        var row = new DockPanel { LastChildFill = true, Margin = margin };
        row.Children.Add(icon);
        row.Children.Add(nameCell);
        return row;
    }

    /// <summary>Wrap a row template's visual root in an <see cref="ItemRow"/> so the row exposes a
    /// ListItem automation role, an accessible name (bound to DisplayName), and a SelectionItem pattern
    /// (IsSelected) to screen readers. Decorator is layout-transparent, so the template's visuals,
    /// marquee/Hit rect-testing, and rename are unaffected (bevel-6zs6).</summary>
    static Control Row(ItemViewModel vm, Control content)
    {
        var row = new ItemRow { Child = content };
        // Tracks live DisplayName changes (rename / hide-extensions) without rebuilding the row
        // — via InpcBind (AOT-safe), not a reflection Binding (bevel-gww.9).
        Bevel.UI.InpcBind.Attach(row, vm, nameof(ItemViewModel.DisplayName),
            () => AutomationProperties.SetName(row, vm.DisplayName));
        Bevel.UI.InpcBind.Attach(row, vm, nameof(ItemViewModel.IsSelected), () => row.AnnounceSelection(vm.IsSelected));
        return row;
    }

    // Built by BuildTemplates() from the constructor: they capture this view's pipelines.
    FuncDataTemplate<ItemViewModel> LargeIconTpl = null!;
    FuncDataTemplate<ItemViewModel> SmallIconTpl = null!;
    FuncDataTemplate<ItemViewModel> ListTpl = null!;
    FuncDataTemplate<ItemViewModel> ThumbTpl = null!;

    /// <summary>The four grid/list row templates. Instance (not static) since bevel-ioxx: each row's
    /// icon is an <see cref="ItemImage"/> fed by this view's icon and preview pipelines, and only the
    /// Thumbnails template asks for a content preview.</summary>
    void BuildTemplates()
    {
        LargeIconTpl = new((vm, _) =>
        {
            if (vm is null) return new TextBlock { Text = "" };
            var s = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Spacing = 2, Margin = new(4) };
            s.Children.Add(Image(vm, 32));
            s.Children.Add(NameCell(vm, vm.DisplayName, TextWrapping.Wrap, 72, TextAlignment.Center));
            return Row(vm, s);
        });

        SmallIconTpl = new((vm, _) =>
        {
            if (vm is null) return new TextBlock { Text = "" };
            return Row(vm, IconAndName(Image(vm, 16), NameCell(vm, vm.DisplayName), new Thickness(2, 0)));
        });

        ListTpl = new((vm, _) =>
        {
            if (vm is null) return new TextBlock { Text = "" };
            return Row(vm, IconAndName(Image(vm, 16), NameCell(vm, vm.DisplayName), new Thickness(0, 1)));
        });

        ThumbTpl = new((vm, _) =>
        {
            if (vm is null) return new TextBlock { Text = "" };
            // The frame holds only the picture; the caption sits under it, outside the box (Explorer's
            // thumbnail view). The line is the light ButtonFace grey: WindowFrame (black) and ButtonShadow
            // (#808080 in the classic scheme) both drew every tile as a hard box on the white window.
            var frame = new Border { BorderThickness = new(1), Padding = new(4), Child = Image(vm, 96, preview: true) };
            frame[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Bevel.UI.ThemeTokens.BrushWindow);
            frame[!Border.BorderBrushProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Bevel.UI.ThemeTokens.BrushButtonFace);
            var s = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, Spacing = 2, Margin = new(2) };
            s.Children.Add(frame);
            s.Children.Add(NameCell(vm, vm.DisplayName, TextWrapping.Wrap, 106, TextAlignment.Center));
            return Row(vm, s);
        });
    }

    // Instance (not static) so each row's Size/Type/Date columns bind to the shared column
    // widths — a header resize then flows to every row live. Name column stays star-sized.
    private FuncDataTemplate<ItemViewModel> BuildDetailsTemplate() => new((vm, _) =>
    {
        if (vm is null) return new TextBlock { Text = "" };
        // Keep rows on the active window surface; classic details view does not add horizontal gridlines.
        var row = new Border { Padding = new(2, 1) };   // 1 + 1 vertical padding around the grid
        row[!Border.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Bevel.UI.ThemeTokens.BrushWindow);
        var g = new Grid { Height = CellSize(ViewMode.Details).Height - 2 };
        g.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        g.ColumnDefinitions.Add(BoundCol(SizeColWidthProperty));
        g.ColumnDefinitions.Add(BoundCol(TypeColWidthProperty));
        g.ColumnDefinitions.Add(BoundCol(DateColWidthProperty));
        g.Children.Add(IconAndName(Image(vm, 16), NameCell(vm, vm.DisplayName)));
        // Live cell text (bevel-onyp item 5): a surviving row's metadata changes on reconcile, so the
        // cells bind to the view-model instead of copying text once at build time.
        var sizeText = new TextBlock { [Grid.ColumnProperty] = 1, Text = vm.SizeDisplay, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch, TextAlignment = TextAlignment.Right, FontSize = 11, Margin = new(4, 0) };
        Bevel.UI.InpcBind.Attach(sizeText, vm, nameof(ItemViewModel.SizeDisplay), () => sizeText.Text = vm.SizeDisplay);
        g.Children.Add(sizeText);
        var typeText = new TextBlock { [Grid.ColumnProperty] = 2, Text = vm.TypeDescription, VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Margin = new(4, 0) };
        Bevel.UI.InpcBind.Attach(typeText, vm, nameof(ItemViewModel.TypeDescription), () => typeText.Text = vm.TypeDescription);
        g.Children.Add(typeText);
        var dateText = new TextBlock { [Grid.ColumnProperty] = 3, Text = vm.ModifiedDisplay, VerticalAlignment = VerticalAlignment.Center, FontSize = 11, Margin = new(4, 0) };
        Bevel.UI.InpcBind.Attach(dateText, vm, nameof(ItemViewModel.ModifiedDisplay), () => dateText.Text = vm.ModifiedDisplay);
        g.Children.Add(dateText);
        row.Child = g;
        return Row(vm, row);
    });

    /// <summary>A details-view column whose width tracks a shared ItemView property (live).</summary>
    private ColumnDefinition BoundCol(StyledProperty<GridLength> prop)
    {
        var c = new ColumnDefinition();
        c.Bind(ColumnDefinition.WidthProperty, this.GetObservable(prop));
        return c;
    }

    // ── Rebuild ───────────────────────────────────────────────────────

    void ResetSelectionState()
    {
        _selected.Clear(); _selectedOrder.Clear(); _marqueeHits.Clear(); _anchor = null; _cursor = null;
        _cursorUnvisited = false;
    }

    /// <summary>Clear all items and reset view. Call before streaming new items.</summary>
    public void ResetItems()
    {
        _sortChanges = null;   // abandon any background sort of the previous listing
        _pinnedToReadingStart = true;
        _nameSizer.Reset();
        FitListColumns(reset: true);
        _viewModels.Clear();
        ResetSelectionState();
        // A new listing: drop the previous folder's decoded previews (bevel-ioxx).
        _previewLoader = _thumbnailProvider is null && _iconLoader is null
            ? null
            : new PreviewLoader(_iconLoader ?? new IconLoader(null), _thumbnailProvider, PreviewPixelSize);
        ItemsPresenter.ItemsSource = _viewModels;
    }

    /// <summary>One Reset per streamed batch. Normally merge in sorted order. During a header sort
    /// the displayed rows still have the previous order, so only the worker can merge by the new key.</summary>
    public void AddItems(IReadOnlyList<IVfsNode> nodes)
    {
        if (nodes.Count == 0) return;
        var batch = new List<ItemViewModel>(nodes.Count);
        foreach (var n in nodes)
        {
            var vm = new ItemViewModel(n);
            _nameSizer.Add(vm.DisplayName);
            batch.Add(vm);
        }
        if (_sortChanges is null)
        {
            batch.Sort(Compare);
            _viewModels.MergeSorted(batch, Compare);
        }
        else
            AddDuringSort(batch);
        FitListColumns(reset: false);
    }

    // Keep new rows available for selection and for a superseding sort's snapshot. Leave the
    // existing rows in place until the worker publishes the whole order in one Reset.
    void AddDuringSort(List<ItemViewModel> batch)
    {
        var changes = _sortChanges!;
        changes.EnsureCapacity(changes.Count + batch.Count);
        foreach (var vm in batch) changes[vm] = vm.Node;
        _viewModels.AppendDuringSort(batch);
    }

    int Compare(ItemViewModel a, ItemViewModel b) => CompareItems(a, b, _sortCol, _sortAsc);

    public bool HasItems => _viewModels.Count > 0;

    /// <summary>
    /// Differentially update the list to match <paramref name="nodes"/>, keyed by path — a React-
    /// style keyed diff. Surviving rows keep their object identity (and selection); only genuinely
    /// added or removed entries mutate the collection, and metadata is refreshed in place. When the
    /// path set is unchanged (the common watcher/refresh case) nothing rebinds, so the view does
    /// not flicker. New rows go straight to their sorted position unless a worker is already
    /// reordering the list, in which case it merges them before publishing the final order.
    /// </summary>
    public void ReconcileItems(IReadOnlyList<IVfsNode> nodes)
    {
        var existing = new Dictionary<VfsPath, ItemViewModel>(_viewModels.Count);
        foreach (var vm in _viewModels) existing[vm.Path] = vm;

        var incoming = new HashSet<VfsPath>(nodes.Count);
        var refreshed = new HashSet<ItemViewModel>();
        List<ItemViewModel>? additions = null;
        foreach (var n in nodes)
        {
            incoming.Add(n.Path);
            if (existing.TryGetValue(n.Path, out var vm))
            {
                var before = vm.Node;
                vm.Update(n);                       // same row, fresh metadata (a rename lands here)
                if (!ReferenceEquals(before, n)) refreshed.Add(vm);  // realized images follow the new stamp/key (bevel-xqmf)
                // Skip the linear index lookup on unchanged keys (bevel-igb5). Only a settled list
                // has the order needed for a neighbour check and binary insert.
                if (!SameSortKey(before, n))
                {
                    if (_sortChanges is null) RepositionIfNeeded(vm);
                    else _sortChanges[vm] = n;
                }
            }
            else
            {
                vm = new ItemViewModel(n);
                if (_sortChanges is null) _viewModels.InsertSorted(vm, Compare);
                else (additions ??= new()).Add(vm);
            }
            _nameSizer.Add(vm.DisplayName);
        }
        if (additions is not null) AddDuringSort(additions);
        FitListColumns(reset: false);
        RefreshRealizedImages(refreshed);

        // Drop rows whose paths disappeared (in place — a Remove doesn't tear down the list).
        int cursor = Idx(_cursor), anchor = Idx(_anchor), selected = _selected.Count;
        for (var i = _viewModels.Count - 1; i >= 0; i--)
        {
            var vm = _viewModels[i];
            if (incoming.Contains(vm.Path)) continue;
            _sortChanges?[vm] = null;
            _viewModels.RemoveAt(i);
            _selected.Remove(vm);
            _selectedOrder.Remove(vm);
            _marqueeHits.Remove(vm);
            if (i < cursor) cursor--;
            else if (i == cursor) { _cursor = null; _cursorUnvisited = true; }
            if (i < anchor) anchor--;
            else if (i == anchor) _anchor = null;
        }

        // The keyboard carries on from the row that took a removed one's place. It isn't selected, so that
        // pressing Delete twice doesn't delete a file nobody chose.
        if (_viewModels.Count > 0)
        {
            if (cursor >= 0) _cursor ??= _viewModels[Math.Min(cursor, _viewModels.Count - 1)];
            if (anchor >= 0) _anchor ??= _viewModels[Math.Min(anchor, _viewModels.Count - 1)];
        }
        if (_selected.Count != selected)
        {
            SelectedItem = _selectedOrder.Count > 0 ? _selectedOrder[^1] : null;
            RaiseSelection();
        }
    }

    void RepositionIfNeeded(ItemViewModel vm)
    {
        int idx = _viewModels.IndexOf(vm);
        if ((idx > 0 && Compare(_viewModels[idx - 1], vm) > 0)
            || (idx < _viewModels.Count - 1 && Compare(vm, _viewModels[idx + 1]) > 0))
        {
            _viewModels.RemoveAt(idx);
            _viewModels.InsertSorted(vm, Compare);
        }
    }

    /// <summary>A realized row's ItemImage captures its path/stamp/key at template construction, so a
    /// reconciled metadata change used to leave the old thumbnail or icon on screen indefinitely.
    /// Only the handful of realized rows are touched — never the 100k backing list.</summary>
    private void RefreshRealizedImages(HashSet<ItemViewModel> vms)
    {
        if (vms.Count == 0) return;
        foreach (var c in ItemsPresenter.GetRealizedContainers())
        {
            if (c is not Control ctl || ctl.DataContext is not ItemViewModel vm || !vms.Contains(vm)) continue;
            foreach (var image in ctl.GetVisualDescendants().OfType<ItemImage>())
                image.SetInputs(LocalPathOf(vm), vm.Modified?.UtcTicks ?? 0, vm.IconKey);
        }
    }

    void RebuildItems()
    {
        _sortChanges = null;
        _viewModels.Clear();
        ResetSelectionState();
        _nameSizer.Reset();
        _pinnedToReadingStart = true;
        if (Items != null)
            foreach (var n in Items)
            {
                var vm = new ItemViewModel(n);
                _nameSizer.Add(vm.DisplayName);
                _viewModels.InsertSorted(vm, Compare);
            }
        FitListColumns(reset: true);
        SortItems();
        ItemsPresenter.ItemsSource = _viewModels;
    }

    // ── Sorting ──────────────────────────────────────────────────────

    /// <summary>Current sort state as enum-name strings, for persistence (bevel-ze3o).</summary>
    public (string Column, bool Ascending) SortState => (_sortCol.ToString(), _sortAsc);

    /// <summary>Raised when the user changes the sort (header click or Arrange Icons ▸ Sort By) so the
    /// window can persist the per-folder state (bevel-ze3o). Not raised by <see cref="SetSort"/> when the
    /// state is unchanged.</summary>
    public event Action? SortChanged;

    /// <summary>Set the sort explicitly — never toggles, and a no-op (no re-sort, no event) when the state
    /// is already the requested one, so restoring a persisted per-folder state can't flip direction
    /// (bevel-ze3o).</summary>
    public void SetSort(string column, bool ascending)
    {
        if (!Enum.TryParse<SortColumn>(column, out var col)) col = SortColumn.Name;
        if (_sortCol == col && _sortAsc == ascending) return;
        _sortCol = col;
        _sortAsc = ascending;
        ApplySortChange();
    }

    void OnHeaderClick(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not TextBlock tb || tb.Tag is not string ts
            || !Enum.TryParse<SortColumn>(ts, out var col)) return;
        ToggleSort(col);
        e.Handled = true;
    }

    /// <summary>Sort by a column key ("name"/"type"/"size"/"date") from the Arrange Icons context menu;
    /// toggles direction if already sorted by that column, exactly like clicking the Details header.
    /// Works in every view mode (icons/list/details), not just Details.</summary>
    public void SortBy(string key)
    {
        var col = key switch
        {
            "type" => SortColumn.Type,
            "size" => SortColumn.Size,
            "date" => SortColumn.Modified,
            _ => SortColumn.Name,
        };
        ToggleSort(col);
    }

    /// <summary>Sort by <paramref name="col"/>, flipping the direction when it is already the sort column
    /// (a fresh column starts ascending) — the Details header and Arrange Icons behaviour.</summary>
    void ToggleSort(SortColumn col)
    {
        _sortAsc = _sortCol == col ? !_sortAsc : true;
        _sortCol = col;
        ApplySortChange();
    }

    internal Task SortCompletion { get; private set; } = Task.CompletedTask;

    void ApplySortChange()
    {
        SortCompletion = SortAsync();
        RefreshSortIndicators();
        SortChanged?.Invoke();
    }

    // Only the UI writes this dictionary. Its identity also identifies the current pass. A new
    // sort or listing replaces it, so a superseded worker can never publish over the new rows.
    // The last update to a row wins, with null standing for removal (bevel-igb5, bevel-wu5e).
    Dictionary<ItemViewModel, IVfsNode?>? _sortChanges;

    // The worker carries the row for identity only. All comparisons use its immutable node snapshot.
    readonly record struct SortRow(ItemViewModel Row, IVfsNode Node);

    async Task SortAsync()
    {
        _sortChanges = null;
        if (_viewModels.Count < 500) { SortItems(); return; }

        var col = _sortCol;
        var asc = _sortAsc;
        var hideExtensions = ItemViewModel.HideKnownExtensions;
        int CompareRows(SortRow a, SortRow b) => CompareNodes(a.Node, b.Node, col, asc, hideExtensions);

        var sorted = new List<SortRow>(_viewModels.Count);
        foreach (var vm in _viewModels) sorted.Add(new(vm, vm.Node));
        var pending = _sortChanges = new();
        try
        {
            await Task.Run(() => sorted.Sort(CompareRows));
            while (pending == _sortChanges && pending.Count != 0)
            {
                // Hand off the entire batch. Any change during the merge goes into a fresh
                // dictionary for the next pass, even if it updates the very same row again.
                var batch = pending;
                pending = _sortChanges = new();
                sorted = await Task.Run(() => MergeChanges(sorted, batch, CompareRows));
            }
            if (pending != _sortChanges) return;
        }
        finally
        {
            if (pending == _sortChanges) _sortChanges = null;
        }

        // No await between the final check and the single Reset on the UI thread.
        _viewModels.ReplaceAll(sorted.ConvertAll(static entry => entry.Row));
    }

    static List<SortRow> MergeChanges(List<SortRow> sorted,
        Dictionary<ItemViewModel, IVfsNode?> changes, Comparison<SortRow> compare)
    {
        sorted.RemoveAll(entry => changes.ContainsKey(entry.Row));
        var changed = new List<SortRow>(changes.Count);
        foreach (var (row, node) in changes)
            if (node is not null) changed.Add(new(row, node));
        if (changed.Count == 0) return sorted;
        changed.Sort(compare);
        return SortedItemList.Merge(sorted, changed, compare);
    }

    void SortItems() => _viewModels.ReplaceAll(OrderItems(_viewModels, _sortCol, _sortAsc));

    internal static List<ItemViewModel> OrderItems(IEnumerable<ItemViewModel> items, SortColumn col, bool asc)
    {
        var list = items.ToList();
        list.Sort((a, b) => CompareItems(a, b, col, asc));
        return list;
    }

    /// <summary>The total order used by both the full sort and the streaming sorted-insert. Folders
    /// always precede files (Filer/Finder behaviour, independent of column and direction); within a
    /// group the chosen column decides, with a name tiebreak so the order stays deterministic
    /// (List.Sort/binary-insert aren't otherwise stable).</summary>
    internal static int CompareItems(ItemViewModel a, ItemViewModel b, SortColumn col, bool asc)
        => CompareNodes(a.Node, b.Node, col, asc, ItemViewModel.HideKnownExtensions);

    static int CompareNodes(IVfsNode a, IVfsNode b, SortColumn col, bool asc, bool hideExtensions)
    {
        var aFolder = ItemViewModel.IsFolderNode(a);
        if (aFolder != ItemViewModel.IsFolderNode(b)) return aFolder ? -1 : 1;   // folders first, always
        int c = col switch
        {
            SortColumn.Size     => Nullable.Compare(a.Size, b.Size),
            SortColumn.Type     => string.Compare(a.TypeDescription, b.TypeDescription, StringComparison.OrdinalIgnoreCase),
            SortColumn.Modified => Nullable.Compare(a.Modified, b.Modified),
            _                   => 0,
        };
        if (c == 0)
            c = ItemViewModel.SortName(a, hideExtensions).CompareTo(
                ItemViewModel.SortName(b, hideExtensions), StringComparison.OrdinalIgnoreCase);
        return asc ? c : -c;
    }

    /// <summary>True when two nodes order identically under every column: everything
    /// <see cref="CompareNodes"/> reads is equal.</summary>
    static bool SameSortKey(IVfsNode a, IVfsNode b)
        => ReferenceEquals(a, b)
        || (ItemViewModel.IsFolderNode(a) == ItemViewModel.IsFolderNode(b)
            && a.Size == b.Size
            && a.Modified == b.Modified
            && string.Equals(a.TypeDescription, b.TypeDescription, StringComparison.Ordinal)
            && string.Equals(a.DisplayName, b.DisplayName, StringComparison.Ordinal));

    void RefreshSortIndicators()
    {
        foreach (var tb in new[] { SortName, SortSize, SortType, SortModified })
        {
            if (tb is null) continue;
            var col = tb.Tag is string s && Enum.TryParse<SortColumn>(s, out var c) ? c : SortColumn.Name;
            var baseText = col switch
            {
                SortColumn.Name => " Name", SortColumn.Size => " Size",
                SortColumn.Type => " Type", SortColumn.Modified => " Date Modified",
                _ => tb.Text ?? "",
            };
            tb.Text = col == _sortCol ? baseText + (_sortAsc ? " \u25B2" : " \u25BC") : baseText;
        }
    }

    // ── Selection ────────────────────────────────────────────────────

    ItemViewModel? Hit(Point pt, bool revealedFirst = true)
    {
        // pt is in ItemsPresenter coordinates (all callers use GetPosition(ItemsPresenter)).
        // Match it against realized container RECTS rather than visual hit-testing: templates
        // have transparent/empty gaps (between a row's icon and its text, or a details row's
        // empty cells) that GetVisualAt falls through, which made most clicks miss. Same
        // coordinate transform the marquee uses.
        // No _viewModels.Contains(vm) guard: a realized container's DataContext is always a current
        // ItemViewModel once ItemsSource is set, and the Contains was an O(n) scan INSIDE this O(n)
        // container loop — O(n²) per click in a large folder (ce-review: performance).
        // A revealed name draws over the cells below it, so a click on that text belongs to its item,
        // not to the one underneath (bevel-m9jy).
        if (revealedFirst && _revealed is not null && ItemsPresenter.ContainerFromItem(_revealed) is { } rc
            && rc.FindDescendantOfType<NameLabel>()?.Parent is Control nameCell
            && nameCell.TranslatePoint(default, ItemsPresenter) is { } np
            && new Rect(np, nameCell.Bounds.Size).Contains(pt))
            return _revealed;

        foreach (var c in ItemsPresenter.GetRealizedContainers())
        {
            if (c is not Control ctl || ctl.DataContext is not ItemViewModel vm)
                continue;
            var pos = ctl.TranslatePoint(default, ItemsPresenter) ?? default;
            if (new Rect(pos, ctl.Bounds.Size).Contains(pt)) return vm;
        }
        return null;
    }

    void SelectOne(ItemViewModel vm) { ClearSel(); AddSel(vm); SelectedItem = vm; _anchor = _cursor = vm; _cursorUnvisited = false; RaiseSelection(); FocusRow(vm); }
    void Toggle(ItemViewModel vm) { if (vm.IsSelected) RemSel(vm); else AddSel(vm); SelectedItem = _selectedOrder.Count > 0 ? _selectedOrder[^1] : null; _anchor = vm; RaiseSelection(); }
    int Idx(ItemViewModel? vm) => vm is null ? -1 : _viewModels.IndexOf(vm);
    int CursorIdx() => Idx(_cursor) is { } i && i >= 0 ? i : 0;

    void RangeTo(ItemViewModel vm)
    {
        int a = Idx(_anchor), b = Idx(vm);
        if (b < 0) return;
        if (a < 0) { _anchor = vm; a = b; }
        ClearSel();
        for (int i = Math.Min(a, b); i <= Math.Max(a, b); i++) AddSel(_viewModels[i]);
        SelectedItem = vm;
        RaiseSelection();
    }

    /// <summary>Rows this marquee gesture has selected, so releasing the band over them again can
    /// deselect them WITHOUT disturbing a selection that existed before the gesture started (a
    /// ctrl/shift marquee adds to what was already there — the press handler only clears for a plain
    /// one). An already-selected row is never entered here, so sweeping across it leaves it alone.</summary>
    private readonly HashSet<ItemViewModel> _marqueeHits = new();

    /// <summary>
    /// Applies the band to the realized rows, flipping only the ones whose membership CHANGED
    /// (bevel-oovi).
    ///
    /// <para>This used to run once, on release, so a sweep showed no highlight at all until you let go
    /// — you could not see what you were about to select. Windows 2000 and Finder both highlight live,
    /// and "feel" is half the fidelity bar here.</para>
    ///
    /// <para>Diffing rather than clear-and-re-add matters for more than speed: ClearSel + AddSel on
    /// every pointer move would rewrite <c>IsSelected</c> on every row in view many times a second,
    /// and each write is an observable property change driving template state. It also deselected a
    /// pre-existing selection, which is why an additive marquee now behaves.</para>
    ///
    /// <para>The rows come from the layout, not from the realized containers, so the band also holds what has
    /// scrolled out of view. Only the lines it touches are looked at. <b>Not throttled, deliberately</b>:
    /// <c>MarqueeSelectionTests</c> pins the cost of a pass far below a frame.</para>
    /// </summary>
    void ApplyMarquee(Rect r)
    {
        var layout = CurrentLayout();
        bool rtl = FlowDirection == Avalonia.Media.FlowDirection.RightToLeft;
        double width = ItemsPresenter.ItemsPanelRoot?.Bounds.Width ?? 0;
        var (first, last) = layout.LinesIn(InReadingOrder(r, layout));
        var inside = new HashSet<ItemViewModel>();
        for (int i = first * layout.PerLine; i < Math.Min((last + 1) * layout.PerLine, _viewModels.Count); i++)
            if (r.Intersects(layout.RectFor(i, width, rtl))) inside.Add(_viewModels[i]);

        foreach (var vm in inside)
            if (!vm.IsSelected) { AddSel(vm); _marqueeHits.Add(vm); }
        if (_marqueeHits.RemoveWhere(vm => !inside.Contains(vm) && Drop(vm)) > 0)
            _selectedOrder.RemoveAll(vm => !vm.IsSelected);

        bool Drop(ItemViewModel vm) { vm.IsSelected = false; return _selected.Remove(vm); }
    }

    /// <summary>Final pass for the release: the band's last position, then the one SelectionChanged
    /// for the whole gesture. The live passes deliberately stay silent — the info pane re-reads the
    /// whole selection on that event, which is not something to do per mouse move.</summary>
    void Marquee(Rect r)
    {
        ApplyMarquee(r);
        if (_selected.Count > 0) SelectedItem = _selectedOrder[^1];
        RaiseSelection();
    }

    void AddSel(ItemViewModel vm) { vm.IsSelected = true; _selected.Add(vm); _selectedOrder.Add(vm); }
    void RemSel(ItemViewModel vm) { vm.IsSelected = false; _selected.Remove(vm); _selectedOrder.Remove(vm); }
    void ClearSel() { foreach (var s in _selected) s.IsSelected = false; _selected.Clear(); _selectedOrder.Clear(); _marqueeHits.Clear(); }

    /// <summary>Raised whenever the selection set changes (drives the info pane).</summary>
    public event Action? SelectionChanged;
    void RaiseSelection() { UpdateFocusCue(); UpdateFullNameReveal(); SelectionChanged?.Invoke(); }

    /// <summary>The item whose label currently shows its whole name (bevel-m9jy).</summary>
    ItemViewModel? _revealed;

    /// <summary>Explorer behaviour: in Large Icons and Thumbnails the ONE selected item of a focused view
    /// shows its whole name, drawn over the rows below (its container's ZIndex is bound to the flag in
    /// <see cref="ItemList"/>); every other name stops at two lines and an ellipsis.</summary>
    void UpdateFullNameReveal()
    {
        var target = IsKeyboardFocusWithin && _selected.Count == 1 && _selectedOrder.Count == 1
                     && ViewMode is ViewMode.LargeIcons or ViewMode.Thumbnails
            ? _selectedOrder[0]
            : null;
        if (ReferenceEquals(target, _revealed)) return;
        if (_revealed is not null) _revealed.ShowFullName = false;
        _revealed = target;
        if (target is not null) target.ShowFullName = true;
        if (target is null) ItemsPresenter.Margin = default;
        else Avalonia.Threading.Dispatcher.UIThread.Post(MakeRoomForFullName, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>A whole name on the last row hangs out below the list. Lengthen what can be scrolled by that
    /// much, so the end of the name can be reached.</summary>
    void MakeRoomForFullName()
    {
        double over = 0;
        if (_revealed is not null && RealizedContainerOf(_revealed)?.FindDescendantOfType<NameLabel>() is { } label
            && label.TranslatePoint(new Point(0, label.Bounds.Height), ItemsPresenter) is { } end)
            over = Math.Max(0, Math.Ceiling(end.Y - ItemsPresenter.Bounds.Height));
        ItemsPresenter.Margin = new Thickness(0, 0, 0, over);
    }

    /// <summary>The dotted focus rectangle is visible only while the list is focused, holds items, and
    /// has an empty selection — otherwise the selection highlight itself communicates focus.</summary>
    void UpdateFocusCue()
    {
        if (FocusCue is null) return;
        FocusCue.IsVisible = IsKeyboardFocusWithin && _selected.Count == 0 && _viewModels.Count > 0;
    }

    /// <summary>Moves the keyboard focus to the row, which is what makes a screen reader read it out. Keys
    /// bubble up from there to this view as before.</summary>
    void FocusRow(ItemViewModel vm)
    {
        if (!IsKeyboardFocusWithin || Focus(vm)) return;
        // Scrolled to, but not laid out yet.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (IsKeyboardFocusWithin && _cursor == vm) Focus(vm);
        }, Avalonia.Threading.DispatcherPriority.Loaded);

        bool Focus(ItemViewModel vm)
        {
            if (RealizedContainerOf(vm)?.FindDescendantOfType<ItemRow>() is not { } row) return false;
            row.FocusLost = KeepFocus;
            return row.Focus();
        }
    }

    /// <summary>A row that scrolls away or is rebuilt takes the focus down with it. Take it back, or the
    /// keyboard would go dead.</summary>
    void KeepFocus() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (TopLevel.GetTopLevel(this) is not { FocusManager: { } focus } || focus.GetFocusedElement() is not null) return;
        Focus();
        if (_cursor is { IsSelected: true } vm) FocusRow(vm);
    }, Avalonia.Threading.DispatcherPriority.Loaded);

    // ── Pointer ──────────────────────────────────────────────────────

    void OnBgPointerPressed(object? _, PointerPressedEventArgs e)
    {
        // Grab keyboard focus — handling the press (below) suppresses Avalonia's automatic
        // focus-on-click, which would otherwise leave arrows/type-ahead/Enter dead after a click.
        if (!IsKeyboardFocusWithin || _renameBox is not null) Focus();
        bool leftButton = e.GetCurrentPoint(this).Properties.IsLeftButtonPressed;
        var pt = e.GetPosition(ItemsPresenter);
        var vm = Hit(pt);
        bool ctrl = Bevel.UI.CommandKey.IsDown(e.KeyModifiers), shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        if (e.ClickCount == 2 && !ctrl && vm is not null) { ItemActivated?.Invoke(this, new(vm)); e.Handled = true; return; }

        // A non-left press (right-click for the context menu) must NEVER arm a drag or start a marquee —
        // it only moves the selection onto the item under the pointer (Filer selects what you
        // right-click). Leaving _dragArmed set here is what made closing the menu act like a drag.
        if (!leftButton)
        {
            if (vm is not null && !vm.IsSelected && !ctrl && !shift) SelectOne(vm);
            _dragArmed = false;
            return;   // let ContextRequested open the menu; no drag/marquee state touched
        }

        if (vm is null)
        {
            if (!ctrl && !shift) { ClearSel(); RaiseSelection(); }
            _marqueeOrigin = pt; _marqueeDragging = true; MarqueeRect.IsVisible = false;
            _marqueePointer = e.GetPosition(ItemsScroller);
            _marqueeHits.Clear();   // this gesture owns nothing yet
            e.Handled = true; return;
        }
        if (shift) RangeTo(vm);
        else if (ctrl) Toggle(vm);
        else if (!vm.IsSelected) SelectOne(vm);
        // A plain press on one of several selected items may begin a drag of them all, so the selection
        // narrows to it only on release.
        _narrowTo = !shift && !ctrl && _selected.Count > 1 ? vm : null;
        _cursor = vm;
        _cursorUnvisited = false;
        _dragArmed = !ctrl;                 // a plain/shift press on an item can begin a drag
        _dragStart = e.GetPosition(this);
        // START resolving the selection's IStorageItems NOW, not at drag time (bevel-u2x6). DoDragDrop
        // has to run synchronously inside the move handler — awaiting a resolve first loses the OS drag
        // gesture — so the work has to be in flight before the pointer passes the threshold. Selection is
        // already final at this point: SelectOne/RangeTo/Toggle all ran above.
        _dragStorageTask = ResolveStorageItemsAsync(TopLevel.GetTopLevel(this)?.StorageProvider,
            _selectedOrder.Select(v => (v.Path.Value, v.IsFolder)).ToList());
        e.Handled = true;
    }

    void OnBgPointerMoved(object? _, PointerEventArgs e)
    {
        // A press on a selected item becomes a drag only on a DELIBERATE gesture: the button is
        // still held and the pointer has moved well past a click's jitter. Firing on a few px
        // would hijack ordinary clicks into a modal DoDragDrop session (which can strand pointer
        // capture and break subsequent mouse input) and drop items into whatever's under release.
        if (_dragArmed && !_marqueeDragging)
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { _dragArmed = false; return; }
            var d = e.GetPosition(this);
            if (Math.Abs(d.X - _dragStart.X) > 10 || Math.Abs(d.Y - _dragStart.Y) > 10)
            {
                _dragArmed = false;
                _ = StartDragAsync(e);
            }
            return;
        }
        if (!_marqueeDragging) return;
        _marqueePointer = e.GetPosition(ItemsScroller);
        DrawMarquee();
        _marqueeScroll.IsEnabled = MarqueeRect.IsVisible && MarqueeScrollStep() != default;
    }

    /// <summary>Stretches the band from its origin to the pointer. The origin sticks to the content, so the
    /// band grows while the list scrolls under a still pointer.</summary>
    void DrawMarquee()
    {
        if (ItemsScroller.TranslatePoint(_marqueePointer, ItemsPresenter) is not { } pt) return;
        var r = new Rect(Math.Min(_marqueeOrigin.X, pt.X), Math.Min(_marqueeOrigin.Y, pt.Y), Math.Abs(pt.X - _marqueeOrigin.X), Math.Abs(pt.Y - _marqueeOrigin.Y));
        // The gate keeps a click's jitter from selecting anything; once drawn, the band may shrink below it.
        if (!MarqueeRect.IsVisible && r.Width <= 4 && r.Height <= 4) return;
        _marqueeBand = r;
        var at = ItemsPresenter.TranslatePoint(r.Position, MarqueeCanvas) ?? r.Position;
        Canvas.SetLeft(MarqueeRect, at.X); Canvas.SetTop(MarqueeRect, at.Y);
        MarqueeRect.Width = r.Width; MarqueeRect.Height = r.Height; MarqueeRect.IsVisible = true;
        // Highlight as the band moves, not on release (bevel-oovi).
        ApplyMarquee(r);
    }

    /// <summary>How far to scroll per tick: the further the pointer is past the edge, the faster.</summary>
    Vector MarqueeScrollStep()
    {
        const double edge = 4;
        var view = ItemsScroller.Viewport;
        static double Past(double at, double length)
            => at < edge ? Math.Max(at - edge, -60) : at > length - edge ? Math.Min(at - length + edge, 60) : 0;
        return CurrentLayout().Horizontal
            ? new Vector(0, Past(_marqueePointer.Y, view.Height))
            : new Vector(Past(_marqueePointer.X, view.Width), 0);
    }

    void ScrollMarquee()
    {
        var before = ItemsScroller.Offset;
        ItemsScroller.Offset = before + MarqueeScrollStep();
        if (ItemsScroller.Offset == before) return;   // at the end
        UpdateLayout();
        DrawMarquee();
    }

    /// <summary>Ends the band and keeps what it selected.</summary>
    void FinishMarquee()
    {
        bool drawn = MarqueeRect.IsVisible;
        EndMarquee();
        if (drawn) Marquee(_marqueeBand);
    }

    void EndMarquee()
    {
        _marqueeDragging = false;
        _marqueeScroll.Stop();
        MarqueeRect.IsVisible = false;
    }

    void OnBgPointerReleased(object? _, PointerReleasedEventArgs e)
    {
        if (_dragArmed && _narrowTo is { IsSelected: true } vm) SelectOne(vm);
        _narrowTo = null;
        _dragArmed = false;
        if (!_marqueeDragging) return;
        FinishMarquee();
        e.Handled = true;
    }

    /// <summary>Resolves selected paths to <see cref="IStorageItem"/>s for the OS drag payload.
    ///
    /// <para>Folders need <c>TryGetFolderFromPathAsync</c> and files <c>TryGetFileFromPathAsync</c> —
    /// asking for a file at a directory path yields null, which is how a mixed selection would silently
    /// drag only half of itself. Nulls are dropped rather than failing the whole drag.</para></summary>
    internal static async System.Threading.Tasks.Task<IStorageItem[]> ResolveStorageItemsAsync(
        IStorageProvider? provider, IReadOnlyList<(string Path, bool IsFolder)> items)
    {
        if (provider is null || items.Count == 0) return System.Array.Empty<IStorageItem>();

        var resolved = new List<IStorageItem>(items.Count);
        foreach (var (path, isFolder) in items)
        {
            var uri = FileUri.FromPath(path);
            IStorageItem? item = isFolder
                ? await provider.TryGetFolderFromPathAsync(uri).ConfigureAwait(true)
                : await provider.TryGetFileFromPathAsync(uri).ConfigureAwait(true);
            if (item is not null) resolved.Add(item);
        }
        return resolved.ToArray();
    }

    /// <summary>The effects a drag out of the Filer offers. Copy only: offering Move or Link hangs the
    /// native drag session on macOS (bevel-u2x6). The consequence is handled on the drop side — see
    /// <see cref="DragOverEffect"/>.</summary>
    internal const DragDropEffects DragSourceEffects = DragDropEffects.Copy;

    /// <summary>The OS payload for a drag of <paramref name="items"/>: one <see cref="DataFormat.File"/>
    /// item each (a <c>public.file-url</c> pasteboard item on macOS) and nothing else. Any further item —
    /// text, an application format — hangs the native drag session on macOS (bevel-u2x6).</summary>
    internal static DataTransfer BuildDragTransfer(IReadOnlyList<IStorageItem> items)
    {
        var transfer = new DataTransfer();
        foreach (var item in items)
        {
            var fileItem = new DataTransferItem();
            fileItem.SetFile(item);
            transfer.Add(fileItem);
        }
        return transfer;
    }

    /// <summary>Begin a drag of the current selection (bevel-u2x6).
    ///
    /// <para>The storage resolve is kicked off at pointer-press so it is ready when the drag threshold
    /// trips; awaiting it here would yield inside the pointer gesture and lose the drag. If it has not
    /// finished, failed, or resolved nothing (a Trash or Computer item has no file behind its path),
    /// no drag starts: a drag carrying no data is refused by every target and only looks broken.</para></summary>
    async System.Threading.Tasks.Task StartDragAsync(PointerEventArgs e)
    {
        var paths = _selectedOrder.Select(v => v.Path).ToList();
        if (paths.Count == 0) return;
        if (_dragStorageTask is not { IsCompletedSuccessfully: true, Result.Length: > 0 } ready) return;

        // While the session runs, a drop landing back on this view is our own drag: OnDrop then uses
        // these paths (which keep their VFS scheme) and treats a plain drop as a move.
        _ownDragPaths = paths;
        try
        {
            await DragDrop.DoDragDropAsync(e, BuildDragTransfer(ready.Result), DragSourceEffects);
        }
        catch (Exception ex)
        {
            // The platform drag session failed to start or tore down badly. Nothing to recover, but it
            // must not vanish: this is the only trace of a drag that "does nothing".
            System.Diagnostics.Trace.TraceWarning($"ItemView: drag session failed: {ex}");
        }
        finally { _ownDragPaths = null; }
    }

    // ── DnD ──────────────────────────────────────────────────────────

    /// <summary>What a drop does (bevel-u2x6 review).
    ///
    /// <list type="bullet">
    /// <item>Ctrl or Alt/Option held: copy. (Ctrl+Shift is the classic "create shortcut"; there is no
    /// link operation yet, so it copies — never moves.)</item>
    /// <item>A drag that started in this view: move, the classic within-window default.</item>
    /// <item>A drag from anywhere else (Finder, Mail, another Filer window): copy, unless Shift or Cmd
    /// asks for a move AND the source allows one. A plain drop must never remove a file from the
    /// app it came from.</item>
    /// </list></summary>
    internal static DropOperation DecideDropOperation(KeyModifiers modifiers, bool ownDrag, DragDropEffects allowed)
    {
        if (modifiers.HasFlag(KeyModifiers.Control) || modifiers.HasFlag(KeyModifiers.Alt))
            return DropOperation.Copy;
        if (ownDrag) return DropOperation.Move;
        bool wantsMove = modifiers.HasFlag(KeyModifiers.Shift) || modifiers.HasFlag(KeyModifiers.Meta);
        return wantsMove && allowed.HasFlag(DragDropEffects.Move) ? DropOperation.Move : DropOperation.Copy;
    }

    /// <summary>The effect to show for <paramref name="operation"/>, so the cursor badge matches what
    /// the drop will do. One known exception: our own drag can only offer Copy (see
    /// <see cref="DragSourceEffects"/>), and answering Move to a Copy-only source refuses the drop, so
    /// a within-window move shows the copy badge.</summary>
    internal static DragDropEffects DragOverEffect(bool hasFiles, DropOperation operation, DragDropEffects allowed)
    {
        if (!hasFiles) return DragDropEffects.None;
        return operation == DropOperation.Move && allowed.HasFlag(DragDropEffects.Move)
            ? DragDropEffects.Move
            : DragDropEffects.Copy;
    }

    void OnDragOver(object? _, DragEventArgs e)
    {
        bool own = _ownDragPaths is not null;
        var operation = DecideDropOperation(e.KeyModifiers, own, e.DragEffects);
        e.DragEffects = DragOverEffect(own || e.DataTransfer.Contains(DataFormat.File), operation, e.DragEffects);
        e.Handled = true;
    }

    /// <summary>The folder a drop at <paramref name="pt"/> (ItemsPresenter coordinates) lands in, or null
    /// for the current directory.</summary>
    /// <remarks>Drops ignore the revealed full name (review #3): it is an overlay of the selected item,
    /// which is often the thing being dragged, so the drop belongs to the cell underneath. A click on it
    /// still selects the revealed item (Hit's default).</remarks>
    internal ItemViewModel? DropTargetAt(Point pt)
        => Hit(pt, revealedFirst: false) is { IsFolder: true, IsPackage: false } over ? over : null;

    /// <summary>The paths in a drop from outside this view: the OS file list
    /// (<see cref="DataFormat.File"/>), or null when the payload carries no files. Text is never read
    /// as paths — dropping a selected sentence must not start a file operation.</summary>
    internal static List<VfsPath>? ResolveDropPaths(IDataTransfer? transfer)
    {
        var files = transfer?.TryGetFiles();
        if (files is null) return null;

        var paths = new List<VfsPath>(files.Length);
        foreach (var file in files)
            // Only real local files: a provider-backed item (content://, a relative URI) has no
            // path the file operations could act on.
            if (file.Path is { IsAbsoluteUri: true, IsFile: true } uri)
                paths.Add(new VfsPath("file", uri.LocalPath));
        return paths.Count > 0 ? paths : null;
    }

    void OnDrop(object? _, DragEventArgs e)
    {
        e.Handled = true;
        var own = _ownDragPaths;
        var paths = own ?? ResolveDropPaths(e.DataTransfer);
        if (paths is not { Count: > 0 }) return;
        var target = DropTargetAt(e.GetPosition(ItemsPresenter))?.Path;
        var operation = DecideDropOperation(e.KeyModifiers, own is not null, e.DragEffects);
        DropRequested?.Invoke(this, new(paths, operation, target));
    }

    // ── Context menu ─────────────────────────────────────────────────

    void OnContextRequested(object? _, ContextRequestedEventArgs e)
    {
        // Opening a context menu cancels any pending drag/marquee gesture, so dismissing the menu can't
        // resume one (a right-click used to leave _dragArmed set → the next move looked like a drag).
        _dragArmed = false;
        FinishMarquee();

        // Locate the item under the pointer; a background (empty-space) request has none. The menu key and
        // Shift+F10 have no pointer: they mean the selected item, and the menu opens below its icon.
        ItemViewModel? vm = null;
        bool atPointer = e.TryGetPosition(ItemsPresenter, out var pos);
        if (atPointer) vm = Hit(pos);
        else if (_selectedOrder.Count > 0)
        {
            vm = _selectedOrder[^1];
            ScrollToIndex(Idx(vm));
            UpdateLayout();
            pos = RealizedContainerOf(vm) is { } row
                ? row.TranslatePoint(new Point(Math.Min(16, row.Bounds.Width / 2), row.Bounds.Height), this) ?? default : default;
        }

        // Right-clicking an unselected item selects it first (Filer behaviour).
        if (vm is not null && !vm.IsSelected) SelectOne(vm);
        // Open, Open With and Reveal act on SelectedItem: the one clicked, not the last one selected.
        else if (vm is not null) SelectedItem = vm;

        ItemContextRequested?.Invoke(this, new FileContextRequestedEventArgs(vm, pos, atPointer));
        e.Handled = true;
    }

    // ── Keyboard ─────────────────────────────────────────────────────

    void OnKeyDown(object? _, KeyEventArgs e)
    {
        // Alt combinations belong to the window (Alt+Enter, Alt+arrows), and AltGr letters are text.
        if (e.KeyModifiers.HasFlag(KeyModifiers.Alt)) return;
        switch (e.Key)
        {
            case Key.F2: BeginRename(); e.Handled = true; break;
            case Key.Space:
                if (SpaceContinuesName()) break;   // OnTextInput gets it
                OnSpace(toggle: e.KeyModifiers.HasFlag(KeyModifiers.Control)); e.Handled = true; break;
            case Key.Enter: case Key.Down when e.KeyModifiers.HasFlag(KeyModifiers.Meta):
                if (_selectedOrder.Count > 0) { SelectedItem = _selectedOrder[^1]; ItemActivated?.Invoke(this, new(SelectedItem)); }
                e.Handled = true; break;
            case Key.A when Bevel.UI.CommandKey.IsDown(e.KeyModifiers):
                SelectAll(); e.Handled = true; break;
            case Key.Down or Key.Up or Key.Left or Key.Right:
                Navigate(e.Key, e.KeyModifiers.HasFlag(KeyModifiers.Shift)); e.Handled = true; break;
            case Key.Home:
                MoveTo(0, e.KeyModifiers.HasFlag(KeyModifiers.Shift)); e.Handled = true; break;
            case Key.End:
                MoveTo(_viewModels.Count - 1, e.KeyModifiers.HasFlag(KeyModifiers.Shift)); e.Handled = true; break;
            case Key.PageDown:
                MoveTo(CursorIdx() + CurrentLayout().PageSize(ItemsScroller.Viewport), e.KeyModifiers.HasFlag(KeyModifiers.Shift)); e.Handled = true; break;
            case Key.PageUp:
                MoveTo(CursorIdx() - CurrentLayout().PageSize(ItemsScroller.Viewport), e.KeyModifiers.HasFlag(KeyModifiers.Shift)); e.Handled = true; break;
            case Key.Escape:
                ClearSel(); RaiseSelection(); e.Handled = true; break;
            default:
                break;   // printable text (letters, digits, accents) is handled by OnTextInput, not Key decode
        }
    }

    /// <summary>Space previews the selection (macOS Quick Look). Elsewhere it selects the current item, and
    /// Ctrl+Space also deselects it, as in File Explorer.</summary>
    internal bool SpacePreviews { get; set; } = OperatingSystem.IsMacOS();

    void OnSpace(bool toggle)
    {
        if (SpacePreviews)
        {
            if (_selectedOrder.Count == 0) return;
            SelectedItem = _selectedOrder[^1];
            PreviewRequested?.Invoke(this, new(SelectedItem));
        }
        else if (toggle && _viewModels.Count > 0) { _cursorUnvisited = false; Toggle(_cursor ??= _viewModels[0]); }
        else if (_selected.Count == 0) MoveTo(CursorIdx(), shift: false);
    }

    /// <summary>True while the user is typing a name that has a space at this point ("new" of "New folder").</summary>
    bool SpaceContinuesName()
        => _typeToFind.Pending is { Length: > 0 } typed
           && _viewModels.Any(vm => vm.DisplayName.StartsWith(typed + " ", StringComparison.OrdinalIgnoreCase));

    /// <summary>Type-ahead: jump the selection to the item matching what the user types. Fed from real text
    /// input through the shared <see cref="Bevel.Core.Input.TypeToFind"/> (prefix accumulation, single-char
    /// cycling, forward wrap), so digits and accented characters work — the old Key-enum decode dropped both.
    /// Reuses <see cref="MoveTo"/> so the match scrolls into view and the cursor advances (enabling cycling).
    /// Text input only fires without Ctrl/Meta, so Ctrl+C/X/V never reach here.</summary>
    void OnTextInput(object? _, TextInputEventArgs e)
    {
        var text = e.Text;
        if (string.IsNullOrEmpty(text)) return;
        if (text.Length == 1 && char.IsControl(text[0])) return;   // ignore Esc/Enter/Tab and friends
        if (text == " " && !SpaceContinuesName()) return;          // that was OnSpace
        int idx = _typeToFind.Match(text, _viewModels, static vm => vm.DisplayName, Idx(_cursor));
        if (idx >= 0) { MoveTo(idx, shift: false, smooth: true); e.Handled = true; }   // type-ahead glides (bevel-rzz)
    }

    void Navigate(Key key, bool shift)
    {
        if (_viewModels.Count == 0) return;
        int cur = CursorIdx();
        // Arrow keys are VISUAL (bevel-0esz): WrapLayout.Move maps the arrow onto the view's flow, so in
        // List (items flow down, then wrap into columns) Right/Left cross columns and Up/Down move one
        // item, while in the icon views Up/Down cross rows. Under RTL the layout is mirrored (index 0
        // sits at the visual right), so Right moves toward reading-start, i.e. a LOWER index (bevel-3cd),
        // exactly like classic Filer on RTL Windows.
        bool rtl = FlowDirection == Avalonia.Media.FlowDirection.RightToLeft;
        var (dx, dy) = key switch
        {
            Key.Right => (1, 0),
            Key.Left  => (-1, 0),
            Key.Down  => (0, 1),
            Key.Up    => (0, -1),
            _         => (0, 0),
        };
        if (dx == 0 && dy == 0) return;
        int to = CurrentLayout().Move(cur, dx, dy, rtl);
        // Nothing is current yet, or a new row took the current one's place: go to it before going past it.
        if (Idx(_cursor) < 0 || (_cursorUnvisited && to > cur)) to = cur;
        MoveTo(to, shift);
    }

    /// <summary>Move the selection cursor to <paramref name="index"/> (clamped), extending the
    /// range when Shift is held, and scroll it into view. <paramref name="smooth"/> glides the scroll
    /// (type-ahead); arrows and friends pass false and jump.</summary>
    void MoveTo(int index, bool shift, bool smooth = false)
    {
        if (_viewModels.Count == 0) return;
        index = Math.Clamp(index, 0, _viewModels.Count - 1);
        if (shift) RangeTo(_viewModels[index]); else SelectOne(_viewModels[index]);
        _cursor = _viewModels[index];   // advance the cursor — the old code never did, so arrows stuck
        _cursorUnvisited = false;
        ScrollToIndex(index, smooth);
        FocusRow(_viewModels[index]);
    }

    /// <summary>The geometry of what is on screen: the wrap panel's last layout, or one row per item for
    /// Details (a VirtualizingStackPanel).</summary>
    internal WrapLayout CurrentLayout()
        => ItemsPresenter.ItemsPanelRoot is VirtualizingWrapPanel p
            ? p.Layout
            : WrapLayout.SingleColumn(_viewModels.Count, ItemsScroller.Viewport.Width, CellSize(ViewMode.Details).Height);

    /// <summary>Scroll the minimum that reveals item <paramref name="index"/>, on the axis the view
    /// scrolls: down for the icon views and Details, sideways for List. <paramref name="smooth"/>
    /// (bevel-rzz, type-ahead) animates the move as an ease-out over 120 ms via the render loop,
    /// cancelled by the next scroll request; a target more than three viewports away jumps instead
    /// of animating across the whole folder.</summary>
    internal void ScrollToIndex(int index, bool smooth = false)
    {
        var layout = CurrentLayout();
        if (layout.PerLine <= 0 || ItemsPresenter.ItemsPanelRoot is not { } panel) return;
        bool rtl = FlowDirection == Avalonia.Media.FlowDirection.RightToLeft;
        var r = layout.RectFor(index, panel.Bounds.Width, rtl);
        var vp = ItemsScroller.Viewport;
        var off = ItemsScroller.Offset;
        double x = off.X, y = off.Y;
        if (layout.Horizontal)
        {
            if (r.Y < off.Y) y = r.Y;
            else if (r.Bottom > off.Y + vp.Height) y = r.Bottom - vp.Height;
        }
        else
        {
            if (r.X < off.X) x = r.X;
            else if (r.Right > off.X + vp.Width) x = r.Right - vp.Width;
        }
        if (x == off.X && y == off.Y) return;

        double axisDelta = layout.Horizontal ? Math.Abs(y - off.Y) : Math.Abs(x - off.X);
        double axisViewport = layout.Horizontal ? vp.Height : vp.Width;
        _scrollAnim?.Cancel();
        if (!smooth)
        {
            ItemsScroller.Offset = new Vector(x, y);
            return;
        }

        var cts = _scrollAnim = new CancellationTokenSource();
        var start = off;
        var target = new Vector(x, y);
        if (axisDelta > 3 * axisViewport)
        {
            // Far target: jump synchronously to one viewport short (so a 100k jump never animates —
            // and never realizes — the whole path), then animate the remaining viewport.
            start = layout.Horizontal
                ? new Vector(off.X, y - Math.Sign(y - off.Y) * vp.Height)
                : new Vector(x - Math.Sign(x - off.X) * vp.Width, off.Y);
            ItemsScroller.Offset = start;
        }
        var tl = TopLevel.GetTopLevel(this);
        int frames = 0;
        void Tick(TimeSpan _)
        {
            if (cts.IsCancellationRequested) return;
            // Frame-counted progress (~16 ms per frame, i.e. 120 ms at 60 fps): deterministic under a
            // driven render loop, where frame timestamps do not necessarily advance.
            double t = Math.Min(1, ++frames * 16.0 / 120.0);
            double ease = 1 - Math.Pow(1 - t, 3);   // ease-out cubic
            ItemsScroller.Offset = new Vector(
                start.X + (target.X - start.X) * ease,
                start.Y + (target.Y - start.Y) * ease);
            if (t < 1) tl?.RequestAnimationFrame(Tick);
        }
        tl?.RequestAnimationFrame(Tick);
    }

    private CancellationTokenSource? _scrollAnim;

    /// <summary>Test hook (bevel-rzz): true while a smooth scroll animation is in flight — distinguishes
    /// the animated type-ahead path from the jump path (arrows, distant matches), which cancels and never starts one.</summary>
    internal bool ScrollAnimationRunning => _scrollAnim is { IsCancellationRequested: false };


    // ── Rename ────────────────────────────────────────────────────────

    /// <summary>Begin inline rename of the single selected item (F2, or the Rename menu item).</summary>
    public void BeginRenameSelected() => BeginRename();

    Control? RealizedContainerOf(ItemViewModel vm)
    {
        foreach (var c in ItemsPresenter.GetRealizedContainers())
            if (c is Control ctl && ctl.DataContext == vm) return ctl;
        return null;
    }

    void BeginRename()
    {
        if (_selectedOrder.Count != 1) return;
        var vm = _selectedOrder[0];
        if (_renameBox is not null) FinishRename(true);
        var host = RealizedContainerOf(vm);
        if (host is null)
        {
            // bevel-rzz: the row is outside the realized window (huge folder). Scroll to it, force a
            // layout pass so the panel realizes it, then look the container up again.
            int idx = _viewModels.IndexOf(vm);
            if (idx < 0) return;
            ScrollToIndex(idx, smooth: false);
            UpdateLayout();
            host = RealizedContainerOf(vm);
            if (host is null) return;
        }
        var tb = host.FindDescendantOfType<NameLabel>();
        if (tb is null || AdornerLayer.GetAdornerLayer(host) is not { } layer) return;
        // Rename edits the REAL on-disk name, not the possibly extension-hidden DisplayName, so hiding
        // extensions never truncates a file on rename.
        vm.IsEditing = true; vm.EditName = vm.RealName;
        _renaming = vm;
        // Placed by hand rather than as the name's adorner: that would clip the box to the old name's size.
        const double Edge = 4;   // the box reaches past the name by this much, so the text stays put
        var at = tb.TranslatePoint(new Point(-Edge, -Edge), layer) ?? default;
        // The room up to the view's right edge. The layer has no size of its own until it holds something.
        var room = Math.Max(40, (this.TranslatePoint(new Point(Bounds.Width, 0), layer)?.X ?? Bounds.Width) - at.X);
        var width = Math.Min(Math.Max(tb.Bounds.Width + 6 * Edge, 100), room);
        _renameBox = new TextBox
        {
            Text = vm.RealName, FontSize = tb.FontSize,
            MinHeight = 0, Padding = new(Edge - 2, 1),
        };
        _renameBox[!TextBox.BackgroundProperty] = new Avalonia.Markup.Xaml.MarkupExtensions.DynamicResourceExtension(Bevel.UI.ThemeTokens.BrushWindow);
        _renameScroller = tb.FindAncestorOfType<ScrollViewer>();
        if (_renameScroller is not null) _renameScroller.ScrollChanged += OnRenameScrolled;
        // The host holds the place and size: a text box that isn't stretched draws its frame round the text only.
        layer.Children.Add(new Border
        {
            Child = _renameBox, MinWidth = width, MaxWidth = room, Margin = new(at.X, at.Y, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        });
        _renameBox.Focus(); _renameBox.SelectAll();
        _renameBox.KeyDown += OnRenameKey; _renameBox.LostFocus += OnRenameLost;
    }

    void FinishRename(bool commit)
    {
        if (_renameBox is null || _renaming is not { } vm) return;
        var box = _renameBox; _renameBox = null; _renaming = null;
        if (_renameScroller is not null) _renameScroller.ScrollChanged -= OnRenameScrolled;
        _renameScroller = null;
        box.KeyDown -= OnRenameKey; box.LostFocus -= OnRenameLost;

        // An untouched name is left alone, even one with spaces around it.
        var newName = box.Text == vm.RealName ? vm.RealName : box.Text?.Trim();
        vm.IsEditing = false;
        if (box.Parent is Border { Parent: AdornerLayer layer } host) layer.Children.Remove(host);

        // Commit through the controller (which drives FileOperationService); the optimistic
        // EditName is only a visual echo until the directory reloads with the real name.
        // Compare against RealName — the box was seeded with RealName (BeginRename), not the possibly
        // extension-hidden DisplayName. Comparing to DisplayName fired a spurious rename when the
        // name was left unchanged, and DROPPED a real "x.txt"→"x" edit (ce-review: correctness).
        if (commit && !string.IsNullOrWhiteSpace(newName)
            && !string.Equals(newName, vm.RealName, StringComparison.Ordinal))
        {
            vm.EditName = newName;
            RenameCommitted?.Invoke(this, new RenameCommittedEventArgs(vm.Path, newName));
        }
    }

    void OnRenameKey(object? s, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Escape)) return;
        FinishRename(e.Key == Key.Enter);
        e.Handled = true;
        Focus();   // the arrow keys go on working from the renamed item
    }

    // The name has moved from under the box, so the edit ends as if the user had clicked elsewhere.
    void OnRenameScrolled(object? s, ScrollChangedEventArgs e) { if (e.OffsetDelta != default) FinishRename(true); }

    void OnRenameLost(object? s, RoutedEventArgs e) => FinishRename(true);
}

public sealed class ItemActivatedEventArgs(ItemViewModel item) : EventArgs
{
    public ItemViewModel Item { get; } = item;
}

/// <summary>The file operation a drop performs. Decided by <see cref="ItemView.DecideDropOperation"/>.</summary>
public enum DropOperation { Copy, Move }

public sealed class DropEventArgs(IReadOnlyList<VfsPath> paths, DropOperation operation, VfsPath? target = null) : EventArgs
{
    public IReadOnlyList<VfsPath> Paths { get; } = paths;
    public DropOperation Operation { get; } = operation;
    /// <summary>The folder the payload was dropped onto, or null for empty space (= current dir).</summary>
    public VfsPath? TargetFolder { get; } = target;
}

public sealed class RenameCommittedEventArgs(VfsPath path, string newName) : EventArgs
{
    public VfsPath Path { get; } = path;
    public string NewName { get; } = newName;
}

public sealed class FileContextRequestedEventArgs(ItemViewModel? item, Point position, bool atPointer = true) : EventArgs
{
    /// <summary>The item under the pointer, or null for a folder-background request.</summary>
    public ItemViewModel? Item { get; } = item;
    public Point Position { get; } = position;
    /// <summary>False when asked for with the keyboard: open the menu at <see cref="Position"/>, which is then
    /// in the view's own coordinates, not at the mouse.</summary>
    public bool AtPointer { get; } = atPointer;
}
