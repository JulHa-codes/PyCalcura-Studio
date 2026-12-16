using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace PyCalcuraStudio;

/// Values of one workspace variable (the counterpart of WorkspaceWindowController): a virtualized grid that loads
/// tiles of 24 × 8 cells through `inspect`, 16 columns per page, go-to-cell, and editing through `edit`.
public sealed class VariableWindow : Window
{
    private readonly record struct Tile(int Row, int Column);

    private const int TileRows = 24;
    private const int TileColumns = 8;
    private const int ColumnsPerPage = 16;
    private const double RowHeight = 24;
    private const double IndexWidth = 64;
    private const double ColumnWidth = 104;

    private WorkspaceVariable variable;
    private readonly IdeRequest request;
    private readonly Action<JsonObject> onSnapshot;
    private readonly Action? onFirstViewport;
    private readonly TextBlock details = new() { TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock columnPage = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox cellAddress = new() { PlaceholderText = "Row, column", Width = 120 };
    private readonly ScrollViewer scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollMode = ScrollMode.Enabled, ZoomMode = ZoomMode.Disabled, IsTabStop = true,
    };
    private readonly Microsoft.UI.Xaml.Controls.Canvas surface = new();
    private readonly Microsoft.UI.Xaml.Controls.Canvas header = new() { Height = RowHeight };
    private readonly TranslateTransform headerShift = new();
    private readonly Border selection = new() { Height = RowHeight, Width = ColumnWidth, Visibility = Visibility.Collapsed, BorderThickness = new Thickness(2) };
    private readonly List<(Border Box, TextBlock Text)> cells = [];
    private readonly Dictionary<Tile, List<List<string>>> tiles = [];
    private readonly HashSet<Tile> pending = [];
    private readonly HashSet<Tile> failed = [];
    private HashSet<Tile> visibleTiles = [];
    private int columnOffset;
    private int generation;
    private bool displayedViewport;
    private bool layoutQueued;
    private (int Row, int Column)? selected;
    private readonly FontFamily mono = new("Cascadia Mono, Consolas");

    public VariableWindow(WorkspaceVariable variable, IdeRequest request, Action<JsonObject> onSnapshot, Action onClose,
                          Action? onFirstViewport = null)
    {
        this.variable = variable;
        this.request = request;
        this.onSnapshot = onSnapshot;
        this.onFirstViewport = onFirstViewport;
        WindowSupport.Prepare(this, variable.Name, 660, 460, 390, 240);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(scroll, "Variable values");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cellAddress, "Go to row and column");

