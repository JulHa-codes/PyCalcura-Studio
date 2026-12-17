using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.System;

namespace PyCalcuraStudio;

// Form-like views of the studio tools (StudioSupport.swift): property forms built from a schema, the workspace
// variable picker and a read-only metrics table.

// MARK: - Property form

/// Form built from a property schema (`{name, kind, default, label, choices?, min?, max?, help?}` with kind `int`,
/// `float`, `bool`, `choice`, `text` or `shape`). Used for layer properties and solver options.
public sealed class PropertyForm : Grid
{
    public enum Kind { Int, Float, Bool, Choice, Text, Shape }

    public sealed class Property
    {
        public string Name { get; }
        public Kind Kind { get; }
        public string Label { get; }
        public JsonNode? DefaultValue { get; }
        public List<JsonNode?> Choices { get; }
        public double? Min { get; }
        public double? Max { get; }
        public string? Help { get; }

        private Property(JsonObject entry, string name)
        {
            Name = name;
            Kind = (entry.Str("kind") ?? "text") switch
            {
                "int" => Kind.Int,
                "float" => Kind.Float,
                "bool" => Kind.Bool,
                "choice" => Kind.Choice,
                "shape" => Kind.Shape,
                _ => Kind.Text,
            };
            Label = entry.Str("label") ?? name;
            DefaultValue = entry["default"]?.DeepClone();
            Choices = entry.Arr("choices")?.Select(item => item?.DeepClone()).ToList() ?? [];
            Min = StudioFormatting.Double(entry["min"]);
            Max = StudioFormatting.Double(entry["max"]);
            Help = string.IsNullOrEmpty(entry.Str("help")) ? null : entry.Str("help");
        }

        public static Property? From(JsonObject entry) => entry.Str("name") is { } name ? new Property(entry, name) : null;

        /// Whether an empty field means null (the default is null).
        public bool Nullable => DefaultValue is null;
    }

    /// Called with the property name and its new value (int, double, bool, string, int list or null).
    public Action<string, JsonNode?>? OnChange { get; set; }
    public IReadOnlyList<Property> Schema => schema;
    public IReadOnlyDictionary<string, JsonNode?> Values => values;
    /// Properties whose field holds an invalid entry, with the reason.
    public IReadOnlyDictionary<string, string> Invalid => invalid;
    private List<Property> schema = [];
    private readonly Dictionary<string, JsonNode?> values = [];
    private readonly Dictionary<string, string> invalid = [];
    private readonly Dictionary<string, FrameworkElement> controls = [];
    private List<JsonObject> rawSchema = [];
    private bool enabled = true;
    private double labelWidth = 120;

    public PropertyForm(IEnumerable<JsonObject>? schema = null, IReadOnlyDictionary<string, JsonNode?>? values = null)
    {
        RowSpacing = 8;
        ColumnSpacing = 10;
        Rebuild(schema ?? [], values ?? new Dictionary<string, JsonNode?>());
    }

    public bool Enabled
    {
        get => enabled;
        set
        {
            enabled = value;
            foreach (var control in controls.Values.OfType<Control>()) control.IsEnabled = value;
        }
    }

    public double LabelWidth
    {
        get => labelWidth;
        set
        {
            labelWidth = value;
            Rebuild(rawSchema, values);
        }
    }

