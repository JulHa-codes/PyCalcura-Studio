using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace PyCalcuraStudio;

// Optimizer Studio panes (OptimizerPanes.swift): shared building blocks, Data, Model and Run. The Parameters pane is
// in OptimizerParametersPane.cs, the Validation pane in OptimizerValidationPane.cs.

/// What every pane shows; the window passes a fresh state after each change.
public sealed record OptimizerPaneState(OptimizerSpec Spec, OptimizerLibrary Library, OptimizerCheck? Check,
                                        IReadOnlyList<WorkspaceVariable> Variables, StudioSessionState Session);

/// An undoable change of the spec: action name, coalescing key, change.
public delegate void OptimizerEdit(string action, string? coalescing, Action<OptimizerSpec> change);

/// Base class of the step panes.
public abstract class OptimizerPane : Grid
{
    public OptimizerEdit? OnEdit { get; set; }
    public OptimizerDiagnosticsView DiagnosticsView { get; } = new();

    public abstract void Update(OptimizerPaneState state);

    /// Puts the scrolling content above the diagnostics. The diagnostics sit below the content, so a message that
    /// appears or disappears never moves the buttons and fields the user is working with.
    protected void Mount(FrameworkElement scroll)
    {
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        SetRow(scroll, 0);
        SetRow(DiagnosticsView, 1);
        DiagnosticsView.Margin = new Thickness(0, 8, 0, 0);
        Children.Add(scroll);
        Children.Add(DiagnosticsView);
    }

    protected void Edit(string action, string? coalescing, Action<OptimizerSpec> change) => OnEdit?.Invoke(action, coalescing, change);

    protected void Edit(string action, Action<OptimizerSpec> change) => OnEdit?.Invoke(action, null, change);

    /// Shows a value in a field unless the user is editing it.
    protected static void ShowText(TextBox field, string text)
    {
        if (field.FocusState != FocusState.Unfocused || field.Text == text) return;
        field.Text = text;
        field.Foreground = Theme.Text.Brush;
    }

    /// Calls `commit` with the field text when editing ends (focus leaves, or Enter).
    protected static void OnCommit(TextBox field, Action<string> commit)
    {
        field.LostFocus += (_, _) => commit(field.Text);
        field.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            commit(field.Text);
            args.Handled = true;
        };
    }

    /// Text with runs of different fonts and colours (attributed strings on macOS).
    protected static void SetRuns(TextBlock block, IEnumerable<(string Text, Brush Color, bool Bold, bool Mono)> runs)
    {
        block.Inlines.Clear();
        foreach (var (text, color, bold, mono) in runs)
        {
            var run = new Run { Text = text, Foreground = color, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
            if (mono) run.FontFamily = StudioUI.Mono;
            block.Inlines.Add(run);
        }
    }

    /// A ComboBox with string items.
    public static ComboBox Popup(IEnumerable<string> titles, string? name = null)
    {
        var popup = new ComboBox { FontSize = 12, MinWidth = 160, VerticalAlignment = VerticalAlignment.Center };
        foreach (var title in titles) popup.Items.Add(title);
        if (name is not null) AutomationProperties.SetName(popup, name);
        return popup;
    }

    /// Number text of a parameter or bound (empty for null).
    public static string NumberText(double? value) => value is { } number ? StudioFormatting.Number(number, 10) : "";
}

// MARK: - Diagnostics

/// List of diagnostics with an icon per message; hidden when empty.
public sealed class OptimizerDiagnosticsView : Grid
{
    private readonly Border frame = new() { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1) };
    private readonly StackPanel stack = new() { Spacing = 4, Padding = new Thickness(10, 8, 10, 8) };
    public IReadOnlyList<OptimizerDiagnostic> Messages { get; private set; } = [];

    public OptimizerDiagnosticsView()
    {
        frame.Child = stack;
        Children.Add(frame);
        Visibility = Visibility.Collapsed;
        ActualThemeChanged += (_, _) => Render();
    }

    public void Show(IReadOnlyList<OptimizerDiagnostic> diagnostics)
    {
        if (diagnostics.SequenceEqual(Messages)) return;
        Messages = [.. diagnostics];
        Render();
    }

    private void Render()
    {
        stack.Children.Clear();
        Visibility = StudioUI.Visible(Messages.Count > 0);
        var errors = Messages.Any(item => item.Severity == OptimizerDiagnostic.Level.Error);
        var tint = errors ? Theme.Danger : Theme.Amber;
        frame.Background = new SolidColorBrush(Theme.WithAlpha(tint.Color, 0.09));
        frame.BorderBrush = new SolidColorBrush(Theme.WithAlpha(tint.Color, 0.25));
        foreach (var diagnostic in Messages.Take(8))
        {
            var error = diagnostic.Severity == OptimizerDiagnostic.Level.Error;
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var icon = StudioUI.Icon(error ? StudioGlyphs.Error : StudioGlyphs.Warning, error ? Theme.Danger : Theme.Amber, 11);
            icon.VerticalAlignment = VerticalAlignment.Top;
            icon.Margin = new Thickness(0, 2, 0, 0);
            row.Children.Add(icon);
            var text = new TextBlock { Text = diagnostic.Message, FontSize = 11.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
            if (diagnostic.Path.Length > 0) ToolTipService.SetToolTip(text, diagnostic.Path);
            SetColumn(text, 1);
            row.Children.Add(text);
            stack.Children.Add(row);
        }
        if (Messages.Count > 8) stack.Children.Add(StudioUI.Note($"… and {Messages.Count - 8} more"));
        AutomationProperties.SetName(this, string.Join(". ", Messages.Select(item => item.Message)));
    }
}

// MARK: - Editable grid

/// Small editable table (text, number, check box and choice cells); commits a cell when editing ends.
public sealed class OptimizerGrid : Grid
{
    public enum Kind { Text, Number, Check, Choice }

    public sealed record Column(string Id, string Title, double Width, Kind Kind, string? Placeholder = null, string? Tip = null,
                                IReadOnlyList<string>? Choices = null);