        var previous = new Button { Content = "Previous" };
        var next = new Button { Content = "Next" };
        previous.Click += (_, _) => GoToColumn(Math.Max(0, columnOffset - ColumnsPerPage));
        next.Click += (_, _) =>
        {
            if (columnOffset + ColumnsPerPage < this.variable.Columns) GoToColumn(columnOffset + ColumnsPerPage);
        };
        cellAddress.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            GoToCell();
            e.Handled = true;
        };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        controls.Children.Add(previous);
        controls.Children.Add(next);
        controls.Children.Add(columnPage);
        controls.Children.Add(cellAddress);

        selection.BorderBrush = Theme.Resource("StudioAccentBrush");
        surface.Children.Add(selection);
        scroll.Content = surface;
        scroll.ViewChanged += (_, _) => QueueLayout();
        scroll.SizeChanged += (_, _) => QueueLayout();
        surface.DoubleTapped += Surface_DoubleTapped;
        surface.Tapped += (_, e) => Select(e.GetPosition(surface));
        scroll.KeyDown += Scroll_KeyDown;
        header.RenderTransform = headerShift;
        header.Background = Theme.Resource("StudioCardHeaderBrush");
        var headerClip = new Border { Child = header, Height = RowHeight };
        headerClip.SizeChanged += (_, args) =>
            headerClip.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, args.NewSize.Width, args.NewSize.Height) };

        var root = new Grid { Padding = new Thickness(0, 10, 0, 0), RowSpacing = 8 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        details.Margin = new Thickness(12, 0, 12, 0);
        controls.Margin = new Thickness(12, 0, 12, 0);
        root.Children.Add(details);
        Grid.SetRow(controls, 1);
        root.Children.Add(controls);
        Grid.SetRow(headerClip, 2);
        root.Children.Add(headerClip);
        Grid.SetRow(scroll, 3);
        root.Children.Add(scroll);
        Content = root;
        Activated += (_, _) => QueueLayout();
        Closed += (_, _) => onClose();
        RebuildColumns();
        UpdateDetails();
    }

    private int PageColumns => Math.Max(0, Math.Min(columnOffset + ColumnsPerPage, variable.Columns) - columnOffset);
    private int RowCount => variable.Shape.Count < 3 ? variable.Rows : 0;

    public void Refresh(WorkspaceVariable value)
    {
        var shapeChanged = !variable.Shape.SequenceEqual(value.Shape);
        variable = value;
        generation++;
        tiles.Clear();
        pending.Clear();
        failed.Clear();
        if (shapeChanged)
        {
            columnOffset = Math.Min(columnOffset, Math.Max(0, (variable.Columns - 1) / ColumnsPerPage * ColumnsPerPage));
            RebuildColumns();
        }
        UpdateDetails();
        QueueLayout();
    }

    private void RebuildColumns()
    {
        header.Children.Clear();
        var end = Math.Min(columnOffset + ColumnsPerPage, variable.Columns);
        header.Children.Add(HeaderCell("#", 0, IndexWidth));
        for (var column = columnOffset; column < end; column++)
        {
            header.Children.Add(HeaderCell((column + 1).ToString(), IndexWidth + (column - columnOffset) * ColumnWidth, ColumnWidth));
        }
        header.Width = IndexWidth + PageColumns * ColumnWidth;
        surface.Width = header.Width;
        surface.Height = RowCount * RowHeight;
        columnPage.Text = end > columnOffset ? $"{columnOffset + 1}–{end} of {variable.Columns}" : "0 columns";
        if (selected is { } cell && (cell.Column < columnOffset || cell.Column >= end || cell.Row >= RowCount)) selected = null;
        QueueLayout();
    }

    private Border HeaderCell(string text, double left, double width)
    {
        var cell = new Border
        {
            Width = width, Height = RowHeight, BorderThickness = new Thickness(0, 0, 1, 1), Padding = new Thickness(6, 0, 6, 0),
            BorderBrush = Theme.Resource("StudioCardBorderBrush"),
            Child = new TextBlock
            {
                Text = text, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(cell, left);
        return cell;
    }

    private void UpdateDetails()
    {
        var text = $"{variable.Type}   {variable.SizeLabel}";
        details.Text = variable.Editable ? text + "   Double-click a cell to edit" : text + "   " + variable.Preview.Replace('\n', ' ');
    }

    private void QueueLayout()
    {
        if (layoutQueued) return;
        layoutQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            layoutQueued = false;
            LayoutCells();
            RequestVisibleTiles();
        });
    }

    private (int FirstRow, int LastRow, int FirstColumn, int LastColumn)? VisibleRange()
    {
        if (RowCount == 0 || PageColumns == 0 || scroll.ViewportHeight <= 0) return null;
        var firstRow = Math.Clamp((int)(scroll.VerticalOffset / RowHeight), 0, RowCount - 1);
        var lastRow = Math.Clamp((int)((scroll.VerticalOffset + scroll.ViewportHeight) / RowHeight), firstRow, RowCount - 1);
        var firstColumn = Math.Clamp((int)((scroll.HorizontalOffset - IndexWidth) / ColumnWidth), 0, PageColumns - 1);
        var lastColumn = Math.Clamp((int)((scroll.HorizontalOffset + scroll.ViewportWidth - IndexWidth) / ColumnWidth), firstColumn, PageColumns - 1);
        return (firstRow, lastRow, columnOffset + firstColumn, columnOffset + lastColumn);
    }

    /// Places pooled text cells over the visible part of the grid.
    private void LayoutCells()
    {
        headerShift.X = -scroll.HorizontalOffset;
        var range = VisibleRange();
        var used = 0;
        if (range is { } visible)
        {
            var alternate = Theme.Resource("StudioCardHeaderBrush");
            var line = Theme.Resource("StudioCardBorderBrush");
            for (var row = visible.FirstRow; row <= visible.LastRow; row++)
            {
                Place(used++, row, -1, (row + 1).ToString(), alternate, line);
                for (var column = visible.FirstColumn; column <= visible.LastColumn; column++)
                {
                    Place(used++, row, column, CellValue(row, column) ?? "", row % 2 == 1 ? alternate : null, line);
                }
            }
        }
        for (var index = used; index < cells.Count; index++) cells[index].Box.Visibility = Visibility.Collapsed;
        if (selected is { } cell && range is not null)
        {
            selection.Visibility = Visibility.Visible;
            Microsoft.UI.Xaml.Controls.Canvas.SetLeft(selection, IndexWidth + (cell.Column - columnOffset) * ColumnWidth);
            Microsoft.UI.Xaml.Controls.Canvas.SetTop(selection, cell.Row * RowHeight);
        }
        else
        {
            selection.Visibility = Visibility.Collapsed;
        }
    }

    private void Place(int index, int row, int column, string value, Brush? background, Brush line)
    {
        if (index >= cells.Count)
        {
            var text = new TextBlock
            {
                FontFamily = mono, FontSize = 12, TextAlignment = TextAlignment.Right, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var box = new Border { Height = RowHeight, Padding = new Thickness(6, 0, 6, 0), BorderThickness = new Thickness(0, 0, 1, 1), Child = text };
            surface.Children.Insert(0, box);
            cells.Add((box, text));
        }
        var (cellBox, cellText) = cells[index];
        cellBox.Visibility = Visibility.Visible;
        cellBox.Width = column < 0 ? IndexWidth : ColumnWidth;
        cellBox.Background = background;
        cellBox.BorderBrush = line;
        cellText.Text = value;
        cellText.Foreground = column < 0 ? Theme.Resource("StudioMutedBrush") : null;
        if (cellText.Foreground is null) cellText.ClearValue(TextBlock.ForegroundProperty);
        ToolTipService.SetToolTip(cellBox, column < 0 || value.Length == 0 ? null : value);
        Microsoft.UI.Xaml.Controls.Canvas.SetLeft(cellBox, column < 0 ? 0 : IndexWidth + (column - columnOffset) * ColumnWidth);
        Microsoft.UI.Xaml.Controls.Canvas.SetTop(cellBox, row * RowHeight);
    }

    private void RequestVisibleTiles()
    {
        if (VisibleRange() is not { } range || variable.Shape.Count >= 3) return;
        var rowStarts = new List<int>();
        for (var row = range.FirstRow / TileRows * TileRows; row <= range.LastRow; row += TileRows) rowStarts.Add(row);
        var columnStarts = new List<int>();
        for (var column = range.FirstColumn / TileColumns * TileColumns; column <= range.LastColumn; column += TileColumns) columnStarts.Add(column);
        visibleTiles = rowStarts.SelectMany(row => columnStarts.Select(column => new Tile(row, column))).ToHashSet();
        for (var start = 0; start < rowStarts.Count; start += 4)
        {
            var needed = rowStarts.Skip(start).Take(4).SelectMany(row => columnStarts.Select(column => new Tile(row, column)))
                .Where(tile => !tiles.ContainsKey(tile) && !failed.Contains(tile) && !pending.Contains(tile)).ToList();
            RequestTiles(needed);
        }
        CompleteFirstViewport();
    }

    private async void RequestTiles(List<Tile> requested)
    {
        if (requested.Count == 0) return;
        var firstRow = requested.Min(tile => tile.Row);
        var lastRow = requested.Max(tile => tile.Row);
        var firstColumn = requested.Min(tile => tile.Column);
        var lastColumn = requested.Max(tile => tile.Column);
        var rowCount = Math.Min(lastRow + TileRows, variable.Rows) - firstRow;
        var columnCount = Math.Min(lastColumn + TileColumns, variable.Columns) - firstColumn;
        pending.UnionWith(requested);
        var current = generation;
        var reply = await request("inspect", new JsonObject
        {
            ["name"] = variable.Name, ["row"] = firstRow, ["column"] = firstColumn, ["rows"] = rowCount, ["columns"] = columnCount,
        });
        if (current != generation) return;
        pending.ExceptWith(requested);
        if (!reply.Ok)
        {
            failed.UnionWith(requested);
            details.Text = reply.Message;
            return;
        }
        if (reply.Result.Arr("values") is not { } values) return;
        var rows = values.Select(row => (row as JsonArray)?.Select(Json.AsString).Select(value => value ?? "").ToList() ?? []).ToList();
        if (tiles.Count >= 128)
        {
            foreach (var key in tiles.Keys.Where(key => !visibleTiles.Contains(key)).ToList()) tiles.Remove(key);
        }
        foreach (var tile in requested)
        {
            tiles[tile] = rows.Skip(tile.Row - firstRow).Take(TileRows)
                .Select(row => row.Skip(tile.Column - firstColumn).Take(TileColumns).ToList()).ToList();
        }
        LayoutCells();
        CompleteFirstViewport();
    }

    private void CompleteFirstViewport()
    {
        if (displayedViewport || visibleTiles.Count == 0 || !visibleTiles.All(tiles.ContainsKey)) return;
        displayedViewport = true;
        onFirstViewport?.Invoke();
    }

    private string? CellValue(int row, int column)
    {
        var tile = new Tile(row / TileRows * TileRows, column / TileColumns * TileColumns);
        if (!tiles.TryGetValue(tile, out var values) || row - tile.Row >= values.Count) return null;
        var line = values[row - tile.Row];
        return column - tile.Column < line.Count ? line[column - tile.Column] : null;
    }

    private (int Row, int Column)? CellAt(Windows.Foundation.Point point)
    {
        var row = (int)(point.Y / RowHeight);
        var column = (int)Math.Floor((point.X - IndexWidth) / ColumnWidth);
        if (point.X < IndexWidth || row < 0 || row >= RowCount || column < 0 || column >= PageColumns) return null;
        return (row, columnOffset + column);
    }

    private void Select(Windows.Foundation.Point point)
    {
        selected = CellAt(point);
        scroll.Focus(FocusState.Pointer);
        LayoutCells();
    }

    private void Surface_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        selected = CellAt(e.GetPosition(surface));
        LayoutCells();
        EditSelection();
    }

    private void Scroll_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (selected is not { } cell) return;
        var (row, column) = cell;
        switch (e.Key)
        {
            case Windows.System.VirtualKey.Enter:
                EditSelection();
                break;
            case Windows.System.VirtualKey.Up: row--; break;
            case Windows.System.VirtualKey.Down: row++; break;
            case Windows.System.VirtualKey.Left: column--; break;
            case Windows.System.VirtualKey.Right: column++; break;
            default: return;
        }
        e.Handled = true;
        if (row < 0 || row >= variable.Rows || column < 0 || column >= variable.Columns || (row, column) == cell) return;
        selected = (row, column);
        GoToColumn(column);
        Reveal(row, column);
    }

    private async void EditSelection()
    {
        if (!variable.Editable || selected is not { } cell || CellValue(cell.Row, cell.Column) is not { } previous) return;
        var field = new TextBox { Text = previous, FontFamily = mono, MinWidth = 275, IsSpellCheckEnabled = false };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(field, "New cell value");
        var dialog = new ContentDialog
        {
            Title = $"{variable.Name} [{cell.Row + 1}, {cell.Column + 1}]", Content = field,
            PrimaryButtonText = "Update", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot, RequestedTheme = ((FrameworkElement)Content).ActualTheme,
        };
        dialog.Opened += (_, _) =>
        {
            field.Focus(FocusState.Programmatic);
            field.SelectAll();
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var reply = await request("edit", new JsonObject
        {
            ["name"] = variable.Name, ["row"] = cell.Row, ["column"] = cell.Column, ["value"] = field.Text,
        });
        if (reply.Ok) onSnapshot(reply.Result);
        else details.Text = reply.Message;
    }

    private void GoToColumn(int column)
    {
        var offset = column / ColumnsPerPage * ColumnsPerPage;
        if (columnOffset == offset) return;
        columnOffset = offset;
        RebuildColumns();
    }

    private void Reveal(int row, int column)
    {
        var left = IndexWidth + (column - columnOffset) * ColumnWidth;
        var top = row * RowHeight;
        double? x = null, y = null;
        if (left < scroll.HorizontalOffset + IndexWidth) x = Math.Max(0, left - IndexWidth);
        else if (left + ColumnWidth > scroll.HorizontalOffset + scroll.ViewportWidth) x = left + ColumnWidth - scroll.ViewportWidth;
        if (top < scroll.VerticalOffset) y = top;
        else if (top + RowHeight > scroll.VerticalOffset + scroll.ViewportHeight) y = top + RowHeight - scroll.ViewportHeight;
        if (x is not null || y is not null) scroll.ChangeView(x, y, null, true);
        LayoutCells();
        QueueLayout();
    }

    private void GoToCell()
    {
        var parts = cellAddress.Text.Split([',', ' ', ';', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var row) || !int.TryParse(parts[1], out var column)
            || row <= 0 || row > variable.Rows || column <= 0 || column > variable.Columns)
        {
            Microsoft.UI.Xaml.Automation.Peers.FrameworkElementAutomationPeer.FromElement(cellAddress)?
                .RaiseNotificationEvent(Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationKind.Other,
                    Microsoft.UI.Xaml.Automation.Peers.AutomationNotificationProcessing.ImportantMostRecent, "Invalid cell", "cell");
            return;
        }
        selected = (row - 1, column - 1);
        GoToColumn(column - 1);
        Reveal(row - 1, column - 1);
        scroll.Focus(FocusState.Programmatic);
    }
}
