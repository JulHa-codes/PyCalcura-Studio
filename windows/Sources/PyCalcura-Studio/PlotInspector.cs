using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace PyCalcuraStudio;

/// PyCalcura Studio's own line color order, shared with the Python renderer (`plot_types.LINE_COLORS`).
public static class CalcuraPalette
{
    public static readonly string[] Hex = ["#2a6fdb", "#e4572e", "#17a398", "#f3a712", "#7a4fbf", "#c6427a", "#4a5568"];
    public static readonly Color[] Colors = [.. Hex.Select(hex => Parse(hex)!.Value)];

    public static Color? Parse(string? hex)
    {
        var text = hex?.Trim().TrimStart('#') ?? "";
        if (text.Length != 6 || !uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)) return null;
        return Color.FromArgb(255, (byte)(value >> 16), (byte)(value >> 8), (byte)value);
    }

    public static string ToHex(Color color) => $"#{color.R:x2}{color.G:x2}{color.B:x2}";
}

/// The object shown in the Attributes panel.
public abstract record PlotSelection
{
    public sealed record Figure : PlotSelection;
    public sealed record Axes(int Panel) : PlotSelection;
    public sealed record Item(int Panel, int Index) : PlotSelection;

    public static readonly PlotSelection Whole = new Figure();
}

/// Number formatting of plot values ("%.0f" for integers, else 5 significant digits).
public static class PlotFormat
{
    public static string Value(double value) =>
        value == Math.Round(value) && Math.Abs(value) < 1e9
            ? value.ToString("0", CultureInfo.InvariantCulture)
            : value.ToString("g5", CultureInfo.InvariantCulture);

    public static double? Parse(string text) =>
        double.TryParse(text.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;
}

/// Lists the axes of a figure and their graphics objects, with visibility check boxes.
public sealed class LayersPanel : Grid
{
    private sealed record Node(PlotSelection Selection, string Title, string Detail, string Glyph, Color? Tint, bool? Visible)
    {
        public List<Node> Children { get; } = [];
    }

    public Action<PlotSelection>? OnSelect;
    public Action<int, int, bool>? OnVisibility;
    private readonly TreeView tree = new() { SelectionMode = TreeViewSelectionMode.Single, CanDragItems = false, AllowDrop = false };
    private readonly Dictionary<PlotSelection, TreeViewNode> nodes = [];
    private bool updating;