    /// Replaces the schema; values missing from `values` take their defaults.
    public void Rebuild(IEnumerable<JsonObject> schema, IReadOnlyDictionary<string, JsonNode?> values)
    {
        var given = values.ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone());
        rawSchema = [.. schema];
        this.schema = [.. rawSchema.Select(Property.From).OfType<Property>()];
        this.values.Clear();
        invalid.Clear();
        controls.Clear();
        Children.Clear();
        RowDefinitions.Clear();
        ColumnDefinitions.Clear();
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        if (this.schema.Count == 0)
        {
            var empty = StudioUI.Label("No properties", 11.5, foreground: StudioUI.Muted);
            SetColumnSpan(empty, 2);
            Children.Add(empty);
            return;
        }
        var row = 0;
        foreach (var property in this.schema)
        {
            var value = given.TryGetValue(property.Name, out var known) ? known : property.DefaultValue?.DeepClone();
            this.values[property.Name] = value;
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = StudioUI.Label(property.Label, 11.5, foreground: StudioUI.Muted);
            label.HorizontalAlignment = HorizontalAlignment.Right;
            if (property.Help is not null) ToolTipService.SetToolTip(label, property.Help);
            SetRow(label, row);
            Children.Add(label);
            var cell = MakeControl(property, value);
            SetRow(cell, row);
            SetColumn(cell, 1);
            Children.Add(cell);
            row += 1;
        }
    }

    /// Shows new values without rebuilding (unknown names are ignored).
    public void SetValues(IReadOnlyDictionary<string, JsonNode?> newValues)
    {
        foreach (var (name, value) in newValues)
        {
            var property = schema.FirstOrDefault(item => item.Name == name);
            if (property is null || !controls.TryGetValue(name, out var control)) continue;
            values[name] = value?.DeepClone();
            invalid.Remove(name);
            Show(value, property, control);
        }
    }

    private FrameworkElement MakeControl(Property property, JsonNode? value)
    {
        FrameworkElement control;
        switch (property.Kind)
        {
            case Kind.Bool:
            {
                var box = new CheckBox { MinWidth = 0, Content = null, IsEnabled = enabled };
                box.Click += (_, _) => Commit(property.Name, JsonValue.Create(box.IsChecked == true));
                control = box;
                break;
            }
            case Kind.Choice:
            {
                var popup = new ComboBox { FontSize = 12, MinWidth = 140, IsEnabled = enabled };
                foreach (var choice in property.Choices) popup.Items.Add(Text(choice));
                control = popup;
                Show(value, property, popup);
                popup.SelectionChanged += (_, _) =>
                {
                    var index = popup.SelectedIndex;
                    if (index < 0 || index >= property.Choices.Count) return;
                    if (StudioJson.Same(values.GetValueOrDefault(property.Name), property.Choices[index])) return;
                    Commit(property.Name, property.Choices[index]?.DeepClone());
                };
                break;
            }
            default:
            {
                var field = StudioUI.Field(property.Nullable ? "none" : property.Kind == Kind.Shape ? "e.g. 20, 3" : null,
                                           mono: property.Kind != Kind.Text);
                field.MinWidth = 90;
                field.IsEnabled = enabled;
                field.FontSize = 12;
                field.TextChanged += (_, _) =>
                {
                    // Live feedback: mark invalid entries while typing, commit when editing ends.
                    field.Foreground = Parse(field.Text, property).Reason is null ? Theme.Text.Brush : Theme.Danger.Brush;
                };
                field.LostFocus += (_, _) => CommitField(field, property);
                field.KeyDown += (_, args) =>
                {
                    if (args.Key == VirtualKey.Enter)
                    {
                        CommitField(field, property);
                        args.Handled = true;
                    }
                    else if (property.Kind == Kind.Int && args.Key is VirtualKey.Up or VirtualKey.Down)
                    {
                        Step(field, property, args.Key == VirtualKey.Up ? 1 : -1);
                        args.Handled = true;
                    }
                };
                control = field;
                Show(value, property, field);
                break;
            }
        }
        if (property.Help is not null) ToolTipService.SetToolTip(control, property.Help);
        AutomationProperties.SetName(control, property.Label);
        control.HorizontalAlignment = HorizontalAlignment.Left;
        control.VerticalAlignment = VerticalAlignment.Center;
        controls[property.Name] = control;
        if (property.Kind != Kind.Int || control is not TextBox text) return control;
        // A stepper next to whole-number fields.
        var up = StudioUI.IconButton("", "Increase", () => Step(text, property, 1));
        var down = StudioUI.IconButton("", "Decrease", () => Step(text, property, -1));
        foreach (var button in new[] { up, down })
        {
            button.Padding = new Thickness(4, 1, 4, 1);
            ((FontIcon)button.Content).FontSize = 9;
        }
        var arrows = new StackPanel { Spacing = 0, VerticalAlignment = VerticalAlignment.Center };
        arrows.Children.Add(up);
        arrows.Children.Add(down);
        var pair = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Left };
        pair.Children.Add(text);
        pair.Children.Add(arrows);
        return pair;
    }

    private void Step(TextBox field, Property property, int delta)
    {
        if (!enabled) return;
        var current = StudioFormatting.ParseInt(field.Text) ?? (int)(StudioFormatting.Double(values.GetValueOrDefault(property.Name)) ?? 0);
        var next = current + delta;
        if (property.Min is { } min && next < min) next = (int)Math.Ceiling(min);
        if (property.Max is { } max && next > max) next = (int)Math.Floor(max);
        field.Text = next.ToString(CultureInfo.InvariantCulture);
        CommitField(field, property);
    }

    private void Show(JsonNode? value, Property property, FrameworkElement control)
    {
        switch (control)
        {
            case CheckBox box:
                box.IsChecked = StudioFormatting.Bool(value) ?? false;
                break;
            case ComboBox popup:
                var title = Text(value);
                var index = popup.Items.IndexOf(title);
                if (index >= 0) popup.SelectedIndex = index;
                break;
            case TextBox field:
                field.Text = property.Kind switch
                {
                    Kind.Shape => string.Join(", ", (value as JsonArray ?? []).Select(Text)),
                    Kind.Text => value is null ? "" : Text(value),
                    _ => value is null ? "" : StudioFormatting.Number(value, 8),
                };
                field.Foreground = Theme.Text.Brush;
                ToolTipService.SetToolTip(field, property.Help);
                break;
        }
    }

    private static string Text(JsonNode? value)
    {
        if (Json.AsString(value) is { } text) return text;
        if (value is null) return "none";
        return StudioFormatting.Number(value, 8);
    }

    /// Parses a field; the value plus null, or a reason when invalid.
    private static (JsonNode? Value, bool HasValue, string? Reason) Parse(string text, Property property)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0 && property.Kind != Kind.Text)
        {
            if (property.Kind == Kind.Shape) return (new JsonArray(), true, null);
            if (property.Nullable) return (null, true, null);
            return (null, false, $"{property.Label} needs a value");
        }
        string? CheckRange(double number)
        {
            if (property.Min is { } min && number < min) return $"{property.Label} must be at least {StudioFormatting.Number(min)}";
            if (property.Max is { } max && number > max) return $"{property.Label} must be at most {StudioFormatting.Number(max)}";
            return null;
        }
        switch (property.Kind)
        {
            case Kind.Int:
            {
                if (StudioFormatting.ParseInt(trimmed) is not { } number) return (null, false, $"{property.Label} must be a whole number");
                return CheckRange(number) is { } reason ? (null, false, reason) : (JsonValue.Create(number), true, null);
            }
            case Kind.Float:
            {
                if (StudioFormatting.ParseNumber(trimmed) is not { } number || !double.IsFinite(number))
                {
                    return (null, false, $"{property.Label} must be a number");
                }
                return CheckRange(number) is { } reason ? (null, false, reason) : (JsonValue.Create(number), true, null);
            }
            case Kind.Shape:
            {
                var parts = trimmed.Trim('(', ')', '[', ']', ' ').Split(',').Select(part => part.Trim()).Where(part => part.Length > 0).ToList();
                var numbers = parts.Select(StudioFormatting.ParseInt).ToList();
                if (numbers.Any(number => number is null || (number <= 0 && number != -1)))
                {
                    return (null, false, $"{property.Label} must be a list of positive whole numbers, e.g. 20, 3");
                }
                return (new JsonArray([.. numbers.Select(number => (JsonNode?)JsonValue.Create(number!.Value))]), true, null);
            }
            default:
                return (JsonValue.Create(text), true, null);
        }
    }

    private void Commit(string name, JsonNode? value)
    {
        values[name] = value?.DeepClone();
        invalid.Remove(name);
        OnChange?.Invoke(name, value);
    }

    private void CommitField(TextBox field, Property property)
    {
        var (value, hasValue, reason) = Parse(field.Text, property);
        if (reason is not null)
        {
            invalid[property.Name] = reason;
            field.Foreground = Theme.Danger.Brush;
            ToolTipService.SetToolTip(field, reason);
            return;
        }
        field.Foreground = Theme.Text.Brush;
        ToolTipService.SetToolTip(field, property.Help);
        invalid.Remove(property.Name);
        if (!hasValue || StudioJson.Same(values.GetValueOrDefault(property.Name), value)) return;
        Commit(property.Name, value);
    }
}