    public IReadOnlyList<Column> Columns { get; }
    public IReadOnlyList<IReadOnlyList<string>> Rows => rows;
    /// Checks an entry (row, column id, text); a message marks the cell red and keeps the entry uncommitted.
    public Func<int, string, string, string?>? Validate { get; set; }
    /// A valid entry (row, column id, text); check boxes send "1"/"0".
    public Action<int, string, string>? OnCommitCell { get; set; }
    public Action<int?>? OnSelectionChange { get; set; }
    /// Optional text colour of a cell.
    public Func<int, string, Theme.Pair?>? CellTint { get; set; }
    public int MinRows { get; set; } = 3;
    public int MaxRows { get; set; } = 8;
    private List<string[]> rows = [];
    /// Invalid entries by "row|column": (text, reason).
    private readonly Dictionary<string, (string Text, string Reason)> pending = [];
    private List<IReadOnlyList<string>>? deferredRows;
    private readonly StackPanel body = new();
    private readonly ScrollViewer scroll;
    private readonly List<Grid> rowViews = [];
    private int? selected;
    private TextBox? editing;
    private readonly string accessibilityName;
    private const double RowHeight = 30;

    public OptimizerGrid(IReadOnlyList<Column> columns, string accessibilityName)
    {
        Columns = columns;
        this.accessibilityName = accessibilityName;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = Layout();
        header.Padding = new Thickness(8, 5, 8, 4);
        for (var index = 0; index < columns.Count; index++)
        {
            var label = StudioUI.Label(columns[index].Title, 11, FontWeights.SemiBold, StudioUI.Muted);
            if (columns[index].Kind == Kind.Number) label.HorizontalAlignment = HorizontalAlignment.Right;
            if (columns[index].Tip is { } tip) ToolTipService.SetToolTip(label, tip);
            SetColumn(label, index);
            header.Children.Add(label);
        }
        scroll = new ScrollViewer
        {
            Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var line = StudioUI.Line();
        SetRow(line, 1);
        SetRow(scroll, 2);
        layout.Children.Add(header);
        layout.Children.Add(line);
        layout.Children.Add(scroll);
        var frame = new Border
        {
            Background = Theme.Resource("StudioFieldBrush"), BorderBrush = Theme.Resource("StudioCardBorderBrush"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Child = layout,
        };
        SetRowSpan(frame, 2);
        Children.Add(frame);
        AutomationProperties.SetName(this, accessibilityName);
        UpdateHeight();
    }

    private Grid Layout()
    {
        var grid = new Grid { ColumnSpacing = 6 };
        foreach (var column in Columns)
        {
            grid.ColumnDefinitions.Add(column.Kind == Kind.Text
                ? new ColumnDefinition { Width = new GridLength(column.Width, GridUnitType.Star), MinWidth = 80 }
                : new ColumnDefinition { Width = new GridLength(column.Width) });
        }
        return grid;
    }

    public int? SelectedRow => selected;

    public void Select(int row)
    {
        if (row < 0 || row >= rows.Count) return;
        SetSelected(row);
    }

    private void SetSelected(int? row)
    {
        if (selected == row) return;
        selected = row;
        for (var index = 0; index < rowViews.Count; index++)
        {
            rowViews[index].Background = index == row ? Theme.AccentSoft.Brush : Theme.Transparent;
        }
        OnSelectionChange?.Invoke(row);
    }

    /// Starts editing a text cell (e.g. the name of a new row).
    public void EditCell(int row, string id)
    {
        var column = Columns.ToList().FindIndex(item => item.Id == id);
        if (column < 0 || row < 0 || row >= rowViews.Count) return;
        Select(row);
        if (rowViews[row].Children.OfType<FrameworkElement>().FirstOrDefault(child => GetColumn(child) == column) is TextBox field)
        {
            field.Focus(FocusState.Programmatic);
            field.SelectAll();
            field.StartBringIntoView();
        }
    }

    /// New rows; applied after the current cell edit ends.
    public void SetRows(IEnumerable<IReadOnlyList<string>> newRows)
    {
        var list = newRows.ToList();
        if (editing is not null)
        {
            deferredRows = list;
            return;
        }
        if (list.Count == rows.Count && list.Zip(rows).All(pair => pair.First.SequenceEqual(pair.Second))) return;
        if (list.Count != rows.Count) pending.Clear();
        rows = [.. list.Select(row => row.ToArray())];
        Rebuild();
        if (selected is { } row && row >= rows.Count) SetSelected(null);
        else if (selected is { } current) rowViews[current].Background = Theme.AccentSoft.Brush;
        UpdateHeight();
    }

    /// Whether a cell has an invalid entry.
    public bool HasInvalidEntries => pending.Count > 0;

    private void UpdateHeight()
    {
        var visible = Math.Min(Math.Max(rows.Count, MinRows), MaxRows);
        Height = visible * RowHeight + 30;
    }

    private void Rebuild()
    {
        body.Children.Clear();
        rowViews.Clear();
        for (var row = 0; row < rows.Count; row++)
        {
            var view = Layout();
            view.Padding = new Thickness(8, 0, 8, 0);
            view.Height = RowHeight;
            view.Background = Theme.Transparent;
            var index = row;
            view.PointerPressed += (_, _) => SetSelected(index);
            for (var column = 0; column < Columns.Count; column++)
            {
                var cell = Cell(row, column);
                SetColumn(cell, column);
                view.Children.Add(cell);
            }
            rowViews.Add(view);
            body.Children.Add(view);
        }
    }

    private FrameworkElement Cell(int row, int index)
    {
        var column = Columns[index];
        var text = index < rows[row].Length ? rows[row][index] : "";
        var name = $"{column.Title}, row {row + 1}";
        switch (column.Kind)
        {
            case Kind.Check:
            {
                var box = new CheckBox { IsChecked = text == "1", MinWidth = 0, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
                AutomationProperties.SetName(box, name);
                if (column.Tip is { } tip) ToolTipService.SetToolTip(box, tip);
                box.Click += (_, _) =>
                {
                    SetSelected(row);
                    Commit(row, column.Id, box.IsChecked == true ? "1" : "0", null);
                };
                return box;
            }
            case Kind.Choice:
            {
                var choices = column.Choices ?? [];
                var popup = new ComboBox
                {
                    FontFamily = StudioUI.Mono, FontSize = 11.5, MinWidth = 0, Padding = new Thickness(6, 2, 0, 2),
                    VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch,
                };
                foreach (var choice in choices) popup.Items.Add(choice);
                popup.SelectedIndex = choices.ToList().IndexOf(text);
                AutomationProperties.SetName(popup, name);
                popup.SelectionChanged += (_, _) =>
                {
                    if (popup.SelectedItem is not string title) return;
                    SetSelected(row);
                    Commit(row, column.Id, title, null);
                };
                return popup;
            }
            default:
            {
                var field = new TextBox
                {
                    Text = text, FontFamily = StudioUI.Mono, FontSize = 12, MinWidth = 0, MinHeight = 0, Padding = new Thickness(6, 3, 6, 3),
                    PlaceholderText = column.Placeholder ?? "", IsSpellCheckEnabled = false, VerticalAlignment = VerticalAlignment.Center,
                    BorderThickness = new Thickness(0), Background = Theme.Transparent,
                    TextAlignment = column.Kind == Kind.Number ? TextAlignment.Right : TextAlignment.Left,
                };
                AutomationProperties.SetName(field, name);
                ToolTipService.SetToolTip(field, column.Tip);
                if (pending.TryGetValue($"{row}|{column.Id}", out var entry))
                {
                    field.Text = entry.Text;
                    field.Foreground = Theme.Danger.Brush;
                    ToolTipService.SetToolTip(field, entry.Reason);
                }
                else if (CellTint?.Invoke(row, column.Id) is { } tint)
                {
                    field.Foreground = tint.Brush;
                }
                field.GotFocus += (_, _) =>
                {
                    editing = field;
                    SetSelected(row);
                };
                field.TextChanged += (_, _) =>
                {
                    if (editing != field) return;
                    field.Foreground = Validate?.Invoke(row, column.Id, field.Text) is null ? Theme.Text.Brush : Theme.Danger.Brush;
                };
                field.KeyDown += (_, args) =>
                {
                    if (args.Key != VirtualKey.Enter) return;
                    Commit(row, column.Id, field.Text, field);
                    args.Handled = true;
                };
                field.LostFocus += (_, _) =>
                {
                    if (editing == field) editing = null;
                    if (row < rows.Count) Commit(row, column.Id, field.Text, field);
                    if (deferredRows is { } deferred && editing is null)
                    {
                        deferredRows = null;
                        DispatcherQueue.TryEnqueue(() => SetRows(deferred));
                    }
                };
                return field;
            }
        }
    }

    private void Commit(int row, string id, string text, TextBox? field)
    {
        var key = $"{row}|{id}";
        if (Validate?.Invoke(row, id, text) is { } reason)
        {
            pending[key] = (text, reason);
            if (field is not null)
            {
                field.Foreground = Theme.Danger.Brush;
                ToolTipService.SetToolTip(field, reason);
            }
            return;
        }
        pending.Remove(key);
        if (field is not null)
        {
            field.Foreground = CellTint?.Invoke(row, id) is { } tint ? tint.Brush : Theme.Text.Brush;
            ToolTipService.SetToolTip(field, Columns.First(column => column.Id == id).Tip);
        }
        var index = Columns.ToList().FindIndex(column => column.Id == id);
        if (row >= rows.Count || index < 0 || index >= rows[row].Length || rows[row][index] == text) return;
        rows[row][index] = text;
        OnCommitCell?.Invoke(row, id, text);
    }

    public override string ToString() => accessibilityName;
}

// MARK: - Data

public sealed class OptimizerDataPane : OptimizerPane
{
    public WorkspaceVariablePicker Inputs { get; } = new(WorkspaceVariablePicker.PickMode.Multiple);
    public WorkspaceVariablePicker Outputs { get; } = new(WorkspaceVariablePicker.PickMode.Multiple);
    public WorkspaceVariablePicker Weights { get; } = new(WorkspaceVariablePicker.PickMode.Single);
    private readonly TextBlock inputsTitle = StudioUI.Label("Inputs x", 12, FontWeights.SemiBold);
    private readonly TextBlock inputsNote = StudioUI.Note("");
    private readonly StackPanel outputsBox;
    private readonly Button clearWeights;
    private readonly TextBlock weightsLabel = StudioUI.Label("", 11.5, foreground: StudioUI.Muted);
    private readonly ComboBox source = Popup(["Store with scripts", "Read from workspace at run time"], "Data source");
    private readonly ComboBox split = Popup(["No validation split", "Random rows", "Last rows (tail)"], "Validation split");
    private readonly TextBox fraction = StudioUI.Field("0.2", 70);
    private readonly TextBox seed = StudioUI.Field("0", 70);
    private readonly TextBlock shapes = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly Border weightsCard;
    private readonly Grid optionsGrid;
    private static readonly string[] SplitMethods = ["none", "random", "tail"];
    private OptimizerSpec spec = new();
    private bool updating;

    public OptimizerDataPane()
    {
        var outputsTitle = StudioUI.Label("Outputs y (measured)", 12, FontWeights.SemiBold);
        var outputsNote = StudioUI.Note("One or more arrays with one value per observation.");
        Inputs.Height = 170;
        Outputs.Height = 170;
        Weights.Height = 120;
        outputsBox = StudioUI.Column([outputsTitle, outputsNote, Outputs], 4);
        var inputsBox = StudioUI.Column([inputsTitle, inputsNote, Inputs], 4);
        var pickers = new Grid { ColumnSpacing = 14 };
        pickers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pickers.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pickers.Children.Add(inputsBox);
        SetColumn(outputsBox, 1);
        pickers.Children.Add(outputsBox);
        clearWeights = StudioUI.SmallButton("No Weights", () => Edit("Remove Weights", next => next.Weights = null));
        var weightsNote = StudioUI.Note("Optional: one weight per observation (for example 1/σ²).");
        var weightsSection = StudioUI.Column([StudioUI.Split([weightsLabel], [clearWeights]), weightsNote, Weights], 4);

        Inputs.OnChange = names => Edit("Change Inputs", next =>
        {
            next.Inputs = names;
            next.Outputs.RemoveAll(names.Contains);
        });
        Outputs.OnChange = names => Edit("Change Outputs", next =>
        {
            next.Outputs = names;
            next.Inputs.RemoveAll(names.Contains);
        });
        Weights.OnChange = names => Edit("Change Weights", next => next.Weights = names.Count > 0 ? JsonValue.Create(names[0]) : null);
        ToolTipService.SetToolTip(source, "Store with scripts saves the selected variables next to the scripts, so they run anywhere. "
                                          + "Read from workspace uses the session variables at run time.");
        source.SelectionChanged += (_, _) =>
        {
            if (updating || source.SelectedIndex < 0) return;
            var value = source.SelectedIndex == 1 ? "workspace" : "file";
            Edit("Change Data Source", next => next.Source = value);
        };
        ToolTipService.SetToolTip(split, "Validation rows are excluded from the fit and reported separately.");
        split.SelectionChanged += (_, _) =>
        {
            if (updating || split.SelectedIndex < 0) return;
            var method = SplitMethods[split.SelectedIndex];
            Edit("Change Validation Split", next => next.SplitMethod = method);
        };
        ToolTipService.SetToolTip(fraction, "Share of the observations used for validation (0 … 0.9)");
        AutomationProperties.SetName(fraction, "Validation share");
        AutomationProperties.SetName(seed, "Split seed");
        OnCommit(fraction, text =>
        {
            if (StudioFormatting.ParseNumber(text) is { } value && value >= 0 && value < 0.95)
            {
                fraction.Foreground = Theme.Text.Brush;
                Edit("Change Validation Share", next => next.SplitValidation = value);
            }
            else
            {
                fraction.Foreground = Theme.Danger.Brush;
                ToolTipService.SetToolTip(fraction, "Enter a share between 0 and 0.9");
            }
        });
        OnCommit(seed, text =>
        {
            if (int.TryParse(text.Trim(), out var value) && value >= 0)
            {
                seed.Foreground = Theme.Text.Brush;
                Edit("Change Split Seed", next => next.SplitSeed = value);
            }
            else
            {
                seed.Foreground = Theme.Danger.Brush;
            }
        });
        var splitRow = StudioUI.Row([StudioUI.Label("Validation share", 11.5, foreground: StudioUI.Muted), fraction,
                                     StudioUI.Label("Seed", 11.5, foreground: StudioUI.Muted), seed]);

        var (scroll, stack) = StudioUI.ScrollingColumn();
        stack.Children.Add(StudioUI.Section("Variables", StudioGlyphs.Table, pickers));
        weightsCard = StudioUI.Section("Weights", StudioGlyphs.Weight, weightsSection);
        stack.Children.Add(weightsCard);
        optionsGrid = StudioUI.Form([("Data source", source), ("Validation", split), ("", splitRow)]);
        stack.Children.Add(StudioUI.Section("Options", StudioGlyphs.Settings, optionsGrid));
        stack.Children.Add(StudioUI.Section("Shapes", StudioGlyphs.Grid, shapes));
        Mount(scroll);
    }

    public override void Update(OptimizerPaneState state)
    {
        updating = true;
        spec = state.Spec;
        var fit = spec.IsFit;
        foreach (var picker in new[] { Inputs, Outputs, Weights }) picker.Update(state.Variables);
        if (!Inputs.Selection.SequenceEqual(spec.Inputs)) Inputs.SetSelection(spec.Inputs);
        if (!Outputs.Selection.SequenceEqual(spec.Outputs)) Outputs.SetSelection(spec.Outputs);
        List<string> weightNames = spec.WeightsName is { } weightName ? [weightName] : [];
        if (!Weights.Selection.SequenceEqual(weightNames)) Weights.SetSelection(weightNames);
        inputsTitle.Text = fit ? "Inputs x" : "Data constants";
        inputsNote.Text = fit ? "Arrays with one row per observation (1-D or 2-D)." : "Optional: arrays the objective can use by name.";
        outputsBox.Visibility = StudioUI.Visible(fit);
        weightsCard.Visibility = StudioUI.Visible(fit);
        weightsLabel.Text = spec.Weights switch
        {
            null => "Equal weights",
            JsonValue value when Json.AsString(value) is { } name => $"Weights: {name}",
            JsonValue value when StudioFormatting.Double(value) is { } number => $"Constant weight {StudioFormatting.Number(number)}",
            _ => "Weights per output (from the script)",
        };
        clearWeights.IsEnabled = spec.Weights is not null;
        source.SelectedIndex = spec.Source == "workspace" ? 1 : 0;
        split.SelectedIndex = Math.Max(0, Array.IndexOf(SplitMethods, spec.SplitMethod));
        split.IsEnabled = fit;
        StudioUI.SetRowVisible(optionsGrid, 2, fit && spec.SplitMethod != "none");
        ShowText(fraction, StudioFormatting.Number(spec.SplitValidation, 6));
        ShowText(seed, spec.SplitSeed.ToString(System.Globalization.CultureInfo.InvariantCulture));
        ShowShapes(state);
        DiagnosticsView.Show(state.Check?.DiagnosticsFor("data", spec.Mode) ?? []);
        updating = false;
    }

    private void ShowShapes(OptimizerPaneState state)
    {
        var names = spec.DataNames.Concat(spec.IsFit ? spec.Outputs : []).Concat(spec.WeightsName is { } weight ? [weight] : []).ToList();
        var runs = new List<(string, Brush, bool, bool)>();
        var muted = Theme.Muted.Brush;
        var text = Theme.Text.Brush;
        if (names.Count == 0)
        {
            runs.Add((spec.IsFit ? "Choose inputs and outputs above." : "No data constants (optional in minimize mode).", muted, false, false));
            SetRuns(shapes, runs);
            return;
        }
        var known = state.Check?.Shapes ?? [];
        var rowCounts = new HashSet<int>();
        for (var index = 0; index < names.Count; index++)
        {
            var name = names[index];
            if (index > 0) runs.Add(("\n", text, false, true));
            var role = spec.Inputs.Contains(name) ? (spec.IsFit ? "input " : "data  ")
                : spec.Outputs.Contains(name) ? (spec.IsFit ? "output" : "data  ") : "weight";
            runs.Add(($"{role}  ", muted, false, true));
            runs.Add((name.PadRight(Math.Max(name.Length, 12)), text, true, true));
            var variable = state.Variables.FirstOrDefault(item => item.Name == name);
            IReadOnlyList<int>? shape = known.TryGetValue(name, out var checkedShape) ? checkedShape : variable?.Shape;
            if (shape is not null)
            {
                if (shape.Count > 0) rowCounts.Add(shape[0]);
                runs.Add(("  " + StudioFormatting.Shape(shape), text, false, true));
            }
            else
            {
                runs.Add(("  not in the workspace", Theme.Danger.Brush, false, true));
            }
        }
        if (spec.IsFit && rowCounts.Count == 1)
        {
            var count = rowCounts.First();
            var summary = $"\n\n{count} observations";
            if (spec.SplitMethod != "none")
            {
                var validation = (int)Math.Round(count * spec.SplitValidation, MidpointRounding.AwayFromZero);
                summary += $" · {count - validation} for fitting, {validation} for validation";
            }
            runs.Add((summary, Theme.Accent.Brush, true, false));
        }
        else if (spec.IsFit && rowCounts.Count > 1)
        {
            runs.Add(("\n\nThe variables have different numbers of rows.", Theme.Danger.Brush, false, false));
        }
        SetRuns(shapes, runs);
    }
}

// MARK: - Model

public sealed class OptimizerModelPane : OptimizerPane
{
    /// "Evaluate at start values": the window runs a check now.
    public Action? OnEvaluate { get; set; }
    public StudioSegmented Form { get; } = new("Expression", "Code");
    public TextBox Expression { get; } = new()
    {
        FontFamily = StudioUI.Mono, FontSize = 14, TextWrapping = TextWrapping.Wrap, AcceptsReturn = false, MinHeight = 46,
        IsSpellCheckEnabled = false,
    };
    public EditorTab Code { get; } = new(null, "model", "");
    private readonly TextBlock sectionTitle = StudioUI.Label("", 13, FontWeights.SemiBold);
    private readonly TextBlock sectionNote = StudioUI.Note("");
    private readonly TextBlock tokens = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Button addParameters;
    private readonly Button addInputs;
    private readonly StackPanel expressionBox;
    private readonly StackPanel codeBox;
    private readonly Button evaluate;
    private readonly TextBlock preview = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock functions = StudioUI.Note("");
    private OptimizerSpec spec = new();
    private List<string> parameterCandidates = [];
    private List<string> inputCandidates = [];
    private bool updatingCode;

    public OptimizerModelPane()
    {
        Form.OnChange = _ => FormChanged();
        AutomationProperties.SetName(Form, "Function form");
        AutomationProperties.SetName(Expression, "Model expression");
        Expression.TextChanged += (_, _) =>
        {
            var text = Expression.Text;
            if (text == spec.Function.Expression) return;
            Edit("Edit Expression", "expression", next => next.Function.Expression = text);
        };
        addParameters = StudioUI.Button("Add as Parameters", StudioGlyphs.Add, AddUnknownParameters);
        addInputs = StudioUI.Button("Use as Inputs", null, AddUnknownInputs);
        var template = StudioUI.Button("Insert Template", null,
                                       () => Edit("Insert Template", next => next.Function.Code = next.CodeTemplate(next.Function.Expression)),
                                       tip: "Replaces the code with a function of the current inputs and parameters");
        evaluate = StudioUI.Button("Evaluate at Start Values", StudioGlyphs.Function, () => OnEvaluate?.Invoke());
        expressionBox = StudioUI.Column([Expression, tokens, StudioUI.Row([addParameters, addInputs])], 8);
        Code.AllowsBreakpointChanges = false;
        AutomationProperties.SetName(Code.Control, "Model code");
        Code.Control.Loaded += (_, _) =>
        {
            Code.Control.Editor.Modified += (_, args) =>
            {
                // Insert (0x1) or delete (0x2) of text by the user.
                if (updatingCode || (args.ModificationType & 0x3) == 0) return;
                var text = Code.Text;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (text == spec.Function.Code) return;
                    Edit("Edit Code", "code", next => next.Function.Code = text);
                });
            };
        };
        var codeFrame = new Border
        {
            Child = Code.Control, Height = 260, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
            BorderBrush = Theme.Resource("StudioCardBorderBrush"), Padding = new Thickness(1),
        };
        codeBox = StudioUI.Column([codeFrame, StudioUI.Row([template])], 8);

        var header = StudioUI.Split([sectionTitle], [Form]);
        var body = StudioUI.Column([header, sectionNote, expressionBox, codeBox], 10);
        var previewBody = StudioUI.Row([evaluate, preview], 12);
        var (scroll, stack) = StudioUI.ScrollingColumn();
        stack.Children.Add(StudioUI.Section("Function", StudioGlyphs.Function, body));
        stack.Children.Add(StudioUI.Section("Start values", StudioGlyphs.Target, previewBody));
        stack.Children.Add(StudioUI.Section("Available math", StudioGlyphs.Sum, functions));
        Mount(scroll);
    }

    public override void Update(OptimizerPaneState state)
    {
        spec = state.Spec;
        var function = spec.Function;
        var fit = spec.IsFit;
        sectionTitle.Text = fit ? "Model  y = f(x, p)" : "Objective  f(p)";
        sectionNote.Text = fit
            ? "One Python expression of the inputs, the parameters and math functions, for example a*exp(-k*t) + c. "
              + "Several outputs: a tuple (f1, f2)."
            : "One expression of the parameters (and data constants) whose value is minimized, for example "
              + "(a - 1)**2 + 100*(b - a**2)**2.";
        Expression.PlaceholderText = fit ? "a*exp(-k*t) + c" : "(a - 1)**2 + 100*(b - a**2)**2";
        AutomationProperties.SetName(Expression, fit ? "Model expression" : "Objective expression");
        Form.Selected = function.Form == "code" ? 1 : 0;
        expressionBox.Visibility = StudioUI.Visible(function.Form != "code");
        codeBox.Visibility = StudioUI.Visible(function.Form == "code");
        if (Expression.Text != function.Expression) Expression.Text = function.Expression;
        if (Code.Text != function.Code)
        {
            updatingCode = true;
            Code.Text = function.Code;
            updatingCode = false;
        }
        UpdateTokens(state);
        evaluate.IsEnabled = state.Session.Ready && !state.Session.Busy;
        ShowPreview(state);
        var names = state.Library.Functions.Count == 0
            ? ["exp", "log", "sqrt", "sin", "cos", "tanh", "abs", "where", "maximum", "minimum", "pi"]
            : state.Library.Functions;
        functions.Text = string.Join("  ", names) + "\n\nNumPy is available as np. The code form defines def "
                         + $"{spec.FunctionKey}({string.Join(", ", (fit ? spec.Inputs : []).Concat(spec.ParameterNames))}) and returns "
                         + (fit ? "an array of shape (N,) or (N, outputs)." : "a number.");
        DiagnosticsView.Show(state.Check?.DiagnosticsFor("model", spec.Mode) ?? []);
    }

    /// Detected names: from the check when it describes the current text, otherwise a local scan.
    private void UpdateTokens(OptimizerPaneState state)
    {
        var function = spec.Function;
        List<string> inputs = [], parameters = [], used = [], unknown = [];
        if (state.Check is { } check && check.Checked.Function.SameAs(function)
            && check.Checked.ParameterNames.SequenceEqual(spec.ParameterNames) && check.Checked.DataNames.SequenceEqual(spec.DataNames))
        {
            inputs = check.Inputs;
            parameters = check.Parameters;
            used = check.Functions;
            unknown = check.Unknown;
        }
        else if (function.Form == "expression")
        {
            var known = new HashSet<string>(state.Library.Functions.Concat(["np", "numpy"]));
            foreach (var name in Identifiers(function.Expression))
            {
                if (spec.ParameterNames.Contains(name)) parameters.Add(name);
                else if (spec.DataNames.Contains(name)) inputs.Add(name);
                else if (known.Contains(name)) used.Add(name);
                else unknown.Add(name);
            }
        }
        var runs = new List<(string, Brush, bool, bool)>();
        void Group(string title, List<string> names, Brush color)
        {
            if (names.Count == 0) return;
            if (runs.Count > 0) runs.Add(("    ", color, false, false));
            runs.Add((title + " ", Theme.Muted.Brush, true, false));
            runs.Add((string.Join(" ", names), color, true, true));
        }
        Group(spec.IsFit ? "INPUTS" : "DATA", inputs, Theme.Accent.Brush);
        Group("PARAMETERS", parameters, Theme.Category("continuous").Brush);
        Group("FUNCTIONS", used, Theme.Muted.Brush);
        Group("UNKNOWN", unknown, Theme.Danger.Brush);
        SetRuns(tokens, runs);
        tokens.Visibility = StudioUI.Visible(runs.Count > 0);
        var workspace = state.Variables.Select(variable => variable.Name).ToHashSet();
        var excluded = spec.Outputs.Concat(spec.DataNames).Concat(spec.ParameterNames).ToHashSet();
        parameterCandidates = [.. unknown.Where(name => !excluded.Contains(name) && !workspace.Contains(name) && OptimizerSpec.IsIdentifier(name))];
        inputCandidates = [.. unknown.Where(name => workspace.Contains(name) && !excluded.Contains(name))];
        addParameters.Visibility = StudioUI.Visible(parameterCandidates.Count > 0);
        SetButtonTitle(addParameters, $"Add {string.Join(", ", parameterCandidates)} as Parameters");
        addInputs.Visibility = StudioUI.Visible(inputCandidates.Count > 0);
        SetButtonTitle(addInputs, $"Use {string.Join(", ", inputCandidates)} as {(spec.IsFit ? "Inputs" : "Data")}");
    }

    private static void SetButtonTitle(Button button, string title)
    {
        if (button.Content is StackPanel panel && panel.Children.OfType<TextBlock>().FirstOrDefault() is { } label) label.Text = title;
        AutomationProperties.SetName(button, title);
        ToolTipService.SetToolTip(button, title);
    }

    /// Identifiers read by an expression (not attribute names, keywords or keyword-argument names).
    public static List<string> Identifiers(string text)
    {
        var result = new List<string>();
        var index = 0;
        while (index < text.Length)
        {
            var character = text[index];
            if (character is '"' or '\'')
            {
                index += 1;
                while (index < text.Length && text[index] != character) index += 1;
                index += 1;
                continue;
            }
            if (char.IsLetter(character) || character == '_')
            {
                var end = index;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end += 1;
                var word = text[index..end];
                var previous = index > 0 ? text[index - 1] : ' ';
                var next = end;
                while (next < text.Length && text[next] == ' ') next += 1;
                var keyword = next < text.Length && text[next] == '=' && (next + 1 >= text.Length || text[next + 1] != '=');
                if (previous != '.' && !char.IsDigit(previous) && !keyword && !OptimizerSpec.Keywords.Contains(word) && !result.Contains(word))
                {
                    result.Add(word);
                }
                index = end;
                continue;
            }
            index += 1;
        }
        return result;
    }

    private void ShowPreview(OptimizerPaneState state)
    {
        preview.Inlines.Clear();
        preview.FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        if (state.Check is not { } check)
        {
            preview.Text = "Checking…";
            preview.Foreground = Theme.Muted.Brush;
            return;
        }
        var values = check.Preview;
        var parts = new List<string>();
        if (spec.IsFit)
        {
            if (values.ContainsKey("sse")) parts.Add($"SSE {StudioFormatting.Number(values["sse"], 5)}");
            if (values.ContainsKey("rms")) parts.Add($"RMS {StudioFormatting.Number(values["rms"], 4)}");
        }
        else if (values.ContainsKey("value"))
        {
            parts.Add($"f(p₀) = {StudioFormatting.Number(values["value"], 6)}");
        }
        if (StudioFormatting.Double(values["violation"]) is { } violation)
        {
            parts.Add($"start violates constraints by {StudioFormatting.Number(violation)}");
        }
        if (parts.Count == 0)
        {
            preview.Text = check.HasErrors ? "Fix the problems above to evaluate the start values." : "No value at the start values.";
            preview.Foreground = Theme.Muted.Brush;
            return;
        }
        var stale = !check.Checked.SameAs(spec);
        preview.FontFamily = StudioUI.Mono;
        preview.Text = string.Join("   ·   ", parts) + (stale ? "   (updating…)" : "");
        preview.Foreground = stale ? Theme.Muted.Brush : Theme.Text.Brush;
    }

    private void FormChanged()
    {
        var toCode = Form.Selected == 1;
        Edit(toCode ? "Use Code" : "Use Expression", next =>
        {
            var function = next.Function;
            function.Form = toCode ? "code" : "expression";
            if (toCode && function.Code.Trim().Length == 0) function.Code = next.CodeTemplate(function.Expression);
        });
    }

    public void AddUnknownParameters()
    {
        var names = parameterCandidates.ToList();
        if (names.Count == 0) return;
        Edit("Add Parameters", next =>
        {
            foreach (var name in names.Where(name => !next.ParameterNames.Contains(name))) next.Parameters.Add(new OptimizerParameter(name));
        });
    }

    private void AddUnknownInputs()
    {
        var names = inputCandidates.ToList();
        Edit(spec.IsFit ? "Add Inputs" : "Add Data", next =>
        {
            foreach (var name in names.Where(name => !next.Inputs.Contains(name)))
            {
                next.Inputs.Add(name);
                next.Outputs.Remove(name);
            }
        });
    }

    /// Names "Add as Parameters" would add (test hook).
    public IReadOnlyList<string> UnknownParameterCandidates => parameterCandidates;
}

// MARK: - Run

public sealed class OptimizerRunPane : OptimizerPane
{
    public Action? OnRun { get; set; }
    public Action? OnStop { get; set; }
    public Button RunButton { get; }
    public Button StopButton { get; }
    public TrainingChartView Objective { get; } = new();
    public TrainingChartView Traces { get; } = new();
    private readonly StudioStatusDot statusIcon = new();
    private readonly TextBlock status = StudioUI.Label("Not run yet", 12.5, FontWeights.Medium);
    private readonly TextBlock detail = StudioUI.Label("", 11.5, foreground: StudioUI.Muted);
    private readonly CheckBox logY = new() { Content = "Logarithmic", MinWidth = 0, FontSize = 12 };
    private readonly CheckBox relative = new() { Content = "Relative to start", MinWidth = 0, FontSize = 12 };
    public MetricCard Evaluations { get; } = new("Evaluations");
    public MetricCard Elapsed { get; } = new("Elapsed");
    public MetricCard Best { get; } = new("Best objective");
    public MetricCard Violation { get; } = new("Violation", tint: Theme.Success);
    public MetricCard Start { get; } = new("Start", tint: Theme.Category("continuous"));
    private int starts = 1;
    private Dictionary<string, double> parameterStarts = [];
    private readonly Dictionary<string, (List<double> X, List<double> Y)> rawTraces = [];
    public int LastStep { get; private set; }
    public string? FinishedStatus { get; private set; }

