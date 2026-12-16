using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace PyCalcuraStudio;

/// Interactive data import tool (the counterpart of ImportWindowController). The worker detects the layout of a
/// delimited text file or an Excel workbook (`import_preview`); the user adjusts the options, checks the preview and
/// imports the data, or generates a script statement or a reusable function (`import_code`).
public sealed partial class ImportWindow : Window
{
    private sealed class Column(string name, string type, bool selected)
    {
        public string Name { get; set; } = name;
        public string Type { get; set; } = type;
        public bool Selected { get; set; } = selected;
    }

    private static readonly (string Title, string Value)[] Delimiters =
        [("Comma", ","), ("Tab", "\t"), ("Semicolon", ";"), ("Space", " "), ("Bar", "|"), ("Other…", "")];
    private static readonly (string Title, string Value)[] Outputs =
        [("Table", "table"), ("Column vectors", "columns"), ("Numeric matrix", "matrix"), ("Cell array", "cell")];
    private static readonly string[] ThousandsValues = ["", ".", ",", "'", " "];

    private readonly string path;
    private readonly IdeRequest request;
    private readonly Action<string> onImport;
    private readonly Action<string, string> onFunction;
    private readonly Action<string> onScript;

    private string kind = "text";
    private List<Column> columns = [];
    private bool columnsEdited;
    private List<List<string>> rows = [];
    private HashSet<(int, int)> invalid = [];
    private List<string> types = ["double", "string", "datetime", "logical"];
    private int namesLine = 1;
    private int dataStart = 2;
    private int? dataEnd;
    private int totalRows;
    private string encoding = "";
    private int generation;
    private bool firstLoad = true;
    private bool applying;