// MARK: - Workspace variable picker

/// Table of workspace variables with check boxes (several) or radio buttons (one), showing size and type.
public sealed class WorkspaceVariablePicker : Grid
{
    public enum PickMode { Multiple, Single }

    private static int groups;
    private readonly string group = $"StudioPicker{++groups}";
    private PickMode mode;
    private bool numericOnly;
    private Func<WorkspaceVariable, bool>? filter;
    /// Called with the selected names (in selection order) after the user changes the selection.
    public Action<List<string>>? OnChange { get; set; }
    public IReadOnlyList<string> Selection => selection;
    public IReadOnlyList<WorkspaceVariable> Variables => variables;
    private List<string> selection = [];
    private List<WorkspaceVariable> variables = [];
    private List<WorkspaceVariable> shown = [];
    private readonly StackPanel rows = new() { Spacing = 0 };
    private readonly TextBlock placeholder = new()
    {
        Text = "No matching variables in the workspace", FontSize = 11.5, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
    };

    public WorkspaceVariablePicker(PickMode mode = PickMode.Multiple, bool numericOnly = true)
    {
        this.mode = mode;
        this.numericOnly = numericOnly;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var header = Columns();
        header.Padding = new Thickness(6, 2, 6, 4);
        foreach (var (title, column) in new[] { ("Name", 1), ("Size", 2), ("Type", 3) })
        {
            var label = StudioUI.Label(title, 11, FontWeights.SemiBold, StudioUI.Muted);
            SetColumn(label, column);
            header.Children.Add(label);
        }
        Children.Add(header);
        var frame = new Border
        {
            Background = Theme.Resource("StudioFieldBrush"), BorderBrush = Theme.Resource("StudioCardBorderBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
        };
        var content = new Grid();
        content.Children.Add(new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        content.Children.Add(placeholder);
        frame.Child = content;
        SetRow(frame, 1);
        Children.Add(frame);
        AutomationProperties.SetName(rows, "Workspace variables");
        ApplyFilter();
    }

    public PickMode Mode
    {
        get => mode;
        set
        {
            mode = value;
            Reload();
        }
    }

    /// Shows only variables that look numeric (`StudioFormatting.IsNumeric`), unless `Filter` is set.
    public bool NumericOnly
    {
        get => numericOnly;
        set
        {
            numericOnly = value;
            ApplyFilter();
        }
    }

    /// Custom filter; overrides `NumericOnly`.
    public Func<WorkspaceVariable, bool>? Filter
    {
        get => filter;
        set
        {
            filter = value;
            ApplyFilter();
        }
    }

    private static Grid Columns()
    {
        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star), MinWidth = 50 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 50 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star), MinWidth = 50 });
        return grid;
    }

    /// New workspace contents; selected names that disappeared stay selected (shown as missing by the tool).
    public void Update(IReadOnlyList<WorkspaceVariable> newVariables)
    {
        if (newVariables.Count == variables.Count && newVariables.Zip(variables).All(pair => pair.First.Matches(pair.Second))) return;
        variables = [.. newVariables];
        ApplyFilter();
    }

    public void SetSelection(IEnumerable<string> names)
    {
        var list = names.ToList();
        selection = mode == PickMode.Single ? [.. list.Take(1)] : list;
        Reload();
    }

    private void ApplyFilter()
    {
        shown = [.. variables.Where(variable => filter?.Invoke(variable) ?? (!numericOnly || StudioFormatting.IsNumeric(variable)))];
        placeholder.Visibility = StudioUI.Visible(shown.Count == 0);
        Reload();
    }

    private void Reload()
    {
        placeholder.Foreground = StudioUI.Muted;
        rows.Children.Clear();
        foreach (var variable in shown)
        {
            var row = Columns();
            row.Padding = new Thickness(6, 1, 6, 1);
            row.MinHeight = 24;
            row.Background = Theme.Transparent;
            var picked = selection.Contains(variable.Name);
            Control control = mode == PickMode.Single
                ? new RadioButton { GroupName = group, IsChecked = picked, MinWidth = 0, Padding = new Thickness(0) }
                : new CheckBox { IsChecked = picked, MinWidth = 0, Padding = new Thickness(0) };
            control.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(control, $"Use {variable.Name}");
            var name = variable.Name;
            ((Microsoft.UI.Xaml.Controls.Primitives.ButtonBase)control).Click += (_, _) => Flip(name);
            row.Children.Add(control);
            var label = StudioUI.Label(variable.Name, 11.5, FontWeights.Medium, mono: true);
            SetColumn(label, 1);
            row.Children.Add(label);
            var size = StudioUI.Label(variable.SizeLabel, 11, foreground: StudioUI.Muted, mono: true);
            SetColumn(size, 2);
            row.Children.Add(size);
            var type = StudioUI.Label(variable.Type, 11, foreground: StudioUI.Muted);
            SetColumn(type, 3);
            row.Children.Add(type);
            ToolTipService.SetToolTip(row, $"{variable.Name} · {variable.Type} · {variable.SizeLabel}");
            row.DoubleTapped += (_, _) => Flip(name);
            rows.Children.Add(row);
        }
    }

    private void Flip(string name)
    {
        if (mode == PickMode.Single) selection = [name];
        else if (selection.Contains(name)) selection.Remove(name);
        else selection.Add(name);
        Reload();
        OnChange?.Invoke([.. selection]);
    }
}