    public LayersPanel()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Children.Add(PaneTitle("Layers"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(tree, "Layers");
        // Node contents are elements: show them as they are instead of their type name.
        tree.ItemTemplate = (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(
            "<DataTemplate xmlns=\"http://schemas.microsoft.com/winfx/2006/xaml/presentation\"><TreeViewItem Content=\"{Binding Content}\" /></DataTemplate>");
        SetRow(tree, 1);
        Children.Add(tree);
        tree.ItemInvoked += (_, args) =>
        {
            if (!updating && args.InvokedItem is TreeViewNode { Content: FrameworkElement { Tag: Node node } }) OnSelect?.Invoke(node.Selection);
        };
    }

    public static TextBlock PaneTitle(string text) => new()
    {
        Text = text, FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(10, 8, 10, 4),
    };

    public void Update(JsonObject info)
    {
        var heading = info.Str("heading") ?? "";
        var root = new Node(PlotSelection.Whole, $"Plot {info.Int("figure") ?? 1}", heading, "\uE737", null, null);
        foreach (var panel in info.Objects("panels"))
        {
            var number = panel.Int("panel") ?? 1;
            var spatial = panel.Bool("spatial") ?? false;
            var axes = new Node(new PlotSelection.Axes(number), spatial ? $"Axes {number} (3-D)" : $"Axes {number}",
                                panel.Str("title") ?? "", spatial ? "\uF158" : "\uE9D2", null, null);
            foreach (var item in panel.Objects("items"))
            {
                var index = item.Int("index") ?? 0;
                var kind = item.Str("kind") ?? "Object";
                var name = item.Str("name") ?? "";
                axes.Children.Add(new Node(new PlotSelection.Item(number, index), kind, name.Length == 0 ? $"data{index + 1}" : name,
                                           Glyph(kind), CalcuraPalette.Parse(item.Str("color")), item.Bool("visible") ?? true));
            }
            root.Children.Add(axes);
        }
        updating = true;
        nodes.Clear();
        tree.RootNodes.Clear();
        tree.RootNodes.Add(Make(root));
        updating = false;
    }

    private TreeViewNode Make(Node node)
    {
        var result = new TreeViewNode { Content = Row(node), IsExpanded = true };
        nodes[node.Selection] = result;
        foreach (var child in node.Children) result.Children.Add(Make(child));
        return result;
    }

    private static string Glyph(string kind) => kind switch
    {
        "Line" or "ConstantLine" or "Stair" or "ErrorBar" => "\uE76D",
        "Scatter" => "\uE91F",
        "Bar" or "Histogram" => "\uE9D9",
        "Area" => "\uE9D2",
        "Image" => "\uEB9F",
        "Surface" => "\uF158",
        "Contour" => "\uEA3A",
        _ => "\uEDC6",
    };

    private FrameworkElement Row(Node node)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, Tag = node };
        if (node is { Visible: { } visible, Selection: PlotSelection.Item item })
        {
            var box = new CheckBox { IsChecked = visible, MinWidth = 0, Padding = new Thickness(0), Margin = new Thickness(0, -4, -6, -4) };
            ToolTipService.SetToolTip(box, "Show or hide this object");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, $"Show {node.Detail}");
            box.Click += (_, _) => OnVisibility?.Invoke(item.Panel, item.Index, box.IsChecked == true);
            row.Children.Add(box);
        }
        row.Children.Add(new FontIcon
        {
            Glyph = node.Glyph, FontSize = 13,
            Foreground = node.Tint is { } tint ? new SolidColorBrush(tint) : Theme.Resource("StudioMutedBrush"),
        });
        row.Children.Add(new TextBlock
        {
            Text = node.Title, FontSize = 12,
            FontWeight = node.Children.Count == 0 ? Microsoft.UI.Text.FontWeights.Normal : Microsoft.UI.Text.FontWeights.Medium,
        });
        row.Children.Add(new TextBlock
        {
            Text = node.Detail, FontSize = 11, Foreground = Theme.Resource("StudioMutedBrush"), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        return row;
    }

    public void Select(PlotSelection selection)
    {
        if (!nodes.TryGetValue(selection, out var node)) return;
        updating = true;
        tree.SelectedNode = node;
        updating = false;
    }
}

/// Edits the properties of the selected figure, axes or graphics object. Changes apply when a field is committed.
public sealed class AttributesPanel : Grid
{
    public Action<JsonObject, int?, int?>? OnEdit;
    public Action<PlotSelection>? OnSelect;
    /// The current figure info, for unchecking "Auto" limits.
    public Func<JsonObject?>? Info;
    private readonly StackPanel stack = new() { Spacing = 6, Padding = new Thickness(10, 4, 10, 12) };
    private int? panel;
    private int? item;
    private DispatcherTimer? colorTimer;

    private static readonly (string Title, string Value)[] LineStyles =
        [("Solid  —", "-"), ("Dashed  - -", "--"), ("Dotted  ···", ":"), ("Dash-dot  -·", "-."), ("None", "none")];
    private static readonly (string Title, string Value)[] Markers =
    [
        ("None", "none"), ("Circle  o", "o"), ("Plus  +", "+"), ("Asterisk  *", "*"), ("Point  .", "."),
        ("Cross  x", "x"), ("Square  s", "s"), ("Diamond  d", "d"), ("Triangle up  ^", "^"),
        ("Triangle down  v", "v"), ("Triangle right  >", ">"), ("Triangle left  <", "<"),
        ("Pentagram  p", "p"), ("Hexagram  h", "h"), ("Horizontal line  _", "_"), ("Vertical line  |", "|"),
    ];
    private static readonly string[] Locations =
        ["best", "northeast", "northwest", "southeast", "southwest", "north", "south", "east", "west"];

    public AttributesPanel()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Children.Add(LayersPanel.PaneTitle("Attributes"));
        var scroll = new ScrollViewer { Content = stack };
        SetRow(scroll, 1);
        Children.Add(scroll);
    }

    private void Edit(string key, JsonNode? value) => OnEdit?.Invoke(new JsonObject { [key] = value }, panel, item);

