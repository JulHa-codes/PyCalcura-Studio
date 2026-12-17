using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace PyCalcuraStudio;

/// Values of the state dialog.
public sealed record StateEdit(string Name, string Entry, string During, string Exit, bool Parallel, bool History);

/// Editor of the `<chart>` of one `StateMachine` block (MODELING.md M31, section 6; the counterpart of
/// ChartWindowController). Every change is applied to the parent model document as one undoable step; the chart is
/// validated live with `model_validate` in draft mode.
public sealed class ChartWindow : Window, IChartCanvasHost
{
    private static int count;
    private readonly ModelWindow parent;
    public IReadOnlyList<string> BlockPath { get; }
    private readonly Action<ChartWindow> onClose;
    public ChartCanvas Canvas { get; } = new();
    private readonly ScrollViewer scroll = new()
    {
        ZoomMode = ZoomMode.Enabled, MinZoomFactor = 0.25f, MaxZoomFactor = 4, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Enabled,
    };
    private readonly Grid root = new();
    private readonly StackPanel table = new() { Spacing = 2 };
    private readonly TextBlock status = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly DispatcherTimer validationTimer = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private int selectedRow = -1;
    private bool closed;
    /// Errors of the last draft validation (null before the first answer).
    public List<string>? LastValidation { get; private set; }
    public int ValidationCount { get; private set; }
    public string StatusText => status.Text;

    public ChartWindow(ModelWindow parent, IReadOnlyList<string> blockPath, Action<ChartWindow> onClose)
    {
        this.parent = parent;
        BlockPath = blockPath;
        this.onClose = onClose;
        WindowSupport.Prepare(this, "Chart", 1060, 680, 640, 400, cascade: ++count);
        Build();
        Reload();
        validationTimer.Tick += (_, _) =>
        {
            validationTimer.Stop();
            _ = ValidateNow();
        };
        ScheduleValidation();
        Closed += (_, _) =>
        {
            closed = true;
            validationTimer.Stop();
            this.onClose(this);
        };
    }

    /// The chart being edited (from the parent's current document).
    public ChartModel? Chart => parent.BlockAt(BlockPath)?.Chart;

    // MARK: Layout