// MARK: - Metrics table

/// Read-only table from rows of strings with headers; numbers are right aligned; Ctrl+C copies tab-separated text.
public sealed class MetricsTable : Grid
{
    public IReadOnlyList<string> Headers => headers;
    public IReadOnlyList<IReadOnlyList<string>> Rows => rows;
    /// Optional text colour per cell (row, column), e.g. to mark active constraints.
    public Func<int, int, Theme.Pair?>? CellTint { get; set; }
    private List<string> headers = [];
    private List<IReadOnlyList<string>> rows = [];
    private readonly Grid header = new() { Padding = new Thickness(8, 4, 8, 4) };
    private readonly ListView list = new()
    {
        SelectionMode = ListViewSelectionMode.Extended, IsItemClickEnabled = false,
    };

    public MetricsTable(IEnumerable<string>? headers = null)
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Children.Add(header);
        var style = new Style(typeof(ListViewItem));
        style.Setters.Add(new Setter(MinHeightProperty, 22.0));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(8, 0, 8, 0)));
        style.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
        list.ItemContainerStyle = style;
        var frame = new Border
        {
            Child = list, BorderBrush = Theme.Resource("StudioCardBorderBrush"), BorderThickness = new Thickness(0, 1, 0, 0),
        };
        SetRow(frame, 1);
        Children.Add(frame);
        var copy = new KeyboardAccelerator { Key = VirtualKey.C, Modifiers = VirtualKeyModifiers.Control };
        copy.Invoked += (_, args) =>
        {
            args.Handled = true;
            CopySelection();
        };
        list.KeyboardAccelerators.Add(copy);
        var menu = new MenuFlyout();
        var copyItem = new MenuFlyoutItem { Text = "Copy" };
        copyItem.Click += (_, _) => CopySelection();
        var copyAll = new MenuFlyoutItem { Text = "Copy All" };
        copyAll.Click += (_, _) => SetClipboard(TabSeparatedText);
        menu.Items.Add(copyItem);
        menu.Items.Add(copyAll);
        list.ContextFlyout = menu;
        SetRows([], headers ?? []);
    }

    public string AccessibilityName
    {
        get => AutomationProperties.GetName(list);
        set => AutomationProperties.SetName(list, value);
    }

    public void SetRows(IEnumerable<IReadOnlyList<string>> newRows, IEnumerable<string>? newHeaders = null)
    {
        if (newHeaders is not null)
        {
            var titles = newHeaders.ToList();
            if (!titles.SequenceEqual(headers))
            {
                headers = titles;
                header.Children.Clear();
                Configure(header);
                for (var index = 0; index < headers.Count; index++)
                {
                    var label = StudioUI.Label(headers[index], 11, FontWeights.SemiBold, StudioUI.Muted);
                    if (index > 0) label.HorizontalAlignment = HorizontalAlignment.Right;
                    SetColumn(label, index);
                    header.Children.Add(label);
                }
            }
        }
        rows = [.. newRows];
        list.Items.Clear();
        for (var index = 0; index < rows.Count; index++) list.Items.Add(RowView(index));
    }

    private void Configure(Grid grid)
    {
        grid.ColumnSpacing = 10;
        grid.ColumnDefinitions.Clear();
        for (var index = 0; index < headers.Count; index++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(index == 0 ? 1.5 : 1, GridUnitType.Star), MinWidth = 40,
            });
        }
    }

    private Grid RowView(int row)
    {
        var grid = new Grid();
        Configure(grid);
        var values = rows[row];
        for (var column = 0; column < headers.Count; column++)
        {
            var text = column < values.Count ? values[column] : "";
            var numeric = column > 0 && LooksNumeric(text);
            var label = new TextBlock
            {
                Text = text, FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = numeric ? TextAlignment.Right : TextAlignment.Left,
                HorizontalAlignment = numeric ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            };
            if (numeric) label.FontFamily = StudioUI.Mono;
            if (CellTint?.Invoke(row, column) is { } tint) label.Foreground = tint.Brush;
            else if (text == StudioFormatting.Missing) label.Foreground = StudioUI.Muted;
            if (text.Length > 14) ToolTipService.SetToolTip(label, text);
            SetColumn(label, column);
            grid.Children.Add(label);
        }
        return grid;
    }

    private static bool LooksNumeric(string text) =>
        text.Length > 0 && (char.IsDigit(text[0]) || "-−+.∞—<".Contains(text[0]));

    /// Tab-separated text of all rows with the header line.
    public string TabSeparatedText => Text(Enumerable.Range(0, rows.Count));

    private string Text(IEnumerable<int> indices)
    {
        var lines = new List<string> { string.Join("\t", headers) };
        foreach (var index in indices.Where(index => index >= 0 && index < rows.Count)) lines.Add(string.Join("\t", rows[index]));
        return string.Join("\n", lines) + "\n";
    }

    private void CopySelection()
    {
        var selected = list.SelectedItems.Select(item => list.Items.IndexOf(item)).Where(index => index >= 0).OrderBy(index => index).ToList();
        SetClipboard(selected.Count == 0 ? TabSeparatedText : Text(selected));
    }

    private static void SetClipboard(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }
}