    public void Show(PlotSelection selection, JsonObject info)
    {
        // Keep the field the user is editing; its commit refreshes the inspector.
        if (XamlRoot is not null && Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) is TextBox focused
            && IsDescendant(focused)) return;
        stack.Children.Clear();
        var panels = info.Objects("panels").ToList();
        switch (selection)
        {
            case PlotSelection.Figure:
                panel = null;
                item = null;
                Title($"Plot {info.Int("figure") ?? 1}", "\uE737");
                Group("Plot");
                Text("Title (sgtitle)", "heading", info.Str("heading") ?? "");
                Note("Select an axes or a graphics object in the Layers panel, or click a line in the plot.");
                if (panels.FirstOrDefault()?.Int("panel") is { } first)
                {
                    var button = new Button { Content = $"Edit Axes {first}", FontSize = 12 };
                    button.Click += (_, _) => OnSelect?.Invoke(new PlotSelection.Axes(first));
                    stack.Children.Add(button);
                }
                break;
            case PlotSelection.Axes axes:
                if (panels.FirstOrDefault(entry => entry.Int("panel") == axes.Panel) is not { } axesInfo) return;
                panel = axes.Panel;
                item = null;
                ShowAxes(axesInfo);
                break;
            case PlotSelection.Item entry:
                if (panels.FirstOrDefault(value => value.Int("panel") == entry.Panel) is not { } owner
                    || owner.Objects("items").FirstOrDefault(value => value.Int("index") == entry.Index) is not { } itemInfo) return;
                panel = entry.Panel;
                item = entry.Index;
                ShowItem(itemInfo);
                break;
        }
    }