    private readonly ComboBox delimiter = Combo(Delimiters.Select(item => item.Title));
    private readonly TextBox customDelimiter = Field(40, "e.g. #");
    private readonly ComboBox decimalSeparator = Combo(["Period (.)", "Comma (,)"]);
    private readonly ComboBox thousands = Combo(["None", "Period (.)", "Comma (,)", "Apostrophe (')", "Space"]);
    private readonly ComboBox sheet = Combo([]);
    private readonly TextBox namesField = Field(52, "none");
    private readonly TextBox startField = Field(60, "");
    private readonly TextBox endField = Field(60, "end");
    private readonly ComboBox output = Combo(Outputs.Select(item => item.Title));
    private readonly TextBox variableName = Field(120, "");
    private readonly ComboBox missing = Combo(["Replace with NaN", "Exclude rows"]);
    private readonly StackPanel variablesList = new() { Spacing = 2 };
    private readonly Grid preview = new();
    private readonly TextBlock status = new() { Text = "Reading file…", FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly FrameworkElement delimiterSection;
    private readonly FrameworkElement sheetSection;
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly FontFamily mono = new("Cascadia Mono, Consolas");

    public ImportWindow(string path, IdeRequest request, Action<string> onImport, Action<string, string> onFunction,
                        Action<string> onScript, Action onClose)
    {
        this.path = path;
        this.request = request;
        this.onImport = onImport;
        this.onFunction = onFunction;
        this.onScript = onScript;
        WindowSupport.Prepare(this, $"Import – {Path.GetFileName(path)}", 1060, 660, 760, 420);
        variableName.Text = DefaultName(path);
        customDelimiter.Visibility = Visibility.Collapsed;
        ToolTipService.SetToolTip(missing, "How unimportable or missing cells are handled");

        var importButton = new Button { Content = Labelled("\uE73E", "Import Selection"), Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        ToolTipService.SetToolTip(importButton, "Import the selected variables into the workspace");
        importButton.Click += (_, _) => ImportSelection();
        var generateMenu = new MenuFlyout();
        var scriptItem = new MenuFlyoutItem { Text = "Generate Script" };
        scriptItem.Click += (_, _) => Generate("script", "importfile", source => this.onScript(source));
        var functionItem = new MenuFlyoutItem { Text = "Generate Function…" };
        functionItem.Click += (_, _) => GenerateFunction();
        generateMenu.Items.Add(scriptItem);
        generateMenu.Items.Add(functionItem);
        var generateButton = new DropDownButton { Content = Labelled("\uE943", "Generate"), Flyout = generateMenu };
        ToolTipService.SetToolTip(generateButton, "Generate a script statement or a reusable import function");

        delimiterSection = Section("Delimiters",
            [[Small("Column"), delimiter, customDelimiter], [Small("Decimal"), decimalSeparator, Small("Thousands"), thousands]]);
        sheetSection = Section("Worksheet", [[Small("Sheet"), sheet]]);
        sheetSection.Visibility = Visibility.Collapsed;
        var strip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Padding = new Thickness(12, 8, 12, 6) };
        foreach (var part in new[]
                 {
                     sheetSection, delimiterSection, Separator(),
                     Section("Range", [[Small("Variable names row"), namesField], [Small("Data rows"), startField, Small("to"), endField]]),
                     Separator(), Section("Imported Data", [[Small("Output type"), output], [Small("Name"), variableName]]),
                     Separator(), Section("Unimportable Cells", [[missing]]), Separator(),
                     Section("Import", [[importButton, generateButton]]),
                 })
        {
            strip.Children.Add(part);
        }
        var stripScroll = new ScrollViewer
        {
            Content = strip, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled,
            Background = Theme.Resource("StudioCardHeaderBrush"),
        };

        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(variablesList, "Variables to import");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(preview, "File preview");
        var left = Pane("Variables", new ScrollViewer { Content = variablesList, Padding = new Thickness(6) });
        var right = Pane("Preview", new ScrollViewer
        {
            Content = preview, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        var split = new Grid();
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290), MinWidth = 200, MaxWidth = 600 });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 240 });
        var splitter = new Splitter();
        Grid.SetColumn(splitter, 1);
        Grid.SetColumn(right, 2);
        split.Children.Add(left);
        split.Children.Add(splitter);
        split.Children.Add(right);

        status.Foreground = Theme.Resource("StudioMutedBrush");
        var footer = new Grid { Padding = new Thickness(10, 4, 10, 5), ColumnSpacing = 12 };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var legend = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        legend.Children.Add(Swatch(HeaderBrush, "Variable names"));
        legend.Children.Add(Swatch(InvalidBrush, "Unimportable"));
        legend.Children.Add(Swatch(ExcludedBrush, "Not imported"));
        Grid.SetColumn(legend, 1);
        footer.Children.Add(status);
        footer.Children.Add(legend);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(stripScroll);
        Grid.SetRow(split, 1);
        root.Children.Add(split);
        Grid.SetRow(footer, 2);
        root.Children.Add(footer);
        Content = root;

        delimiter.SelectionChanged += (_, _) => DelimiterChanged();
        foreach (var combo in new[] { decimalSeparator, thousands, sheet }) combo.SelectionChanged += (_, _) => OptionChanged(true);
        missing.SelectionChanged += (_, _) => OptionChanged(false);
        output.SelectionChanged += (_, _) =>
            variableName.IsEnabled = Outputs[Math.Max(0, output.SelectedIndex)].Value != "columns";
        foreach (var field in new[] { customDelimiter, namesField })
        {
            field.LostFocus += (_, _) => OptionChanged(true);
            field.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) OptionChanged(true); };
        }
        foreach (var field in new[] { startField, endField })
        {
            field.LostFocus += (_, _) => OptionChanged(false);
            field.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) OptionChanged(false); };
        }
        debounce.Tick += (_, _) => LoadPreview();
        Closed += (_, _) =>
        {
            debounce.Stop();
            onClose();
        };
        LoadPreview();
    }

    // MARK: Layout helpers

    private static Brush HeaderBrush => new SolidColorBrush(Theme.Accent.Color with { A = 56 });
    private static Brush InvalidBrush => new SolidColorBrush(Theme.Danger.Color with { A = 64 });
    private static Brush ExcludedBrush => new SolidColorBrush(Color.FromArgb(30, 128, 128, 128));

    private static ComboBox Combo(IEnumerable<string> titles)
    {
        var combo = new ComboBox { FontSize = 12, MinWidth = 90 };
        foreach (var title in titles) combo.Items.Add(title);
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
        return combo;
    }

    private static TextBox Field(double width, string placeholder) =>
        new() { Width = width, MinWidth = width, PlaceholderText = placeholder, FontSize = 12, IsSpellCheckEnabled = false };

    private static TextBlock Small(string text) => new() { Text = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };

    private static StackPanel Labelled(string glyph, string text)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14 });
        panel.Children.Add(new TextBlock { Text = text, FontSize = 12 });
        return panel;
    }

    /// A toolstrip section: controls above, a caption below.
    private static FrameworkElement Section(string title, IEnumerable<IEnumerable<FrameworkElement>> lines)
    {
        var body = new StackPanel { Spacing = 5 };
        foreach (var views in lines)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            foreach (var view in views) line.Children.Add(view);
            body.Children.Add(line);
        }
        var stack = new Grid { RowSpacing = 4 };
        stack.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        stack.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        stack.Children.Add(body);
        var caption = new TextBlock
        {
            Text = title, FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, Foreground = Theme.Resource("StudioMutedBrush"),
        };
        Grid.SetRow(caption, 1);
        stack.Children.Add(caption);
        return stack;
    }

    private static FrameworkElement Separator() => new Border
    {
        Width = 1, Background = Theme.Resource("StudioCardBorderBrush"), Margin = new Thickness(0, 2, 0, 2),
    };

    private static FrameworkElement Pane(string title, FrameworkElement content)
    {
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock
        {
            Text = title, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(10, 8, 10, 4),
        });
        Grid.SetRow(content, 1);
        grid.Children.Add(content);
        return grid;
    }

    private static FrameworkElement Swatch(Brush brush, string text)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        stack.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Background = brush, VerticalAlignment = VerticalAlignment.Center });
        stack.Children.Add(new TextBlock { Text = text, FontSize = 10, Foreground = Theme.Resource("StudioMutedBrush") });
        return stack;
    }

    [GeneratedRegex("[^A-Za-z0-9_]")]
    private static partial Regex InvalidNameCharacters();

    private static string DefaultName(string path)
    {
        var name = InvalidNameCharacters().Replace(Path.GetFileNameWithoutExtension(path), "_");
        if (name.Length == 0) name = "data";
        if (char.IsDigit(name[0])) name = "x" + name;
        return name;
    }

    // MARK: Options

    private JsonObject CurrentOptions()
    {
        var options = new JsonObject();
        if (kind == "text")
        {
            var value = Delimiters[Math.Max(0, delimiter.SelectedIndex)].Value;
            options["delimiter"] = value.Length > 0 ? value : customDelimiter.Text.Length == 0 ? "auto" : customDelimiter.Text;
        }
        else if (sheet.SelectedItem is string title)
        {
            options["sheet"] = title;
        }
        options["decimal"] = decimalSeparator.SelectedIndex == 1 ? "," : ".";
        options["thousands"] = ThousandsValues[Math.Max(0, thousands.SelectedIndex)];
        options["names_line"] = int.TryParse(namesField.Text, out var names) ? names : 0;
        options["data_start"] = Math.Max(1, int.TryParse(startField.Text, out var start) ? start : dataStart);
        if (int.TryParse(endField.Text, out var end) && end > 0) options["data_end"] = end;
        options["missing"] = missing.SelectedIndex == 1 ? "omitrow" : "fill";
        if (columnsEdited) options["columns"] = ColumnsJson();
        return options;
    }

    private JsonArray ColumnsJson() =>
        [.. columns.Select(column => (JsonNode)new JsonObject { ["name"] = column.Name, ["type"] = column.Type, ["selected"] = column.Selected })];

    private void Refresh()
    {
        debounce.Stop();
        debounce.Start();
    }

    private async void LoadPreview()
    {
        debounce.Stop();
        var current = ++generation;
        status.Text = $"Reading {Path.GetFileName(path)}…";
        var parameters = new JsonObject { ["path"] = path };
        if (!firstLoad) parameters["options"] = CurrentOptions();
        var reply = await request("import_preview", parameters);
        if (current != generation) return;
        if (reply.Ok)
        {
            Apply(reply.Result);
        }
        else
        {
            status.Text = reply.Message;
            status.Foreground = Theme.Danger.Brush;
        }
    }

    private void Apply(JsonObject values)
    {
        applying = true;
        status.Foreground = Theme.Resource("StudioMutedBrush");
        kind = values.Str("kind") ?? "text";
        types = values.Strings("types") is { Count: > 0 } detected ? [.. detected] : types;
        var sheets = values.Strings("sheets");
        namesLine = values.Int("names_line") ?? 0;
        dataStart = values.Int("data_start") ?? 1;
        dataEnd = values.Int("data_end");
        totalRows = values.Int("rows") ?? 0;
        encoding = values.Str("encoding") ?? "";
        rows = values.Arr("preview")?.Select(row => (row as JsonArray)?.Select(cell => Json.AsString(cell) ?? "").ToList() ?? []).ToList() ?? [];
        invalid = values.Arr("invalid")?.OfType<JsonArray>().Where(pair => pair.Count == 2)
            .Select(pair => (Json.AsInt(pair[0]) ?? -1, Json.AsInt(pair[1]) ?? -1)).ToHashSet() ?? [];
        columns = values.Objects("columns")
            .Select(item => new Column(item.Str("name") ?? "", item.Str("type") ?? "double", item.Bool("selected") ?? true)).ToList();

        sheetSection.Visibility = kind == "spreadsheet" ? Visibility.Visible : Visibility.Collapsed;
        delimiterSection.Visibility = kind == "spreadsheet" ? Visibility.Collapsed : Visibility.Visible;
        if (kind == "spreadsheet")
        {
            sheet.Items.Clear();
            foreach (var name in sheets) sheet.Items.Add(name);
            if (values.Str("sheet") is { } currentSheet) sheet.SelectedItem = currentSheet;
        }
        else if (values.Str("delimiter") is { } value)
        {
            var index = Array.FindIndex(Delimiters, item => item.Value == value && item.Value.Length > 0);
            delimiter.SelectedIndex = index >= 0 ? index : Delimiters.Length - 1;
            customDelimiter.Visibility = index >= 0 ? Visibility.Collapsed : Visibility.Visible;
            if (index < 0) customDelimiter.Text = value;
        }
        decimalSeparator.SelectedIndex = values.Str("decimal") == "," ? 1 : 0;
        thousands.SelectedIndex = Math.Max(0, Array.IndexOf(ThousandsValues, values.Str("thousands") ?? ""));
        namesField.Text = namesLine > 0 ? namesLine.ToString() : "";
        startField.Text = dataStart.ToString();
        endField.Text = dataEnd?.ToString() ?? "";
        missing.SelectedIndex = values.Str("missing") == "omitrow" ? 1 : 0;
        firstLoad = false;
        applying = false;
        ReloadVariables();
        ReloadPreview();
        var dataCount = Math.Max(0, (dataEnd ?? totalRows) - dataStart + 1);
        var parts = new List<string>
        {
            $"{totalRows} rows in file", $"{dataCount} data rows",
            $"{columns.Count(column => column.Selected)} of {columns.Count} variables selected",
        };
        if (kind == "text" && encoding.Length > 0) parts.Add(encoding.ToUpperInvariant());
        if (invalid.Count > 0) parts.Add($"{invalid.Count} unimportable cells");
        if (rows.Count < totalRows) parts.Add($"preview shows the first {rows.Count} rows");
        status.Text = string.Join(" · ", parts);
    }

    private void DelimiterChanged()
    {
        if (applying) return;
        var other = Delimiters[Math.Max(0, delimiter.SelectedIndex)].Value.Length == 0;
        customDelimiter.Visibility = other ? Visibility.Visible : Visibility.Collapsed;
        if (other)
        {
            customDelimiter.Focus(FocusState.Programmatic);
            return;
        }
        OptionChanged(true);
    }

    /// Layout changes re-detect names and types; row changes keep the user's choices.
    private void OptionChanged(bool structural)
    {
        if (applying || firstLoad) return;
        if (structural) columnsEdited = false;
        Refresh();
    }

    // MARK: Variables and preview

    private void ReloadVariables()
    {
        variablesList.Children.Clear();
        foreach (var column in columns)
        {
            var row = new Grid { ColumnSpacing = 6 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            var box = new CheckBox { IsChecked = column.Selected, MinWidth = 0, Padding = new Thickness(0) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, $"Import {column.Name}");
            var name = new TextBox { Text = column.Name, FontFamily = mono, FontSize = 12, IsSpellCheckEnabled = false, IsEnabled = column.Selected };
            var type = new ComboBox { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch, IsEnabled = column.Selected };
            foreach (var item in types) type.Items.Add(item);
            type.SelectedItem = types.Contains(column.Type) ? column.Type : null;
            box.Click += (_, _) =>
            {
                column.Selected = box.IsChecked == true;
                name.IsEnabled = type.IsEnabled = column.Selected;
                columnsEdited = true;
                ReloadPreview();
                Refresh();
            };
            void Rename()
            {
                var value = name.Text.Trim();
                if (value.Length == 0 || value == column.Name)
                {
                    name.Text = column.Name;
                    return;
                }
                column.Name = value;
                columnsEdited = true;
                Refresh();
            }
            name.LostFocus += (_, _) => Rename();
            name.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) Rename(); };
            type.SelectionChanged += (_, _) =>
            {
                if (type.SelectedItem is not string value || value == column.Type) return;
                column.Type = value;
                columnsEdited = true;
                Refresh();
            };
            Grid.SetColumn(name, 1);
            Grid.SetColumn(type, 2);
            row.Children.Add(box);
            row.Children.Add(name);
            row.Children.Add(type);
            variablesList.Children.Add(row);
        }
    }

    private void ReloadPreview()
    {
        preview.Children.Clear();
        preview.RowDefinitions.Clear();
        preview.ColumnDefinitions.Clear();
        var width = Math.Max(columns.Count, rows.Count == 0 ? 0 : rows.Max(row => row.Count));
        preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        for (var index = 0; index < width; index++) preview.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
        preview.RowDefinitions.Add(new RowDefinition { Height = new GridLength(22) });
        var line = Theme.Resource("StudioCardBorderBrush");
        for (var index = 0; index < width; index++)
        {
            var name = index < columns.Count ? columns[index].Name : $"Var{index + 1}";
            var type = index < columns.Count ? columns[index].Type : "";
            var title = type.Length == 0 ? name : $"{name}  ·  {type}";
            var header = Cell(title, null, line, bold: true);
            ToolTipService.SetToolTip(header, $"Variable {name} of type {type}");
            Grid.SetColumn(header, index + 1);
            preview.Children.Add(header);
        }
        for (var row = 0; row < rows.Count; row++)
        {
            preview.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) });
            var number = row + 1;
            var isHeader = number == namesLine;
            var isData = number >= dataStart && (dataEnd is null || number <= dataEnd);
            var label = Cell(number.ToString(), null, line, muted: true, right: true);
            Grid.SetRow(label, row + 1);
            preview.Children.Add(label);
            for (var index = 0; index < width; index++)
            {
                var values = rows[row];
                var selected = index < columns.Count && columns[index].Selected;
                Brush? fill = null;
                var muted = false;
                if (isHeader) fill = HeaderBrush;
                else if (!isData || !selected) (fill, muted) = (ExcludedBrush, true);
                else if (invalid.Contains((row, index))) fill = InvalidBrush;
                var cell = Cell(index < values.Count ? values[index] : "", fill, line, bold: isHeader, muted: muted);
                Grid.SetRow(cell, row + 1);
                Grid.SetColumn(cell, index + 1);
                preview.Children.Add(cell);
            }
        }
    }

    private Border Cell(string text, Brush? fill, Brush line, bool bold = false, bool muted = false, bool right = false) => new()
    {
        Background = fill, BorderBrush = line, BorderThickness = new Thickness(0, 0, 1, 1), Padding = new Thickness(4, 0, 4, 0),
        Child = new TextBlock
        {
            Text = text, FontFamily = mono, FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, TextAlignment = right ? TextAlignment.Right : TextAlignment.Left,
            FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = muted ? Theme.Resource("StudioMutedBrush") : Theme.Resource("TextFillColorPrimaryBrush"),
        },
    };

    // MARK: Actions

    private async void Generate(string codeKind, string function, Action<string> completion)
    {
        var options = CurrentOptions();
        options["columns"] = ColumnsJson();
        var reply = await request("import_code", new JsonObject
        {
            ["path"] = path, ["options"] = options, ["output"] = Outputs[Math.Max(0, output.SelectedIndex)].Value,
            ["name"] = variableName.Text, ["kind"] = codeKind, ["function"] = function,
        });
        if (reply.Ok)
        {
            if (reply.Result.Str("source") is { } source) completion(source);
        }
        else
        {
            await Message("Import failed", reply.Message);
        }
    }

    private void ImportSelection() => Generate("script", "importfile", source =>
    {
        onImport(source);
        var target = Outputs[Math.Max(0, output.SelectedIndex)].Value == "columns"
            ? string.Join(", ", columns.Where(column => column.Selected).Select(column => column.Name))
            : variableName.Text;
        status.Text = $"Imported {target} into the workspace.";
    });

    private async void GenerateFunction()
    {
        var field = new TextBox
        {
            Text = "import" + DefaultName(path).ToLowerInvariant(), PlaceholderText = "Function name", MinWidth = 260, IsSpellCheckEnabled = false,
        };
        var panel = new StackPanel { Spacing = 10, MaxWidth = 440 };
        panel.Children.Add(new TextBlock
        {
            Text = $"The function reads other files with the same layout as {Path.GetFileName(path)}. Save it as a .py file "
                   + "of the same name in the active folder or on the search path.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(field);
        var dialog = new ContentDialog
        {
            Title = "Generate Import Function", Content = panel, PrimaryButtonText = "Generate", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = Content.XamlRoot,
            RequestedTheme = ((FrameworkElement)Content).ActualTheme,
        };
        dialog.Opened += (_, _) => field.Focus(FocusState.Programmatic);
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        var name = field.Text.Trim();
        Generate("function", name, source => onFunction(name, source));
    }

    private async Task Message(string title, string text)
    {
        var dialog = new ContentDialog
        {
            Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            CloseButtonText = "OK", XamlRoot = Content.XamlRoot, RequestedTheme = ((FrameworkElement)Content).ActualTheme,
        };
        await dialog.ShowAsync();
    }
}