    private void Build()
    {
        root.Background = Theme.Resource("StudioCanvasBrush");
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 360 });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(330), MinWidth = 260 });
        var left = new Grid();
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var bar = new CommandBar { DefaultLabelPosition = CommandBarDefaultLabelPosition.Right, HorizontalAlignment = HorizontalAlignment.Left, Background = Theme.Transparent };
        void Tool(string label, string glyph, Action action, string tip)
        {
            var button = new AppBarButton { Label = label, Icon = new FontIcon { Glyph = glyph } };
            ToolTipService.SetToolTip(button, tip);
            button.Click += (_, _) => action();
            bar.PrimaryCommands.Add(button);
        }
        Tool("Add State", "", AddStateAction, "Add a state (inside the selected state)");
        Tool("Default", "", SetDefaultAction, "Make the selected state the default of its level");
        Tool("Parallel", "", Canvas.ToggleParallel, "Toggle parallel (AND) decomposition of the selected state");
        Tool("Edit…", "", Canvas.EditSelection, "Edit the selected state or transition label");
        Tool("Delete", "", Canvas.DeleteSelection, "Delete the selection");
        Tool("Validate", "", () => _ = ValidateNow(), "Check the chart (draft validation)");
        Tool("Save Model", "", SaveModel, "Save the model (Ctrl+S)");
        left.Children.Add(bar);
        Canvas.Host = this;
        Canvas.VisibleRect = () =>
        {
            var zoom = Math.Max(scroll.ZoomFactor, 0.01);
            return new Rect(scroll.HorizontalOffset / zoom, scroll.VerticalOffset / zoom, Math.Max(0, scroll.ViewportWidth / zoom),
                            Math.Max(0, scroll.ViewportHeight / zoom));
        };
        scroll.Content = Canvas;
        scroll.SizeChanged += (_, _) => Canvas.UpdateSize();
        scroll.ViewChanged += (_, _) => { if (Canvas.Chart.States.Count == 0) Canvas.Redraw(); };
        Grid.SetRow(scroll, 1);
        left.Children.Add(scroll);
        root.Children.Add(left);
        var splitter = new Splitter();
        Grid.SetColumn(splitter, 1);
        root.Children.Add(splitter);

        var side = new Grid { Padding = new Thickness(8, 10, 8, 8) };
        side.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        side.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        side.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        side.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        side.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        side.Children.Add(new TextBlock { Text = "Data", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });
        var header = DataRowGrid();
        string[] headings = ["Name", "Scope", "Port", "Initial/Value"];
        for (var column = 0; column < headings.Length; column++)
        {
            var heading = new TextBlock { Text = headings[column], FontSize = 11, Foreground = Theme.Resource("StudioMutedBrush"), Margin = new Thickness(4, 0, 0, 2) };
            Grid.SetColumn(heading, column);
            header.Children.Add(heading);
        }
        Grid.SetRow(header, 1);
        side.Children.Add(header);
        AutomationProperties.SetName(table, "Chart data");
        var tableCard = new Border
        {
            Style = (Style)Application.Current.Resources["StudioCardStyle"], Child = new ScrollViewer { Content = table, Padding = new Thickness(2) },
        };
        Grid.SetRow(tableCard, 2);
        side.Children.Add(tableCard);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 4, 0, 10) };
        var add = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 } };
        AutomationProperties.SetName(add, "Add data");
        add.Click += (_, _) => AddData("local");
        var remove = new Button { Content = new FontIcon { Glyph = "", FontSize = 12 } };
        AutomationProperties.SetName(remove, "Remove data");
        remove.Click += (_, _) => RemoveData();
        buttons.Children.Add(add);
        buttons.Children.Add(remove);
        Grid.SetRow(buttons, 3);
        side.Children.Add(buttons);
        var statusScroll = new ScrollViewer { Content = status };
        Grid.SetRow(statusScroll, 4);
        side.Children.Add(statusScroll);
        Grid.SetColumn(side, 2);
        root.Children.Add(side);

        void Accelerator(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) =>
            {
                if (FocusManager.GetFocusedElement(root.XamlRoot) is TextBox && key is VirtualKey.Z or VirtualKey.Y) return;
                args.Handled = true;
                action();
            };
            root.KeyboardAccelerators.Add(accelerator);
        }
        Accelerator(VirtualKey.S, VirtualKeyModifiers.Control, SaveModel);
        Accelerator(VirtualKey.S, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, parent.SaveModelAs);
        Accelerator(VirtualKey.Z, VirtualKeyModifiers.Control, parent.Undo);
        Accelerator(VirtualKey.Y, VirtualKeyModifiers.Control, parent.Redo);
        Accelerator(VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, parent.Redo);
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Content = root;
        root.ActualThemeChanged += (_, _) =>
        {
            Theme.Dark = root.ActualTheme == ElementTheme.Dark;
            Canvas.Redraw();
        };
    }

    private static Grid DataRowGrid()
    {
        var grid = new Grid { ColumnSpacing = 4 };
        foreach (var width in new[] { 1.0, 1.15, 0.5, 1.0 }) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
        return grid;
    }

    /// Re-reads the chart from the parent document (after edits, undo and redo).
    public void Reload()
    {
        if (Chart is not { } chart) return;
        if (chart.AllStates.Any(state => !state.HasLayout)) chart.PrepareLayout();
        Canvas.Chart = chart;
        RebuildTable();
        Title = $"Chart: {string.Join("/", BlockPath.Prepend(parent.Model.Name))}";
    }

    // MARK: Editing

    public void ChartEdit(string actionName, Action<ChartModel> body)
    {
        parent.EditChart(BlockPath, actionName, body);
        Reload();
        ScheduleValidation();
    }

    public void ChartSelectionChanged()
    {
        if (Canvas.Selection.State is { } id && Chart?.State(id) is { } state)
        {
            var kind = state.Children.Count == 0 ? "State" : state.IsParallel ? "Parallel state" : "Composite state";
            SetStatusInfo($"{kind} {id}");
        }
        else if (Canvas.Selection.Transition is { } index && Chart?.Transitions.ElementAtOrDefault(index) is { } transition)
        {
            var from = transition.IsDefault ? "default" : transition.From ?? "";
            SetStatusInfo($"Transition {from} → {transition.To}" + (transition.Label is { } label ? $" {label}" : ""));
        }
    }

    public async void ChartEditTransition(int index)
    {
        if (Chart?.Transitions.ElementAtOrDefault(index) is not { } transition) return;
        var value = await parent.Prompt("Transition Label", "[condition]{condition_action}/transition_action, each part optional.",
                                        transition.Label ?? "");
        if (value is not null) Canvas.SetLabel(index, value);
    }

    /// Smoke runs answer the state dialog through this (null = cancel).
    public static Func<ChartState, StateEdit?>? SmokeStateEdit { get; set; }

    public async void ChartEditState(string id)
    {
        if (Chart?.State(id) is not { } state) return;
        if (SmokeStateEdit is { } answer)
        {
            if (answer(state) is { } edit) ApplyState(id, edit);
            return;
        }
        var name = new TextBox { Text = state.Id, Width = 340, IsSpellCheckEnabled = false };
        TextBox Action(string? text) => new()
        {
            Text = text ?? "", Width = 340, Height = 56, AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, IsSpellCheckEnabled = false,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
        };
        TextBox entry = Action(state.Entry), during = Action(state.During), exit = Action(state.Exit);
        var parallel = new CheckBox { Content = "Parallel (AND) decomposition of the children", IsChecked = state.IsParallel };
        var history = new CheckBox { Content = "History (resume the last active child)", IsChecked = state.HasHistory };
        var grid = new Grid { ColumnSpacing = 10, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        void Row(string label, FrameworkElement field)
        {
            var row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var text = new TextBlock { Text = label, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(text, row);
            grid.Children.Add(text);
            Grid.SetRow(field, row);
            Grid.SetColumn(field, 1);
            grid.Children.Add(field);
            if (label.Length > 0) AutomationProperties.SetName(field, label.TrimEnd(':'));
        }
        Row("Name:", name);
        Row("Entry:", entry);
        Row("During:", during);
        Row("Exit:", exit);
        Row("", parallel);
        Row("", history);
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = "Actions use the chart action language (statements separated by ; or new lines).", TextWrapping = TextWrapping.Wrap,
            Foreground = Theme.Muted.Brush,
        });
        panel.Children.Add(grid);
        var dialog = new ContentDialog
        {
            Title = $"State {state.Id}", Content = panel, PrimaryButtonText = "OK", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) => name.Focus(FocusState.Programmatic);
        if (await WindowSupport.ShowDialog(dialog, root) != ContentDialogResult.Primary) return;
        ApplyState(id, new StateEdit(name.Text, entry.Text, during.Text, exit.Text, parallel.IsChecked == true, history.IsChecked == true));
    }

    /// Applies the values of the state dialog; an invalid or used name is rejected.
    public bool ApplyState(string id, StateEdit result)
    {
        if (Chart is not { } chart) return false;
        var newId = result.Name.Trim();
        if (newId != id && (!ModelDocument.IsIdentifier(newId) || chart.IsUsedName(newId)))
        {
            SetStatusError($"“{newId}” is not a valid, unused state name.");
            WindowSupport.Beep();
            return false;
        }
        ChartEdit(newId == id ? "Edit State" : "Rename State", chart =>
        {
            if (chart.State(id) is not { } state) return;
            static string? Text(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Replace("\r\n", "\n").Replace('\r', '\n');
            state.Entry = Text(result.Entry);
            state.During = Text(result.During);
            state.Exit = Text(result.Exit);
            if (result.Parallel != state.IsParallel) state.Decomposition = result.Parallel ? "parallel" : "exclusive";
            if (result.History != state.HasHistory) state.History = result.History ? "true" : "false";
            if (newId != id) chart.RenameState(id, newId);
        });
        Canvas.Select(new ChartSelection(State: newId));
        return true;
    }

    public void AddStateAction() => Canvas.AddState(Canvas.SelectedState?.Id);

    private void SetDefaultAction()
    {
        if (Canvas.SelectedState is { } state) Canvas.SetDefault(state.Id);
        else WindowSupport.Beep();
    }

    public void SaveModel()
    {
        parent.SaveModel();
        if (!parent.IsEdited) SetStatusInfo("Saved the model.");
    }

    // MARK: Data table

    private void RebuildTable()
    {
        table.Children.Clear();
        var data = Chart?.Data ?? [];
        if (selectedRow >= data.Count) selectedRow = data.Count - 1;
        for (var row = 0; row < data.Count; row++) table.Children.Add(DataRow(row, data[row]));
    }

    private Border DataRow(int row, ChartVariable item)
    {
        var grid = DataRowGrid();
        TextBox Field(string column, string value, string placeholder, bool editable)
        {
            var field = new TextBox
            {
                Text = value, PlaceholderText = placeholder, IsEnabled = editable, FontSize = 12, MinHeight = 28, Padding = new Thickness(6, 3, 6, 3),
                IsSpellCheckEnabled = false,
            };
            void Commit()
            {
                if (Chart?.Data.ElementAtOrDefault(row) is not { } current) return;
                UpdateData(row, column, field.Text.Trim(), current);
            }
            field.LostFocus += (_, _) => Commit();
            field.KeyDown += (_, args) =>
            {
                if (args.Key != VirtualKey.Enter) return;
                args.Handled = true;
                Commit();
            };
            field.GotFocus += (_, _) => SelectRow(row);
            AutomationProperties.SetName(field, $"{column} {item.Name}");
            return field;
        }
        var name = Field("name", item.Name, "", true);
        grid.Children.Add(name);
        var scope = new ComboBox { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 28 };
        foreach (var option in ChartVariable.Scopes) scope.Items.Add(option);
        if (!ChartVariable.Scopes.Contains(item.Scope)) scope.Items.Add(item.Scope);
        scope.SelectedItem = item.Scope;
        scope.SelectionChanged += (_, _) => { if (scope.SelectedItem is string chosen) SetScope(row, chosen); };
        scope.GotFocus += (_, _) => SelectRow(row);
        AutomationProperties.SetName(scope, $"scope {item.Name}");
        Grid.SetColumn(scope, 1);
        grid.Children.Add(scope);
        var portEditable = item.Scope is "input" or "output";
        var port = Field("port", item.Port ?? "", portEditable ? "1" : "—", portEditable);
        Grid.SetColumn(port, 2);
        grid.Children.Add(port);
        var value = Field("value", item.ShownValue, item.Scope == "input" ? "—" : item.Scope == "parameter" ? "required" : "0", item.Scope != "input");
        Grid.SetColumn(value, 3);
        grid.Children.Add(value);
        var border = new Border
        {
            Child = grid, Padding = new Thickness(2), CornerRadius = new CornerRadius(4),
            Background = row == selectedRow ? Theme.Resource("StudioAccentSoftBrush") : Theme.Transparent,
        };
        border.PointerPressed += (_, _) => SelectRow(row);
        return border;
    }

    private void SelectRow(int row)
    {
        selectedRow = row;
        for (var index = 0; index < table.Children.Count; index++)
        {
            if (table.Children[index] is Border border)
            {
                border.Background = index == row ? Theme.Resource("StudioAccentSoftBrush") : Theme.Transparent;
            }
        }
    }

    /// Changes one data cell; names must be unused identifiers.
    public void UpdateData(int row, string column, string value, ChartVariable? current = null)
    {
        if (Chart is not { } chart || (current ?? chart.Data.ElementAtOrDefault(row)) is not { } item) return;
        switch (column)
        {
            case "name":
                if (value == item.Name) return;
                if (!ModelDocument.IsIdentifier(value) || chart.IsUsedName(value))
                {
                    SetStatusError($"“{value}” is not a valid, unused data name.");
                    WindowSupport.Beep();
                    RebuildTable();
                    return;
                }
                ChartEdit("Rename Data", chart => { if (chart.Data.ElementAtOrDefault(row) is { } data) data.Name = value; });
                break;
            case "port":
                if (value == (item.Port ?? "")) return;
                ChartEdit("Change Data Port", chart => { if (chart.Data.ElementAtOrDefault(row) is { } data) data.Port = value.Length == 0 ? null : value; });
                break;
            default:
                if (value == item.ShownValue) return;
                ChartEdit("Change Data Value", chart =>
                {
                    if (chart.Data.ElementAtOrDefault(row) is not { } data) return;
                    if (data.Scope == "parameter") data.Value = value.Length == 0 ? null : value;
                    else data.Initial = value.Length == 0 ? null : value;
                });
                break;
        }
    }

    /// Changes the scope of a data item: ports are numbered for inputs and outputs, `initial` and `value` move.
    public void SetScope(int row, string scope)
    {
        if (Chart?.Data.ElementAtOrDefault(row) is not { } item || item.Scope == scope) return;
        ChartEdit("Change Data Scope", chart =>
        {
            if (chart.Data.ElementAtOrDefault(row) is not { } data) return;
            var old = data.Scope;
            data.Scope = scope;
            data.Port = scope is "input" or "output" ? chart.NextPort(scope) : null;
            if (scope == "parameter")
            {
                data.Value ??= data.Initial ?? "0";
                data.Initial = null;
            }
            else if (old == "parameter")
            {
                data.Initial = scope == "input" ? null : data.Value;
                data.Value = null;
            }
            if (scope == "input") data.Initial = null;
        });
    }

    /// Adds a data item (`data1`, …) of the given scope.
    public string? AddData(string scope, string? name = null)
    {
        if (Chart is not { } chart) return null;
        var newName = name ?? chart.UniqueName("data");
        if (!ModelDocument.IsIdentifier(newName) || chart.IsUsedName(newName))
        {
            WindowSupport.Beep();
            return null;
        }
        ChartEdit("Add Data", chart =>
        {
            var port = scope is "input" or "output" ? chart.NextPort(scope) : null;
            chart.Data.Add(new ChartVariable(newName, scope, port, scope is "local" or "output" ? "0" : null, scope == "parameter" ? "0" : null));
        });
        SelectRow((Chart?.Data.Count ?? 1) - 1);
        return newName;
    }

    private void RemoveData()
    {
        var row = selectedRow;
        if (Chart?.Data.ElementAtOrDefault(row) is null)
        {
            WindowSupport.Beep();
            return;
        }
        ChartEdit("Remove Data", chart =>
        {
            var removed = chart.Data[row];
            chart.Data.RemoveAt(row);
            // Keep the remaining ports of that scope numbered without gaps.
            if (removed.Scope is "input" or "output")
            {
                var sameScope = chart.Data.Where(data => data.Scope == removed.Scope).OrderBy(data => int.TryParse(data.Port, out var port) ? port : 0).ToList();
                for (var index = 0; index < sameScope.Count; index++) sameScope[index].Port = (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        });
    }

    // MARK: Validation

    private void ScheduleValidation()
    {
        validationTimer.Stop();
        validationTimer.Start();
    }

    /// Draft validation of the whole model; errors are shown in the side panel.
    public async Task<List<string>> ValidateNow()
    {
        var (errors, failure) = await parent.ValidateDraft();
        ValidationCount += 1;
        if (closed) return errors ?? [failure ?? ""];
        if (errors is null)
        {
            LastValidation = [failure ?? ""];
            SetStatusError(failure ?? "");
            return LastValidation;
        }
        LastValidation = errors;
        if (errors.Count == 0) SetStatusInfo("Draft check: no errors.");
        else SetStatusError(string.Join("\n", errors));
        return errors;
    }

    private void SetStatusInfo(string text)
    {
        status.Text = text;
        status.Foreground = Theme.Muted.Brush;
    }

    private void SetStatusError(string text)
    {
        status.Text = text;
        status.Foreground = Theme.Danger.Brush;
    }
}