    private bool IsDescendant(DependencyObject element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current == this) return true;
        }
        return false;
    }

    private static double[]? Doubles(JsonObject data, string key) =>
        data.Arr(key)?.Select(Json.AsDouble).OfType<double>().ToArray();

    private void ShowAxes(JsonObject axes)
    {
        var spatial = axes.Bool("spatial") ?? false;
        Title($"Axes {axes.Int("panel") ?? 1}", spatial ? "\uF158" : "\uE9D2");
        Group("Labels");
        Text("Title", "title", axes.Str("title") ?? "");
        Text("X label", "xlabel", axes.Str("xlabel") ?? "");
        Text("Y label", "ylabel", axes.Str("ylabel") ?? "");
        if (spatial) Text("Z label", "zlabel", axes.Str("zlabel") ?? "");
        if (!spatial)
        {
            Group("Limits");
            Limits("X limits", "xlim", Doubles(axes, "xlim") is { Length: 2 } x ? x : [0, 1], axes.Bool("xlim_auto") ?? true);
            Limits("Y limits", "ylim", Doubles(axes, "ylim") is { Length: 2 } y ? y : [0, 1], axes.Bool("ylim_auto") ?? true);
            Group("Scale");
            Choice("X scale", "xscale", ["linear", "log"], ["Linear", "Logarithmic"], axes.Str("xscale") ?? "linear");
            Choice("Y scale", "yscale", ["linear", "log"], ["Linear", "Logarithmic"], axes.Str("yscale") ?? "linear");
            Group("Ticks");
            NumberList("X ticks", "xticks", Doubles(axes, "xticks"));
            LabelList("X tick labels", "xticklabels", axes.Strings("xticklabels"));
            Number("X tick angle", "xtickangle", axes.Double("xtickangle") ?? 0, "°");
            NumberList("Y ticks", "yticks", Doubles(axes, "yticks"));
            LabelList("Y tick labels", "yticklabels", axes.Strings("yticklabels"));
            Number("Y tick angle", "ytickangle", axes.Double("ytickangle") ?? 0, "°");
        }
        else if (Doubles(axes, "view") is { Length: 2 } view)
        {
            Group("View");
            Number("Azimuth", "view", view[0], "°", value => new JsonArray(value, view[1]));
            Number("Elevation", "view", view[1], "°", value => new JsonArray(view[0], value));
        }
        Group("Appearance");
        Check("Grid", "grid", axes.Bool("grid") ?? false);
        Check("Minor grid", "minor_grid", axes.Bool("minor_grid") ?? false);
        if (!spatial) Check("Box", "box", axes.Bool("box") ?? true);
        Choice("Aspect ratio", "aspect", ["normal", "equal", "square"], ["Normal", "Equal", "Square"], axes.Str("aspect") ?? "normal");
        Check("Colorbar", "colorbar", axes.Bool("colorbar") ?? false);
        Group("Legend");
        Check("Show legend", "legend", axes.Bool("legend") ?? false);
        Choice("Location", "legend_location", Locations,
               [.. Locations.Select(value => char.ToUpperInvariant(value[0]) + value[1..])], axes.Str("legend_location") ?? "best");
    }

    private void ShowItem(JsonObject entry)
    {
        Title(entry.Str("kind") ?? "Object", "\uEDC6");
        Group("Identification");
        Text("Display name", "DisplayName", entry.Str("name") ?? "");
        Check("Visible", "Visible", entry.Bool("visible") ?? true);
        if (entry.Bool("colorable") == true)
        {
            Group("Color");
            ColorRow("Color", CalcuraPalette.Parse(entry.Str("color")) ?? CalcuraPalette.Colors[0]);
        }
        if (entry.Bool("line") == true)
        {
            Group("Line");
            Choice("Line style", "LineStyle", [.. LineStyles.Select(style => style.Value)], [.. LineStyles.Select(style => style.Title)],
                   entry.Str("linestyle") ?? "-");
            Number("Line width", "LineWidth", entry.Double("linewidth") ?? 0.5, "pt");
            Group("Markers");
            Choice("Marker", "Marker", [.. Markers.Select(marker => marker.Value)], [.. Markers.Select(marker => marker.Title)],
                   entry.Str("marker") ?? "none");
            Number("Marker size", "MarkerSize", entry.Double("markersize") ?? 6, "pt");
        }
    }

    // MARK: Rows

    private void Title(string text, string glyph)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(0, 4, 0, 0) };
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 14, Foreground = Theme.Resource("StudioAccentBrush") });
        row.Children.Add(new TextBlock { Text = text, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        stack.Children.Add(row);
    }

    private void Group(string text)
    {
        var row = new Grid { ColumnSpacing = 6, Margin = new Thickness(0, 8, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new TextBlock
        {
            Text = text.ToUpperInvariant(), FontSize = 10, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Theme.Resource("StudioMutedBrush"),
        });
        var line = new Border { Height = 1, Background = Theme.Resource("StudioCardBorderBrush"), VerticalAlignment = VerticalAlignment.Center };
        SetColumn(line, 1);
        row.Children.Add(line);
        stack.Children.Add(row);
    }

    private void Note(string text) => stack.Children.Add(new TextBlock
    {
        Text = text, FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Theme.Resource("StudioMutedBrush"),
    });

    private void Row(string label, FrameworkElement control)
    {
        var row = new Grid { ColumnSpacing = 6 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(new TextBlock
        {
            Text = label, FontSize = 11, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Foreground = Theme.Resource("StudioMutedBrush"), TextWrapping = TextWrapping.Wrap,
        });
        SetColumn(control, 1);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, label);
        row.Children.Add(control);
        stack.Children.Add(row);
    }

    /// A text field that commits on Enter or when it loses focus; `commit` returns false for invalid input.
    private TextBox Field(string value, string placeholder, Func<string, bool> commit, double width = double.NaN)
    {
        var field = new TextBox { Text = value, PlaceholderText = placeholder, FontSize = 12, Width = width, IsSpellCheckEnabled = false, MinWidth = 0 };
        var committed = value;
        void Commit()
        {
            if (field.Text == committed) return;
            if (commit(field.Text)) committed = field.Text;
        }
        field.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            Commit();
            e.Handled = true;
        };
        field.LostFocus += (_, _) => Commit();
        return field;
    }

    private void Text(string label, string key, string value) => Row(label, Field(value, "", text =>
    {
        Edit(key, text);
        return true;
    }));

    private void Number(string label, string key, double value, string suffix, Func<double, JsonNode>? custom = null)
    {
        var input = Field(PlotFormat.Value(value), "", text =>
        {
            if (PlotFormat.Parse(text) is not { } number) return false;
            Edit(key, custom is null ? number : custom(number));
            return true;
        }, 72);
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        line.Children.Add(input);
        line.Children.Add(new TextBlock { Text = suffix, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Foreground = Theme.Resource("StudioMutedBrush") });
        Row(label, line);
    }

    private void NumberList(string label, string key, double[]? values) =>
        Row(label, Field(values is null ? "" : string.Join(", ", values.Select(PlotFormat.Value)), "auto", text =>
        {
            var parts = text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                Edit(key, "auto");
                return true;
            }
            var numbers = parts.Select(part => double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : (double?)null).ToList();
            if (numbers.Any(number => number is null)) return false;
            Edit(key, new JsonArray([.. numbers.Select(number => (JsonNode?)number!.Value)]));
            return true;
        }));

    private void LabelList(string label, string key, IReadOnlyList<string>? values) =>
        Row(label, Field(values is null ? "" : string.Join("; ", values), "auto (separate with ;)", text =>
        {
            var trimmed = text.Trim();
            Edit(key, trimmed.Length == 0 ? "auto"
                : new JsonArray([.. trimmed.Split(';').Select(part => (JsonNode?)part.Trim())]));
            return true;
        }));

    private void Limits(string label, string key, double[] values, bool automatic)
    {
        var low = Math.Min(values[0], values[1]);
        var high = Math.Max(values[0], values[1]);
        bool Commit(string? lowText, string? highText)
        {
            var lo = lowText is null ? low : PlotFormat.Parse(lowText) ?? low;
            var hi = highText is null ? high : PlotFormat.Parse(highText) ?? high;
            if (lo == low && hi == high) return false;
            Edit(key, new JsonArray(lo, hi));
            return true;
        }
        var lowField = Field(PlotFormat.Value(low), "", text => Commit(text, null), 64);
        var highField = Field(PlotFormat.Value(high), "", text => Commit(null, text), 64);
        if (automatic)
        {
            lowField.Foreground = highField.Foreground = Theme.Resource("StudioMutedBrush");
        }
        var auto = new CheckBox { Content = "Auto", IsChecked = automatic, FontSize = 11, MinWidth = 0 };
        ToolTipService.SetToolTip(auto, "Use automatic limits");
        auto.Click += (_, _) =>
        {
            if (auto.IsChecked == true)
            {
                Edit(key, "auto");
                return;
            }
            // Unchecking keeps the current limits as manual limits.
            var axes = Info?.Invoke()?.Objects("panels").FirstOrDefault(entry => entry.Int("panel") == panel);
            if (axes is not null && Doubles(axes, key) is { Length: 2 } current)
            {
                OnEdit?.Invoke(new JsonObject { [key] = new JsonArray(Math.Min(current[0], current[1]), Math.Max(current[0], current[1])) }, panel, null);
            }
        };
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        line.Children.Add(lowField);
        line.Children.Add(new TextBlock { Text = "–", VerticalAlignment = VerticalAlignment.Center });
        line.Children.Add(highField);
        line.Children.Add(auto);
        Row(label, line);
    }

    private void Check(string label, string key, bool value)
    {
        var box = new CheckBox { IsChecked = value, MinWidth = 0 };
        box.Click += (_, _) => Edit(key, box.IsChecked == true);
        Row(label, box);
    }

    private void Choice(string label, string key, string[] values, string[] titles, string current)
    {
        var combo = new ComboBox { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Stretch };
        foreach (var title in titles) combo.Items.Add(title);
        combo.SelectedIndex = Array.IndexOf(values, current);
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedIndex >= 0 && combo.SelectedIndex < values.Length && values[combo.SelectedIndex] != current)
            {
                Edit(key, values[combo.SelectedIndex]);
            }
        };
        Row(label, combo);
    }

    private void ColorRow(string label, Color color)
    {
        var picker = new ColorPicker
        {
            Color = color, IsAlphaEnabled = false, IsMoreButtonVisible = false, IsColorSliderVisible = true,
            IsHexInputVisible = true, ColorSpectrumShape = ColorSpectrumShape.Box,
        };
        picker.ColorChanged += (_, args) =>
        {
            // The picker sends continuous changes; apply the last one.
            colorTimer?.Stop();
            colorTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            var hex = CalcuraPalette.ToHex(args.NewColor);
            colorTimer.Tick += (timer, _) =>
            {
                ((DispatcherTimer)timer!).Stop();
                Edit("Color", hex);
            };
            colorTimer.Start();
        };
        var well = new Button
        {
            Width = 44, Height = 22, Padding = new Thickness(0), Background = new SolidColorBrush(color),
            Flyout = new Flyout { Content = picker },
        };
        ToolTipService.SetToolTip(well, "Choose a color");
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        swatches.Children.Add(well);
        // PyCalcura Studio line color order for quick choices.
        foreach (var hex in CalcuraPalette.Hex.Append("#000000"))
        {
            var swatch = new Button
            {
                Width = 16, Height = 16, MinWidth = 0, MinHeight = 0, Padding = new Thickness(0), CornerRadius = new CornerRadius(3),
                Background = new SolidColorBrush(CalcuraPalette.Parse(hex)!.Value), BorderThickness = new Thickness(0.5),
                BorderBrush = Theme.Resource("StudioCardBorderBrush"), VerticalAlignment = VerticalAlignment.Center,
            };
            ToolTipService.SetToolTip(swatch, hex);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(swatch, hex);
            swatch.Click += (_, _) => Edit("Color", hex);
            swatches.Children.Add(swatch);
        }
        Row(label, swatches);
    }
}
