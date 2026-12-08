using System.ComponentModel;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using FluentIcons.Avalonia;
using Tenantry.App.Controls;
using Tenantry.App.Converters;
using Tenantry.ViewModels;
using Tenantry.ViewModels.Lists;

namespace Tenantry.App.Lists;

/// <summary>
/// The one list UI. Grid columns are built here from the view model's column definitions,
/// because they differ per list and change when the user shows, hides or reorders them.
/// </summary>
public partial class DataListView : UserControl
{
    DataListViewModel? _vm;
    readonly Dictionary<DataGridColumn, string> _columnKeys = [];
    bool _syncingSelection;

    public DataListView()
    {
        InitializeComponent();
        // Rows open from their Open button (or Enter); no double-click, so a stray double-click
        // never opens a tab, and nothing depends on knowing a gesture.
        Grid.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && _vm?.SelectedRow is not null)
            {
                _vm.OpenSelected();
                e.Handled = true;
            }
        };
        // Ctrl+C (⌘C on a Mac) copies the ticked rows as a table, or the selected row.
        Grid.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.C || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0 || _vm?.CopySelectionText() is not { } text)
                return;
            _ = CopyAnywhere.CopyAsync(this, text);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        // The grid's own selection is only the row being previewed; ticks are kept in _ticked.
        Grid.SelectionChanged += (_, _) =>
        {
            if (_vm is null || _syncingSelection || !_onScreen)
                return;
            _syncingSelection = true;
            _vm.SelectedRow = Grid.SelectedItem;
            // With at most one row ticked, the row chosen is the one ticked (as before, a click on
            // a row ticks its box); with several, choosing a row leaves the ticks alone.
            if (_ticked.Count <= 1)
            {
                _ticked.Clear();
                if (Grid.SelectedItem is { } chosen)
                    _ticked.Add(chosen);
                _vm.SelectedRows = TickedInOrder();
                ShowTicks();
            }
            _syncingSelection = false;
        };
        Grid.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!e.GetCurrentPoint(Grid).Properties.IsLeftButtonPressed || e.Source is not Visual source
                || source.FindAncestorOfType<DataGridRow>(includeSelf: true) is not { } row || row.DataContext is not { } item)
                return;
            // Buttons in a row (the name link, More actions, the checkbox itself) still work.
            if (source.FindAncestorOfType<Button>(includeSelf: true) is not null || source.FindAncestorOfType<CheckBox>(includeSelf: true) is not null)
                return;
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (shift || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
            {
                // Ctrl-click ticks or unticks one row; Shift-click a range, as the checkboxes do.
                ToggleChecked(item, shift);
                e.Handled = true;
            }
            else if (_ticked.Count >= 2)
                // A plain click with several rows ticked would otherwise only move the highlight;
                // ticks change only by their checkboxes, Ctrl-click or Shift-click.
                e.Handled = true;
        }, RoutingStrategies.Tunnel);
        // Ctrl+A (⌘A) ticks every row, as the header box does.
        Grid.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.A || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0 || _vm is null)
                return;
            SetAllTicked(true);
            e.Handled = true;
        }, RoutingStrategies.Tunnel);
        // Rows on screen are followed, so a change of ticks redraws only those.
        Grid.LoadingRow += (_, e) =>
        {
            _liveRows.Add(e.Row);
            e.Row.Classes.Set("ticked", e.Row.DataContext is { } item && _ticked.Contains(item));
        };
        Grid.UnloadingRow += (_, e) => _liveRows.Remove(e.Row);
        Grid.ContextRequested += OnContextRequested;
        // View chips that don't fit on the row are listed under More Views instead. Loaded comes
        // again each time the list's tab is shown, so the row is followed once, not once per visit.
        ChipViewsList.Loaded += (_, _) =>
        {
            if (ChipViewsList.ItemsPanelRoot is not ChipRow row || row == _chipRow)
                return;
            if (_chipRow is not null)
                _chipRow.HiddenChanged -= OnChipsHidden;
            _chipRow = row;
            row.HiddenChanged += OnChipsHidden;
        };
        // On a narrow toolbar the display tools drop their labels; on a very narrow one every tool
        // does. Tooltips still name each one, and the left group wraps rather than overflowing.
        Toolbar.SizeChanged += (_, e) =>
        {
            Toolbar.Classes.Set("narrow", e.NewSize.Width < 1000);
            Toolbar.Classes.Set("tiny", e.NewSize.Width < Math.Max(700, _tinyBelow));
        };
        // The tools also drop their labels whenever they'd otherwise wrap (a long sort or group
        // name, the preview open), so one button never sits alone on a second line. Remembered
        // per width, so it doesn't flicker between the two.
        LeftTools.SizeChanged += (_, e) =>
        {
            if (Toolbar.Classes.Contains("tiny") || e.NewSize.Height <= FilterButton.Bounds.Height * 1.5)
                return;
            _tinyBelow = Toolbar.Bounds.Width + 1;
            Toolbar.Classes.Set("tiny", true);
        };
        // Freezing the name column only helps when there's room to scroll beside it. In a narrow
        // table it would eat most of the width and leave the scrollbar a stub, so only the row
        // actions stay frozen then.
        Grid.SizeChanged += (_, e) =>
        {
            Grid.FrozenColumnCount = e.NewSize.Width < 720 ? 2 : 3;
            if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 0.5)
                FitColumns();
        };
        // The preview pane takes about a third of the space, so the list is never squeezed out;
        // panels take at most about half the height, so the table keeps some room and a
        // panel's buttons never fall off the bottom.
        SizeChanged += (_, e) =>
        {
            PreviewPane.Width = Math.Clamp(e.NewSize.Width * 0.34, 300, 440);
            Resources["PanelMaxHeight"] = Math.Max(240, e.NewSize.Height * 0.55);
        };

        DragReorder.Attach(ColumnsList, (item, index) =>
        {
            if (item is ColumnViewModel column)
                _vm?.MoveColumnTo(column, index);
        }, fixedLeading: 1);
        DragReorder.Attach(SortList, (item, index) =>
        {
            if (item is SortLevelViewModel level)
                _vm?.MoveSortLevelTo(level, index);
        });
        Grid.ColumnReordered += (_, e) =>
        {
            if (_vm is not null && _columnKeys.TryGetValue(e.Column, out var key))
                _vm.ColumnMovedTo(key, e.Column.DisplayIndex - LeadingColumns);
        };
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_vm is not null)
        {
            _vm.ColumnsChanged -= OnColumnsChanged;
            _vm.PropertyChanged -= OnViewModelChanged;
        }
        _vm = DataContext as DataListViewModel;
        if (_vm is null)
            return;
        _vm.ColumnsChanged += OnColumnsChanged;
        _vm.PropertyChanged += OnViewModelChanged;
        RebuildColumns();
        UpdateItems();
        Grid.Classes.Set("compact", _vm.IsCompact);
    }

    void OnColumnsChanged(object? sender, EventArgs e) => RebuildColumns();

    ChipRow? _chipRow;

    readonly RowSource _rowSource = new();
    DataGridCollectionView? _view;
    object? _groupedBy;

    /// <summary>The toolbar width under which its tools were seen to wrap (labels drop below it).</summary>
    double _tinyBelow;

    void OnChipsHidden(object? sender, EventArgs e)
    {
        if (sender is ChipRow row)
            _vm?.SetHiddenChips(row.Hidden.OfType<SavedViewItem>().ToArray());
    }

    /// <summary>
    /// False while the list is off screen (another tab is showing) and until it has settled
    /// back. The grid drops part of its selection while being detached and re-attached, and that
    /// churn must not uncheck rows: the view model's selection is put back once it settles.
    /// </summary>
    bool _onScreen;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_vm is null)
                return;
            _syncingSelection = true;
            Grid.SelectedItem = _vm.SelectedRow;
            _syncingSelection = false;
            ShowChecked();
            _onScreen = true;
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _onScreen = false;
        base.OnDetachedFromVisualTree(e);
    }

    void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DataListViewModel.Rows):
            case nameof(DataListViewModel.SelectedGroup):
                UpdateItems();
                break;
            case nameof(DataListViewModel.IsCompact):
                Grid.Classes.Set("compact", _vm!.IsCompact);
                break;
            case nameof(DataListViewModel.SelectedRow) when !_syncingSelection:
                _syncingSelection = true;
                Grid.SelectedItem = _vm!.SelectedRow;
                _syncingSelection = false;
                // A row chosen from elsewhere (a link, Ctrl+K, a report) is brought into view.
                if (_vm.SelectedRow is { } chosen && Grid.SelectedItem == chosen)
                    Grid.ScrollIntoView(chosen, null);
                break;
            case nameof(DataListViewModel.SelectedRows) when !_syncingSelection:
                ShowChecked();
                break;
        }
    }

    // ---- Ticks -----------------------------------------------------------------------------
    // The list keeps its ticked rows itself rather than in the grid's selection. The grid's way,
    // one SelectedItems.Add a row, searches the list for each row and compares the whole selection
    // after each one (ticking half of 33,000 devices took 18 minutes), and in a grouped list it
    // finds each row by counting through its group. Here a tick is a set lookup, and a change of
    // ticks redraws only the rows on screen.

    readonly HashSet<object> _ticked = new(ReferenceEqualityComparer.Instance);
    readonly HashSet<DataGridRow> _liveRows = [];
    readonly HashSet<CheckBox> _liveChecks = [];

    /// <summary>How many rows are ticked (for the checks).</summary>
    public int TickedCount => _ticked.Count;

    public bool IsTicked(object row) => _ticked.Contains(row);

    /// <summary>The ticked rows in the list's order, for the view model.</summary>
    object[] TickedInOrder() =>
        _ticked.Count == 0 ? [] : _vm is null ? [.. _ticked] : _vm.Rows.Where(_ticked.Contains).ToArray();

    /// <summary>Redraws the rows and checkboxes on screen from the ticks, and the header box.</summary>
    void ShowTicks()
    {
        foreach (var row in _liveRows)
            row.Classes.Set("ticked", row.DataContext is { } item && _ticked.Contains(item));
        foreach (var check in _liveChecks)
            check.IsChecked = check.DataContext is { } item && _ticked.Contains(item);
        UpdateSelectAll();
    }

    /// <summary>Takes the view model's checked rows (after Clear selection, a reload or a paste).</summary>
    void ShowChecked()
    {
        if (_vm is null)
            return;
        _ticked.Clear();
        _ticked.UnionWith(_vm.SelectedRows);
        _syncingSelection = true;
        if (_vm.SelectedRow is { } single && ShownPositions().ContainsKey(single))
            Grid.SelectedItem = single;
        _syncingSelection = false;
        ShowTicks();
    }

    /// <summary>Ticks every row the list shows, or clears every tick (and the preview with it).</summary>
    void SetAllTicked(bool tick)
    {
        if (_vm is null)
            return;
        _ticked.Clear();
        if (tick)
            _ticked.UnionWith(_vm.Rows);
        _syncingSelection = true;
        _vm.SelectedRows = TickedInOrder();
        if (!tick)
        {
            _vm.SelectedRow = null;
            Grid.SelectedItem = null;
        }
        _syncingSelection = false;
        ShowTicks();
    }

    /// <summary>Each row the grid shows and its position there (grouped lists show rows group by group).</summary>
    Dictionary<object, int> ShownPositions()
    {
        var positions = new Dictionary<object, int>(ReferenceEqualityComparer.Instance);
        if (Grid.ItemsSource is System.Collections.IEnumerable items)
            foreach (var row in items)
                positions.TryAdd(row, positions.Count);
        return positions;
    }

    // ---- Checkboxes (bulk edit) -------------------------------------------------------------

    /// <summary>Columns before the list's own: the checkbox and the row actions.</summary>
    const int LeadingColumns = 2;

    CheckBox? _selectAll;

    /// <summary>
    /// A checkbox per row, so picking several rows needs no hidden gesture (Ctrl- and
    /// Shift-click work too). The header box checks or clears every row in the list.
    /// </summary>
    DataGridTemplateColumn CheckColumn()
    {
        _selectAll = new CheckBox { HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 0, Padding = new Thickness(0) };
        _selectAll.Bind(ToolTip.TipProperty, new Binding(nameof(DataListViewModel.SelectAllTip)) { Source = _vm });
        _selectAll.Click += (_, e) =>
        {
            SetAllTicked(!(_ticked.Count > 0 && _ticked.Count >= (_vm?.Rows.Count ?? 0)));
            e.Handled = true;
        };
        _liveChecks.Clear();
        return new DataGridTemplateColumn
        {
            Header = _selectAll,
            Width = new DataGridLength(44),
            CanUserResize = false,
            CanUserReorder = false,
            CanUserSort = false,
            CellTemplate = new FuncDataTemplate<object>((_, _) =>
            {
                var check = new CheckBox { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MinWidth = 0, Padding = new Thickness(0) };
                // Recycled with its row, so it follows the row it's on now.
                _liveChecks.Add(check);
                check.DataContextChanged += (_, _) => check.IsChecked = check.DataContext is { } item && _ticked.Contains(item);
                ToolTip.SetTip(check, "Check to include this row when editing several at once. Shift-click checks or clears every row from the last one you clicked.");
                // Click carries no key state, so Shift is read as the pointer goes down.
                var shift = false;
                check.AddHandler(PointerPressedEvent, (_, e) => shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift),
                    RoutingStrategies.Tunnel, handledEventsToo: true);
                check.Click += (_, e) =>
                {
                    if (check.DataContext is { } row)
                        ToggleChecked(row, shift);
                    e.Handled = true;
                };
                return check;
            }, supportsRecycling: true),
        };
    }

    /// <summary>The row whose checkbox was clicked last: where a Shift-click range starts.</summary>
    object? _checkAnchor;

    /// <summary>
    /// Checks or clears one row; with Shift, every row from the last one clicked to this one
    /// takes this row's new state (as in a mail inbox). The view model hears about it once.
    /// </summary>
    void ToggleChecked(object row, bool range)
    {
        var check = !_ticked.Contains(row);
        IEnumerable<object> rows = [row];
        // In the order shown (grouped lists show rows group by group).
        if (range && _checkAnchor is { } anchor && !ReferenceEquals(anchor, row))
        {
            var shown = ShownPositions();
            if (shown.TryGetValue(anchor, out var from) && shown.TryGetValue(row, out var to))
            {
                var (low, high) = (Math.Min(from, to), Math.Max(from, to));
                rows = shown.Where(p => p.Value >= low && p.Value <= high).Select(p => p.Key);
            }
        }
        _checkAnchor = row;
        if (check)
            _ticked.UnionWith(rows);
        else
            _ticked.ExceptWith(rows);

        if (_vm is not null)
        {
            _syncingSelection = true;
            _vm.SelectedRows = TickedInOrder();
            // One row ticked is the one previewed; none ticked, nothing is. With several the
            // pane shows the selection, and the highlighted row stays where it was.
            if (_ticked.Count <= 1)
            {
                var single = _ticked.FirstOrDefault();
                _vm.SelectedRow = single;
                Grid.SelectedItem = single;
            }
            _syncingSelection = false;
        }
        ShowTicks();
    }

    void UpdateSelectAll()
    {
        if (_selectAll is null)
            return;
        var count = _ticked.Count;
        var total = _vm?.Rows.Count ?? 0;
        // Checked when every row is, cleared when none is, and in between when only some are.
        // One row on its own is the row being previewed, not a selection (as the list counts it).
        // An empty list, or one with nothing ticked, shows unticked (not "all of none").
        _selectAll.IsChecked = total == 0 || count == 0 || (count <= 1 && total > 1) ? false : count >= total ? true : null;
    }

    void UpdateItems()
    {
        if (_vm is null)
            return;
        // New rows make the grid drop and re-raise its selection part-way through; none of that
        // may reach the view model, or checked rows would be lost. The view model's selection is
        // put back afterwards.
        _syncingSelection = true;
        // One view kept on the grid over one collection whose contents are swapped, grouped or
        // not: the grid reuses its rows rather than building them all again.
        _view ??= new DataGridCollectionView(_rowSource);
        using (_view.DeferRefresh())
        {
            _rowSource.Show(_vm.Rows);
            var grouped = _vm.IsGrouped;
            if (_view.GroupDescriptions.Count > 0 && (!grouped || !ReferenceEquals(_groupedBy, _vm.SelectedGroup)))
                _view.GroupDescriptions.Clear();
            if (grouped && _view.GroupDescriptions.Count == 0)
                _view.GroupDescriptions.Add(new KeyGroup(_vm));
            _groupedBy = grouped ? _vm.SelectedGroup : null;
        }
        if (!ReferenceEquals(Grid.ItemsSource, _view))
            Grid.ItemsSource = _view;
        Grid.SelectedItem = _vm.SelectedRow;
        _syncingSelection = false;
        ShowChecked();
    }

    /// <summary>Groups rows by the view model's group key for the chosen field.</summary>
    sealed class KeyGroup(DataListViewModel vm) : DataGridGroupDescription
    {
        public override object GroupKeyFromItem(object item, int level, CultureInfo culture) => vm.GroupKeyOf(item);
    }

    // ---- Columns ----------------------------------------------------------------------------

    void RebuildColumns()
    {
        if (_vm is null)
            return;
        // Not Columns.Clear(): with grouped rows the grid keeps a hidden spacer column, and
        // Clear() drops it while leaving it flagged as present, so the next Add inserts one past
        // the end and throws (DataGridColumnCollection.ClearItems vs InsertItem, DataGrid 12.1).
        // Removing one at a time goes through the path that accounts for the spacer.
        for (var i = Grid.Columns.Count - 1; i >= 0; i--)
            Grid.Columns.RemoveAt(i);
        _columnKeys.Clear();
        _baseWidths.Clear();
        Grid.Columns.Add(CheckColumn());
        Grid.Columns.Add(ActionsColumn());
        foreach (var c in _vm.Columns.Where(c => c.IsVisible))
        {
            var column = new DataGridTemplateColumn
            {
                Header = HeaderFor(c),
                CellTemplate = new FuncDataTemplate<object>((_, _) => CellFor(c), supportsRecycling: true),
                MinWidth = c.MinWidth,
                Width = new DataGridLength(Math.Max(c.Width ?? c.MinWidth, c.MinWidth)),
                CanUserSort = false,
                CanUserReorder = c.CanHide,
            };
            column.PropertyChanged += (_, e) =>
            {
                // Widths set by fitting aren't the admin's choice; a drag is, kept at its unstretched
                // size so it reads the same in a narrower window.
                if (_fitting || e.Property != DataGridColumn.WidthProperty || e.NewValue is not DataGridLength { IsAbsolute: true } width)
                    return;
                var unstretched = Math.Max(c.MinWidth, width.Value / _scale);
                _baseWidths[column] = unstretched;
                _vm?.ColumnResized(c.Key, Math.Round(unstretched));
            };
            _columnKeys[column] = c.Key;
            _baseWidths[column] = column.Width.Value;
            Grid.Columns.Add(column);
        }
        _scale = 1;
        FitColumns();
    }

    // ---- Filling a wide window --------------------------------------------------------------
    // The columns have set widths. In a window wider than them they stretch in proportion to fill
    // the table, rather than leaving an empty strip on the right; narrower, they keep their widths
    // and the table scrolls sideways.

    readonly Dictionary<DataGridColumn, double> _baseWidths = [];
    double _scale = 1;
    bool _fitting;

    /// <summary>Room the vertical scrollbar and borders need, so fitting never adds a sideways scroll.</summary>
    const double FitSlack = 22;

    void FitColumns()
    {
        if (_baseWidths.Count == 0 || Grid.Bounds.Width <= 0)
            return;
        var fixedWidth = Grid.Columns.Where(c => c.IsVisible && !_baseWidths.ContainsKey(c)).Sum(c => c.ActualWidth > 0 ? c.ActualWidth : c.Width.Value);
        var wanted = _baseWidths.Where(b => b.Key.IsVisible).Sum(b => b.Value);
        var room = Grid.Bounds.Width - fixedWidth - FitSlack;
        var scale = wanted > 0 && room > wanted ? room / wanted : 1;
        if (Math.Abs(scale - _scale) < 0.001 && scale == 1)
            return;
        _scale = scale;
        _fitting = true;
        try
        {
            foreach (var (column, width) in _baseWidths)
                column.Width = new DataGridLength(Math.Floor(width * scale));
        }
        finally
        {
            _fitting = false;
        }
    }

    DataGridTemplateColumn ActionsColumn() => new()
    {
        Header = "",
        Width = new DataGridLength(48),
        CanUserResize = false,
        CanUserReorder = false,
        CanUserSort = false,
        CellTemplate = new FuncDataTemplate<object>((_, _) =>
        {
            // Opening is the name link; this column carries everything else for the row.
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };
            Button? more = null;
            more = RowButton("MoreHorizontal", "More actions", row => BuildMenu(row).ShowAt(more!));
            panel.Children.Add(more);
            return panel;
        }, supportsRecycling: true),
    };

    static Button RowButton(string icon, string tip, Action<object> run)
    {
        var button = new Button { Content = new FluentIcon { Icon = IconName.Parse(icon), FontSize = 16 } };
        button.Classes.Add("rowaction");
        ToolTip.SetTip(button, tip);
        button.Click += (_, e) =>
        {
            if (button.DataContext is { } row)
                run(row);
            e.Handled = true;
        };
        return button;
    }

    Control HeaderFor(ColumnViewModel c)
    {
        var label = new TextBlock { Text = c.Header, VerticalAlignment = VerticalAlignment.Center, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
        var arrow = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontWeight = Avalonia.Media.FontWeight.Bold };
        arrow.Bind(TextBlock.TextProperty, new Binding(nameof(ColumnViewModel.SortGlyph)));
        arrow.Bind(IsVisibleProperty, new Binding(nameof(ColumnViewModel.IsSorted)));
        arrow.Bind(TextBlock.ForegroundProperty, this.GetResourceObservable("Accent"));

        // Sized and coloured here rather than by a style class: inside the header presenter the
        // class style lost its size, leaving an unreadable sliver.
        var priorityText = new TextBlock
        {
            FontSize = 11,
            FontWeight = Avalonia.Media.FontWeight.Bold,
            Foreground = Avalonia.Media.Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        priorityText.Bind(TextBlock.TextProperty, new Binding(nameof(ColumnViewModel.PriorityText)));
        var priority = new Border
        {
            Child = priorityText,
            MinWidth = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(5, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        priority.Bind(Border.BackgroundProperty, this.GetResourceObservable("AccentFill"));
        priority.Bind(IsVisibleProperty, new Binding(nameof(ColumnViewModel.ShowPriority)));
        ToolTip.SetTip(priority, "Sort level");

        // Indicators dock right and the name fills what's left, so a narrow column trims its name
        // ("Departm…") and never its sort arrow or level number.
        arrow.Margin = new Thickness(4, 0, 0, 0);
        priority.Margin = new Thickness(4, 0, 0, 0);
        DockPanel.SetDock(priority, Dock.Right);
        DockPanel.SetDock(arrow, Dock.Right);
        var title = new DockPanel { Children = { priority, arrow, label } };
        var sortButton = new Button { Content = title, IsEnabled = c.CanSort, HorizontalContentAlignment = HorizontalAlignment.Stretch };
        sortButton.Classes.Add("header");
        sortButton.Bind(ToolTip.TipProperty, new Binding(nameof(ColumnViewModel.SortTip)));
        sortButton.Click += (_, _) => _vm?.SortByColumn(c);

        var menuButton = new Button { Content = new FluentIcon { Icon = FluentIcons.Common.Icon.ChevronDown, FontSize = 12 }, Padding = new Thickness(4) };
        menuButton.Classes.Add("rowaction");
        ToolTip.SetTip(menuButton, $"{c.Header} options: sort, filter, group, hide");
        menuButton.Click += (_, _) => ColumnMenu(c).ShowAt(menuButton);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), DataContext = c };
        grid.Children.Add(sortButton);
        Avalonia.Controls.Grid.SetColumn(menuButton, 1);
        grid.Children.Add(menuButton);
        return grid;
    }

    MenuFlyout ColumnMenu(ColumnViewModel c)
    {
        var menu = new MenuFlyout();
        if (c.CanSort)
        {
            menu.Items.Add(Item("Sort A → Z, by This Column Only", "TextSortAscending", () => _vm?.SortColumnAscending(c)));
            menu.Items.Add(Item("Sort Z → A, by This Column Only", "TextSortDescending", () => _vm?.SortColumnDescending(c)));
            menu.Items.Add(Item("Add as the Next Sort Level", "ArrowSort", () => _vm?.AddSortByColumn(c)));
            menu.Items.Add(Item("Open the Sort Panel…", "ArrowSort", () => _vm?.OpenSortPanel()));
            menu.Items.Add(new Separator());
            menu.Items.Add(Item($"Filter by {c.Header}…", "Filter", () => _vm?.FilterByColumn(c)));
            if (_vm?.CanGroupBy(c) == true)
                menu.Items.Add(Item($"Group by {c.Header}", "GroupList", () => _vm?.GroupByColumn(c)));
        }
        if (c.CanHide)
        {
            menu.Items.Add(new Separator());
            menu.Items.Add(Item("Hide This Column", "EyeOff", () => _vm?.ToggleColumn(c)));
        }
        return menu;
    }

    static MenuItem Item(string header, string icon, Action run)
    {
        var item = new MenuItem { Header = header, Icon = new FluentIcon { Icon = IconName.Parse(icon), FontSize = 14 } };
        item.Click += (_, _) => run();
        return item;
    }

    // ---- Cells ------------------------------------------------------------------------------

    static Binding Row<T>(Func<object, T> get) =>
        new(".") { Converter = new FuncValueConverter<object?, T?>(r => r is null ? default : get(r)) };

    Control CellFor(ColumnViewModel c)
    {
        switch (c.Cell)
        {
            case CellKind.Primary:
            {
                var initials = new TextBlock();
                initials.Bind(TextBlock.TextProperty, Row(c.Initials));
                var avatar = new Border { Child = initials, VerticalAlignment = VerticalAlignment.Center };
                avatar.Classes.Add("avatar");
                avatar.Classes.Add("small");
                // The name is the way into the record: one click, styled as a link.
                var nameText = new TextBlock { TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
                nameText.Bind(TextBlock.TextProperty, Row(c.Text));
                var name = new Button { Content = nameText };
                name.Classes.Add("namelink");
                name.Bind(ToolTip.TipProperty, Row(r => $"Open {c.Text(r)}"));
                name.Click += (_, e) =>
                {
                    if (name.DataContext is { } row)
                        _vm?.OpenRow(row);
                    e.Handled = true;
                };
                var sub = new TextBlock { TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
                sub.Classes.Add("caption");
                sub.Classes.Add("subtitle");
                sub.Bind(TextBlock.TextProperty, Row(c.Subtitle));
                sub.Bind(ToolTip.TipProperty, Row(c.Subtitle));
                var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { name, sub } };
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12, Margin = new Thickness(12, 4) };
                grid.Classes.Add("primarycell");
                grid.Children.Add(avatar);
                Avalonia.Controls.Grid.SetColumn(text, 1);
                grid.Children.Add(text);
                return grid;
            }
            case CellKind.Badge:
            {
                var badge = new Badge { Margin = new Thickness(12, 0), HorizontalAlignment = HorizontalAlignment.Left };
                badge.Bind(Badge.TextProperty, Row(r => c.Badge!(r).Text));
                badge.Bind(Badge.KindProperty, Row(r => c.Badge!(r).Kind));
                // No text, no pill (a role that isn't privileged).
                badge.Bind(IsVisibleProperty, Row(r => !string.IsNullOrEmpty(c.Badge!(r).Text)));
                return badge;
            }
            case CellKind.Badges:
            {
                // The first value, then "+N" for the rest: long product names never get cut
                // off mid-pill, and the tooltip lists them all.
                var first = new Badge { Kind = BadgeKind.Info, MaxWidth = 210 };
                first.Bind(Badge.TextProperty, Row(r => c.Badges(r).FirstOrDefault()));
                first.Bind(IsVisibleProperty, Row(r => c.Badges(r).Count > 0));
                var more = new Badge { Kind = BadgeKind.Neutral, Margin = new Thickness(6, 0, 0, 0) };
                more.Bind(Badge.TextProperty, Row(r => $"+{c.Badges(r).Count - 1}"));
                more.Bind(IsVisibleProperty, Row(r => c.Badges(r).Count > 1));
                var empty = new TextBlock { Text = c.EmptyText, VerticalAlignment = VerticalAlignment.Center };
                empty.Classes.Add("caption");
                empty.Bind(IsVisibleProperty, Row(r => c.Badges(r).Count == 0));
                // In a narrow column the first pill shortens to "…" inside its edge and "+N" stays
                // in view (a StackPanel would let both run on past the column).
                var panel = new Grid
                {
                    ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(12, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { first, more, empty },
                };
                Avalonia.Controls.Grid.SetColumn(more, 1);
                panel.Bind(ToolTip.TipProperty, Row(r => c.Badges(r).Count == 0 ? null : string.Join("\n", c.Badges(r))));
                return panel;
            }
            case CellKind.Date when c.DateCell is { } date:
            {
                var plain = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
                plain.Bind(TextBlock.TextProperty, Row(r => date(r).Relative));
                plain.Bind(IsVisibleProperty, Row(r => date(r).Tone is null));
                var toned = new Badge();
                toned.Bind(Badge.TextProperty, Row(r => date(r).Relative));
                toned.Bind(Badge.KindProperty, Row(r => date(r).Tone ?? BadgeKind.Neutral));
                toned.Bind(IsVisibleProperty, Row(r => date(r).Tone is not null));
                var panel = new Panel { Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center, Children = { plain, toned } };
                panel.Bind(ToolTip.TipProperty, Row(r => date(r).Exact));
                return panel;
            }
            case CellKind.Number:
            {
                var text = new TextBlock { Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
                text.Bind(TextBlock.TextProperty, Row(c.Plain));
                return text;
            }
            default:
            {
                var text = new TextBlock { Margin = new Thickness(12, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis };
                text.Bind(TextBlock.TextProperty, Row(c.Text));
                text.Bind(ToolTip.TipProperty, Row(c.Text));
                return text;
            }
        }
    }

    // ---- Menus, clipboard, export -----------------------------------------------------------

    static object? RowOf(object? source) =>
        (source as Visual)?.FindAncestorOfType<DataGridRow>(includeSelf: true)?.DataContext;

    void OnContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (_vm is null || RowOf(e.Source) is not { } row)
            return;
        _vm.SelectedRow = row;
        BuildMenu(row).ShowAt(Grid, showAtPointer: true);
        e.Handled = true;
    }

    MenuFlyout BuildMenu(object row)
    {
        var menu = new MenuFlyout();
        foreach (var item in _vm!.MenuFor(row))
        {
            if (item.IsSeparator)
            {
                menu.Items.Add(new Separator());
                continue;
            }
            menu.Items.Add(Item(item.Label, item.Icon, () =>
            {
                if (item.CopyText is { } text)
                    _ = CopyAnywhere.CopyAsync(this, text);
                else
                    item.Run?.Invoke();
            }));
        }
        return menu;
    }

    void OnCopyAll(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _ = CopyAnywhere.CopyAsync(this, _vm.TableText(_vm.Rows));
    }

    void OnCopyTicked(object? sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            _ = CopyAnywhere.CopyAsync(this, _vm.TableText(_vm.SelectedRows));
    }

    // Menu rows run their action and close their menu.

    void OnFilterFieldClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is FilterMenuItem item)
        {
            FilterButton.Flyout?.Hide();
            _vm?.EditFilter(item.Field);
            if (_vm is not null)
                _vm.FilterFieldSearch = "";
        }
    }

    void OnGroupClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is GroupMenuItem item)
        {
            GroupButton.Flyout?.Hide();
            _vm?.SelectGroup(item.Option);
        }
    }

    void OnMoreViewClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is SavedViewItem view)
        {
            MoreViewsButton.Flyout?.Hide();
            _vm?.ApplyView(view);
        }
    }

    void OnSaveView(object? sender, RoutedEventArgs e)
    {
        if (_vm is null || string.IsNullOrWhiteSpace(_vm.NewViewName))
        {
            NewViewNameBox.Focus();
            return;
        }
        _vm.SaveViewAsCommand.Execute(null);
        SaveViewButton.Flyout?.Hide();
    }

    void OnManageViews(object? sender, RoutedEventArgs e)
    {
        SaveViewButton.Flyout?.Hide();
        _vm?.OpenViewsPanelCommand.Execute(null);
    }

    async void OnExport(object? sender, RoutedEventArgs e) => await SaveCsvAsync(tickedOnly: false);

    async void OnExportTicked(object? sender, RoutedEventArgs e) => await SaveCsvAsync(tickedOnly: true);

    /// <summary>Every row the list shows, or only the ticked rows, saved as a CSV file the admin names.</summary>
    async Task SaveCsvAsync(bool tickedOnly)
    {
        if (_vm is null || TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            return;
        var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = tickedOnly ? "Export the Ticked Rows to CSV" : "Export to CSV",
            SuggestedFileName = tickedOnly ? _vm.SuggestedTickedExportName : _vm.SuggestedExportName,
            DefaultExtension = "csv",
            FileTypeChoices = [new FilePickerFileType("CSV File") { Patterns = ["*.csv"] }],
        });
        if (file is null)
            return;
        // The file should match Microsoft 365 now: changes since the last check come in first
        // (the list reloads with them), usually in a few seconds.
        _vm.ShowLoading("Checking Microsoft 365 for changes before saving…");
        string? note;
        try
        {
            note = await Tenantry.ViewModels.Freshness.BeforeExportAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            note = $"Couldn't check for changes ({Tenantry.ViewModels.Friendly.Message(ex)}), so the file uses the copy as it was.";
        }
        finally
        {
            _vm.ShowLoading(null);
        }
        if (note is not null)
            _vm.ShowLoadError(note);
        // Read after the check: the list may have reloaded, and ticks stay on rows still listed.
        var rows = tickedOnly ? _vm.SelectedRows : null;
        // A file open in Excel, or a folder that can't be written, says so above the list
        // rather than closing the app.
        try
        {
            await using var stream = await file.OpenWriteAsync();
            // UTF-8 with a byte-order mark, so Excel reads names with accents correctly.
            await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            _vm.ExportCsv(writer, rows);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _vm.ShowLoadError($"Couldn't save the CSV file: {ex.Message} If it's open in another app, close it and try again.");
        }
    }
}