    public OptimizerRunPane()
    {
        RunButton = StudioUI.Button("Run", StudioGlyphs.Play, () => OnRun?.Invoke(), prominent: true,
                                    tip: "Save the scripts and run the optimization (Ctrl+R)");
        StopButton = StudioUI.Button("Stop", StudioGlyphs.Stop, () => OnStop?.Invoke(),
                                     tip: "Stop the optimization and keep the best point (Ctrl+.)");
        statusIcon.Color = Theme.Muted;
        var texts = StudioUI.Column([status, detail], 1);
        var header = new Grid { ColumnSpacing = 10 };
        foreach (var width in new[] { GridLength.Auto, GridLength.Auto, GridLength.Auto, new GridLength(1, GridUnitType.Star) })
        {
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        }
        UIElement[] headerViews = [RunButton, StopButton, statusIcon, texts];
        for (var index = 0; index < headerViews.Length; index++)
        {
            SetColumn((FrameworkElement)headerViews[index], index);
            header.Children.Add(headerViews[index]);
        }
        var cards = EqualRow([Evaluations, Elapsed, Best, Violation, Start], 10);
        cards.Height = 76;

        Objective.Title = "Objective";
        Objective.XLabel = "Evaluations";
        Objective.YLabel = "Objective";
        Objective.AddSeries("best", Theme.Accent, width: 2.2);
        Objective.AddSeries("current", Theme.Muted, width: 1, alpha: 0.6);
        Objective.BestSeries = "best";
        Objective.EmptyMessage = "Run to follow the objective";
        AutomationProperties.SetName(Objective, "Objective chart");
        Traces.Title = "Parameters";
        Traces.XLabel = "Evaluations";
        Traces.EmptyMessage = "Parameter values appear during the run";
        AutomationProperties.SetName(Traces, "Parameter chart");
        logY.Click += (_, _) => Objective.LogY = logY.IsChecked == true;
        ToolTipService.SetToolTip(logY, "Logarithmic objective axis (positive values)");
        relative.Click += (_, _) => RelativeChanged();
        ToolTipService.SetToolTip(relative, "Shows each parameter divided by its start value");

        var column = new Grid { RowSpacing = 12, Padding = new Thickness(14) };
        column.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        column.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        column.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1.4, GridUnitType.Star), MinHeight = 160 });
        column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star), MinHeight = 140 });
        UIElement[] views = [header, DiagnosticsView, cards, ChartBox(Objective, logY), ChartBox(Traces, relative)];
        for (var index = 0; index < views.Length; index++)
        {
            SetRow((FrameworkElement)views[index], index);
            column.Children.Add(views[index]);
        }
        Children.Add(new ScrollViewer
        {
            Content = column, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollMode = ScrollMode.Auto,
        });
        // The column fills the visible height (the charts share it), scrolling only below its minimum.
        SizeChanged += (_, args) => column.MinHeight = args.NewSize.Height;
    }

    private static Border ChartBox(TrainingChartView chart, CheckBox option)
    {
        var grid = new Grid { Padding = new Thickness(6, 4, 8, 6) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        option.HorizontalAlignment = HorizontalAlignment.Right;
        grid.Children.Add(option);
        SetRow(chart, 1);
        grid.Children.Add(chart);
        return new Border { Style = (Style)Application.Current.Resources["StudioCardStyle"], Child = grid };
    }

    /// Equal-width columns; collapsed children give up their column.
    public static Grid EqualRow(IReadOnlyList<FrameworkElement> views, double spacing)
    {
        var grid = new Grid();
        for (var index = 0; index < views.Count; index++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            views[index].Margin = new Thickness(0, 0, index == views.Count - 1 ? 0 : spacing, 0);
            SetColumn(views[index], index);
            grid.Children.Add(views[index]);
            var column = grid.ColumnDefinitions[index];
            var view = views[index];
            view.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
                column.Width = new GridLength(view.Visibility == Visibility.Visible ? 1 : 0, GridUnitType.Star));
        }
        return grid;
    }

    public override void Update(OptimizerPaneState state)
    {
        starts = Math.Max(1, state.Spec.MultistartCount);
        DiagnosticsView.Show(state.Check?.Errors ?? []);
    }

    public void SetControls(bool canRun, bool canStop)
    {
        RunButton.IsEnabled = canRun;
        StopButton.IsEnabled = canStop;
    }

    /// Clears the charts at `job_started`.
    public void Reset(Dictionary<string, double> parameters, string title)
    {
        Objective.Reset(keepSeries: true);
        Traces.Reset();
        rawTraces.Clear();
        parameterStarts = parameters;
        LastStep = 0;
        FinishedStatus = null;
        foreach (var name in parameters.Keys.Order(StringComparer.Ordinal)) Traces.AddSeries(name);
        Evaluations.Value = "0";
        Elapsed.Value = StudioFormatting.Missing;
        Best.Value = StudioFormatting.Missing;
        Violation.Value = "0";
        Violation.Tint = Theme.Success;
        Start.Value = starts > 1 ? $"1 / {starts}" : "1";
        SetStatus(title, "Started", Theme.Accent, pulsing: true);
    }

    public void Progress(int step, double seconds, JsonObject metrics)
    {
        LastStep = step;
        double x = step;
        var bestValue = StudioFormatting.Double(metrics["best"]);
        var current = StudioFormatting.Double(metrics["fun"]);
        Objective.Append([("best", bestValue), ("current", current)], x);
        if (metrics["params"] is JsonObject parameters)
        {
            foreach (var (name, value) in parameters)
            {
                if (StudioFormatting.Double(value) is not { } y) continue;
                if (!rawTraces.TryGetValue(name, out var series))
                {
                    series = ([], []);
                    rawTraces[name] = series;
                }
                series.X.Add(x);
                series.Y.Add(y);
                Traces.Append(name, x, relative.IsChecked == true ? RelativeValue(name, y) : y);
            }
        }
        Evaluations.Value = step.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Elapsed.Value = StudioFormatting.Duration(seconds);
        Best.Value = StudioFormatting.Number(bestValue, 6);
        var violationValue = StudioFormatting.Double(metrics["violation"]) ?? 0;
        Violation.Value = StudioFormatting.Number(violationValue, 3);
        Violation.Tint = violationValue > 1e-6 ? Theme.Amber : Theme.Success;
        if (metrics["start"] is JsonValue startValue && Json.AsInt(startValue) is { } index)
        {
            Start.Value = starts > 1 ? $"{index + 1} / {starts}" : (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        detail.Text = $"{step} evaluations · {StudioFormatting.Duration(seconds)}";
    }

    /// `job_finished`: status finished/stopped/failed and the summary.
    public void Finish(string jobStatus, JsonObject summary, double? seconds)
    {
        var resultStatus = summary.Str("status") ?? jobStatus;
        FinishedStatus = resultStatus;
        if (summary.Int("nfev") is { } nfev)
        {
            Evaluations.Value = nfev.ToString(System.Globalization.CultureInfo.InvariantCulture);
            LastStep = Math.Max(LastStep, nfev);
        }
        if ((seconds ?? StudioFormatting.Double(summary["elapsed"])) is { } elapsed) Elapsed.Value = StudioFormatting.Duration(elapsed);
        if (summary.ContainsKey("fun")) Best.Value = StudioFormatting.Number(summary["fun"], 6);
        var message = summary.Str("message") ?? "";
        switch (resultStatus)
        {
            case "converged" or "finished":
                SetStatus("Converged", message.Length == 0 ? "The solver met its tolerance" : message, Theme.Success);
                break;
            case "stopped":
                SetStatus("Stopped", message.Length == 0 ? "Stopped by the user; the best point so far is kept" : message, Theme.Amber);
                break;
            case "max_iter":
                SetStatus("Iteration limit reached", message, Theme.Amber);
                break;
            default:
                SetStatus("Failed", message.Length == 0 ? "The run did not finish" : message, Theme.Danger);
                break;
        }
    }

    public void SetStatus(string text, string detailText, Theme.Pair color, bool pulsing = false)
    {
        status.Text = text;
        detail.Text = detailText;
        ToolTipService.SetToolTip(detail, detailText.Length == 0 ? null : detailText);
        statusIcon.Color = color;
        statusIcon.Pulsing = pulsing;
        AutomationProperties.SetName(statusIcon, text);
    }

    public string StatusText => status.Text;

    /// Replaces the live objective curve with the report history when the run was too fast for many events.
    public void ShowHistory(IReadOnlyList<JsonObject> history)
    {
        if (history.Count <= Objective.Points("best").X.Count) return;
        var steps = history.Select(entry => StudioFormatting.Double(entry["step"]) ?? double.NaN).ToList();
        Objective.SetSeries("best", steps, [.. history.Select(entry => StudioFormatting.Double(entry["best"]))]);
        Objective.SetSeries("current", steps, [.. history.Select(entry => StudioFormatting.Double(entry["fun"]))]);
    }

    private double RelativeValue(string name, double value) =>
        parameterStarts.TryGetValue(name, out var start) && start != 0 ? value / start : value;

    private void RelativeChanged()
    {
        var on = relative.IsChecked == true;
        foreach (var (name, series) in rawTraces)
        {
            Traces.SetSeries(name, series.X, [.. series.Y.Select(value => (double?)(on ? RelativeValue(name, value) : value))]);
        }
        Traces.YLabel = on ? "Value / start" : "";
    }
}
