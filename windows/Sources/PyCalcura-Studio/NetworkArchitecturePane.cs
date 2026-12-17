using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;

namespace PyCalcuraStudio;

// Network Lab, Architecture step (NetworkArchitecturePane.swift): layer library (drag source), the network canvas and the
// layer inspector.

/// Layer library grouped by category, with search; rows drag onto the canvas with `NetworkCanvas.LayerTypeProperty`.
public sealed class NetworkLibraryView : Grid
{
    /// Double click on a layer.
    public Action<string>? OnInsert { get; set; }
    private NetworkLayerCatalog catalog = NetworkLayerCatalog.Builtin;
    private readonly TextBox search = new() { PlaceholderText = "Search layers", FontSize = 12 };
    private readonly StackPanel list = new() { Spacing = 1, Padding = new Thickness(6, 0, 6, 10) };

    public NetworkLibraryView()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var title = StudioUI.Caption("Layers", NetworkGlyphs.Library);
        title.Margin = new Thickness(12, 10, 8, 8);
        Children.Add(title);
        search.Margin = new Thickness(8, 0, 8, 6);
        AutomationProperties.SetName(search, "Search layers");
        search.TextChanged += (_, _) => Rebuild();
        SetRow(search, 1);
        Children.Add(search);
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        AutomationProperties.SetName(list, "Layer library");
        SetRow(scroll, 2);
        Children.Add(scroll);
        ActualThemeChanged += (_, _) => Rebuild();
        Rebuild();
    }

    public NetworkLayerCatalog Catalog
    {
        get => catalog;
        set
        {
            if (ReferenceEquals(catalog, value)) return;
            catalog = value;
            Rebuild();
        }
    }

    /// The layer types shown (after the search filter), in order.
    public List<string> ShownTypes { get; } = [];

    private void Rebuild()
    {
        var query = search.Text.Trim().ToLowerInvariant();
        list.Children.Clear();
        ShownTypes.Clear();
        foreach (var category in catalog.Categories)
        {
            var layers = catalog.Layers.Where(layer => layer.Category == category
                                                       && (query.Length == 0 || layer.Type.ToLowerInvariant().Contains(query)
                                                           || layer.Label.ToLowerInvariant().Contains(query)
                                                           || category.ToLowerInvariant().Contains(query)
                                                           || layer.Help.ToLowerInvariant().Contains(query))).ToList();
            if (layers.Count == 0) continue;
            var tint = Theme.Category(category);
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(6, 8, 0, 3) };
            header.Children.Add(new TextBlock
            {
                Text = category.ToUpperInvariant(), FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = tint.Brush, CharacterSpacing = 70,
            });
            header.Children.Add(new TextBlock
            {
                Text = layers.Count.ToString(CultureInfo.InvariantCulture), FontSize = 10, FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Muted.Brush, FontFamily = StudioUI.Mono, VerticalAlignment = VerticalAlignment.Center,
            });
            list.Children.Add(header);
            foreach (var layer in layers)
            {
                list.Children.Add(Row(layer, tint));
                ShownTypes.Add(layer.Type);
            }
        }
    }

    private Border Row(NetworkLayerSpec layer, Theme.Pair tint)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        row.Children.Add(new FontIcon { Glyph = NetworkGlyphs.For(layer.Type, layer.Category), FontSize = 12.5, Foreground = tint.Brush, Width = 18 });
        row.Children.Add(new TextBlock { Text = layer.Label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var item = new Border
        {
            Child = row, Padding = new Thickness(8, 4, 6, 4), CornerRadius = new CornerRadius(5), Background = Theme.Transparent, CanDrag = true,
            MinHeight = 26,
        };
        var props = string.Join(", ", layer.Props.Select(prop => prop.Str("label")).OfType<string>());
        ToolTipService.SetToolTip(item, layer.Help.Length == 0 ? layer.Label : layer.Help + (props.Length == 0 ? "" : $"\n\nProperties: {props}"));
        AutomationProperties.SetName(item, $"{layer.Label}, {layer.Category}");
        item.PointerEntered += (_, _) => item.Background = Theme.Resource("StudioAccentSoftBrush");
        item.PointerExited += (_, _) => item.Background = Theme.Transparent;
        item.DragStarting += (_, args) =>
        {
            args.Data.Properties[NetworkCanvas.LayerTypeProperty] = layer.Type;
            args.Data.SetText(layer.Type);
            args.Data.RequestedOperation = DataPackageOperation.Copy;
        };
        item.DoubleTapped += (_, _) => OnInsert?.Invoke(layer.Type);
        return item;
    }
}

/// Hosts a PropertyForm: a new schema rebuilds the form, the same schema only updates the values (NetworkFormSlot on
/// macOS).
public sealed class NetworkFormSlot : Grid
{
    public Action<string, JsonNode?>? OnChange { get; set; }
    public PropertyForm Form { get; } = new();
    private string signature = "";

    public NetworkFormSlot(double labelWidth = 120)
    {
        Form.LabelWidth = labelWidth;
        Form.OnChange = (name, value) => OnChange?.Invoke(name, value);
        Children.Add(Form);
    }

    public void Show(IReadOnlyList<JsonObject> schema, IReadOnlyDictionary<string, JsonNode?> values)
    {
        var key = string.Join(";", schema.Select(entry => $"{entry.Str("name")}|{entry.Str("kind")}|{StudioJson.Canonical(entry["choices"])}"));
        if (key == signature)
        {
            var complete = new Dictionary<string, JsonNode?>();
            foreach (var entry in schema)
            {
                if (entry.Str("name") is not { } name) continue;
                complete[name] = values.TryGetValue(name, out var value) ? value : entry["default"]?.DeepClone();
            }
            Form.SetValues(complete);
            return;
        }
        Form.Rebuild(schema, values);
        signature = key;
    }

    /// Values of a JSON object as a dictionary (for `Show`).
    public static Dictionary<string, JsonNode?> Values(JsonObject? values) =>
        values?.ToDictionary(pair => pair.Key, pair => pair.Value?.DeepClone()) ?? [];
}

/// Property mask of the selected layer (name, props from the catalog schema), its shape and help; the network summary
/// when nothing is selected.
public sealed class NetworkInspectorView : Grid
{
    /// Rename request; returns a problem description or null.
    public Func<string, string, string?>? OnRename { get; set; }
    public Action<string, string, JsonNode?>? OnProp { get; set; }
    public Action<NetworkEdge>? OnDeleteEdge { get; set; }
    private readonly FontIcon icon = new() { FontSize = 18, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock titleLabel = StudioUI.Label("", 13, FontWeights.SemiBold);
    private readonly TextBlock typeLabel = StudioUI.Label("", 11, foreground: StudioUI.Muted);
    private readonly TextBox nameField = StudioUI.Field("name");
    private readonly Grid nameRow;
    private readonly NetworkFormSlot form = new(104);
    private readonly TextBlock shapeLabel = new() { FontSize = 11, FontFamily = StudioUI.Mono, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock errorLabel = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly TextBlock helpLabel = new() { FontSize = 11.5, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
    private readonly Button deleteEdge;
    private string? nodeId;
    private NetworkEdge? edge;
    private const string NameTip = "Python name of the layer in the generated code";

    public NetworkInspectorView()
    {
        var titles = StudioUI.Column([titleLabel, typeLabel], 1);
        var header = StudioUI.Row([icon, titles], 9);
        var nameLabel = StudioUI.Label("Name", 11.5, foreground: StudioUI.Muted);
        nameLabel.Width = 104;
        nameLabel.TextAlignment = TextAlignment.Right;
        nameField.FontSize = 12;
        AutomationProperties.SetName(nameField, "Layer name");
        ToolTipService.SetToolTip(nameField, NameTip);
        nameField.LostFocus += (_, _) => NameEditingEnded();
        nameField.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            NameEditingEnded();
            args.Handled = true;
        };
        nameRow = new Grid { ColumnSpacing = 10 };
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
        nameRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        nameRow.Children.Add(nameLabel);
        SetColumn(nameField, 1);
        nameRow.Children.Add(nameField);
        form.OnChange = (name, value) =>
        {
            if (nodeId is { } id) OnProp?.Invoke(id, name, value);
        };
        deleteEdge = StudioUI.SmallButton("Delete Connection", () =>
        {
            if (edge is { } item) OnDeleteEdge?.Invoke(item);
        });
        var stack = new StackPanel { Spacing = 12, Padding = new Thickness(12) };
        foreach (var view in new FrameworkElement[] { header, nameRow, form, shapeLabel, errorLabel, helpLabel, deleteEdge }) stack.Children.Add(view);
        header.Margin = new Thickness(0, 0, 0, 4);
        Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        ApplyColors();
        ActualThemeChanged += (_, _) => ApplyColors();
    }

    private void ApplyColors()
    {
        shapeLabel.Foreground = Theme.Text.Brush;
        errorLabel.Foreground = Theme.Danger.Brush;
        helpLabel.Foreground = Theme.Muted.Brush;
    }

    /// The property form (read by the smoke test).
    public PropertyForm PropertyForm => form.Form;

    /// Shows a node, an edge or (both null) the network summary. `rebuild` false keeps the form (while typing).
    public void Show(NetworkNode? node, NetworkEdge? edge, NetworkDocument document, NetworkCheck? check, bool rebuild = true)
    {
        var previous = nodeId;
        nodeId = node?.Id;
        this.edge = node is null ? edge : null;
        deleteEdge.Visibility = StudioUI.Visible(this.edge is not null);
        if (node is not null)
        {
            var spec = document.Catalog.Spec(node.Type);
            var category = spec?.Category ?? "";
            icon.Glyph = NetworkGlyphs.For(node.Type, category);
            icon.Foreground = Theme.Category(category).Brush;
            titleLabel.Text = spec?.Label ?? node.Type;
            typeLabel.Text = $"{(spec?.Category ?? "Layer")} · {node.Type}";
            nameRow.Visibility = Visibility.Visible;
            if (nameField.FocusState == FocusState.Unfocused || previous != node.Id)
            {
                nameField.Text = node.Name;
                nameField.Foreground = Theme.Text.Brush;
                ToolTipService.SetToolTip(nameField, NameTip);
            }
            form.Visibility = Visibility.Visible;
            if (rebuild || previous != node.Id) form.Show(spec?.Props ?? [], node.Props);
            var info = check?.Nodes.GetValueOrDefault(node.Id);
            var lines = new List<string>();
            if (info?.ShapeText is { } shape) lines.Add($"Output shape   {shape}");
            if (info is not null) lines.Add($"Parameters     {info.Params}");
            var incoming = document.Incoming(node.Id).Select(item => document.Node(item.From)?.Name).OfType<string>().ToList();
            if (incoming.Count > 0) lines.Add($"Inputs         {string.Join(", ", incoming)}");
            shapeLabel.Text = lines.Count == 0 ? (check is null ? "Shapes appear after the network is checked." : "") : string.Join("\n", lines);
            shapeLabel.Visibility = StudioUI.Visible(shapeLabel.Text.Length > 0);
            var errors = new List<string?> { info?.Error };
            errors.AddRange(check?.Diagnostics.Where(item => item.Node == node.Id).Select(item => item.Message) ?? []);
            var unique = errors.OfType<string>().Distinct().ToList();
            errorLabel.Text = string.Join("\n", unique.Select(message => "⚠ " + message));
            errorLabel.Visibility = StudioUI.Visible(unique.Count > 0);
            helpLabel.Text = spec?.Help ?? "";
            if ((spec?.Props.Count ?? 0) == 0 && !document.Catalog.Loaded) helpLabel.Text = "The layer library is loading; properties appear when Python is ready.";
            helpLabel.Visibility = StudioUI.Visible(helpLabel.Text.Length > 0);
            return;
        }
        nameRow.Visibility = Visibility.Collapsed;
        form.Visibility = Visibility.Collapsed;
        icon.Foreground = Theme.Accent.Brush;
        if (this.edge is { } selected && document.Node(selected.From) is { } from && document.Node(selected.To) is { } to)
        {
            icon.Glyph = NetworkGlyphs.Connection;
            titleLabel.Text = "Connection";
            typeLabel.Text = $"{from.Name} → {to.Name}";
            var merge = document.Catalog.Ports(to.Type).Inputs == NetworkLayerSpec.Many;
            var lines = new List<string>();
            if (merge) lines.Add($"Input {selected.Port + 1} of {to.Name}");
            if (check?.Nodes.GetValueOrDefault(from.Id)?.ShapeText is { } shape) lines.Add($"Carries        {shape}");
            shapeLabel.Text = string.Join("\n", lines);
            shapeLabel.Visibility = StudioUI.Visible(lines.Count > 0);
            errorLabel.Visibility = Visibility.Collapsed;
            helpLabel.Text = "Drag from an output port to another layer to add connections. Merge layers (Add, Multiply, Concatenate) take "
                             + "several inputs in the order they were connected.";
            helpLabel.Visibility = Visibility.Visible;
            return;
        }
        icon.Glyph = NetworkGlyphs.Architecture;
        titleLabel.Text = document.Name;
        typeLabel.Text = $"{document.Nodes.Count} layers · {document.Edges.Count} connections";
        var summary = new List<string>();
        if (check is not null)
        {
            summary.Add($"Parameters     {check.TotalParams}");
            if (check.FlopsPerSample > 0) summary.Add($"Operations     {NetworkCheck.FlopsText(check.FlopsPerSample)} per sample");
        }
        shapeLabel.Text = string.Join("\n", summary);
        shapeLabel.Visibility = StudioUI.Visible(summary.Count > 0);
        var problems = check?.Diagnostics.Select(item =>
        {
            var name = item.Node is { } id ? document.Node(id)?.Name : null;
            return "⚠ " + (name is null ? "" : $"{name}: ") + item.Message;
        }).ToList() ?? [];
        errorLabel.Text = string.Join("\n", problems);
        errorLabel.Visibility = StudioUI.Visible(problems.Count > 0);
        helpLabel.Text = "Drag layers from the library onto the canvas, or double-click a layer to add it below the selection. Connect "
                         + "layers by dragging from the port at the bottom of a layer to another layer. Select a layer to edit its properties.";
        helpLabel.Visibility = Visibility.Visible;
    }

    public void FocusName()
    {
        if (nameRow.Visibility != Visibility.Visible) return;
        nameField.Focus(FocusState.Programmatic);
        nameField.SelectAll();
    }

    private void NameEditingEnded()
    {
        if (nodeId is not { } id) return;
        var text = nameField.Text.Trim();
        if (OnRename?.Invoke(id, text) is { } problem)
        {
            nameField.Foreground = Theme.Danger.Brush;
            ToolTipService.SetToolTip(nameField, problem);
        }
        else
        {
            nameField.Foreground = Theme.Text.Brush;
            ToolTipService.SetToolTip(nameField, NameTip);
        }
    }
}

/// Library | canvas | inspector.
public sealed class NetworkArchitecturePane : Grid
{
    public NetworkLibraryView Library { get; } = new();
    public NetworkCanvas Canvas { get; } = new();
    public ScrollViewer Scroll { get; } = new()
    {
        ZoomMode = ZoomMode.Enabled, MinZoomFactor = 0.3f, MaxZoomFactor = 3, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Enabled,
    };
    public NetworkInspectorView Inspector { get; } = new();
    private readonly TextBlock zoomLabel = StudioUI.Label("100 %", 10.5, FontWeights.SemiBold, StudioUI.Muted, mono: true);

    public NetworkArchitecturePane()
    {
        Scroll.Content = Canvas;
        Scroll.ViewChanged += (_, _) => UpdateZoomLabel();
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210), MinWidth = 170 });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 320 });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290), MinWidth = 240 });
        var left = new Border { Background = Theme.Resource("StudioCardHeaderBrush"), Child = Library };
        Children.Add(left);
        var line1 = StudioUI.Line(vertical: true);
        line1.VerticalAlignment = VerticalAlignment.Stretch;
        line1.Height = double.NaN;
        SetColumn(line1, 1);
        Children.Add(line1);

        var zoomOut = StudioUI.IconButton(NetworkGlyphs.ZoomOut, "Zoom out (Ctrl+−)", ZoomOut);
        var zoomIn = StudioUI.IconButton(NetworkGlyphs.ZoomIn, "Zoom in (Ctrl++)", ZoomIn);
        var fit = StudioUI.IconButton(NetworkGlyphs.Fit, "Fit network (Ctrl+0)", ZoomToFit);
        var zoomBar = new Border
        {
            Style = (Style)Application.Current.Resources["StudioCardStyle"], Padding = new Thickness(6, 3, 6, 3),
            Child = StudioUI.Row([zoomOut, zoomLabel, zoomIn, fit], 4), HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 12, 12),
        };
        var center = new Grid();
        center.Children.Add(Scroll);
        center.Children.Add(zoomBar);
        SetColumn(center, 2);
        Children.Add(center);
        var line2 = StudioUI.Line(vertical: true);
        line2.VerticalAlignment = VerticalAlignment.Stretch;
        line2.Height = double.NaN;
        SetColumn(line2, 3);
        Children.Add(line2);
        var right = new Grid { Background = Theme.Resource("StudioCardBrush") };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var caption = StudioUI.Caption("Inspector", NetworkGlyphs.Inspector);
        caption.Margin = new Thickness(12, 10, 12, 2);
        right.Children.Add(caption);
        SetRow(Inspector, 1);
        right.Children.Add(Inspector);
        SetColumn(right, 4);
        Children.Add(right);
    }

    /// Visible part of the canvas in canvas coordinates, and the zoom factor.
    public (Rect Visible, double Zoom) Viewport
    {
        get
        {
            var zoom = Math.Max(Scroll.ZoomFactor, 0.01);
            return (new Rect(Scroll.HorizontalOffset / zoom, Scroll.VerticalOffset / zoom, Math.Max(0, Scroll.ViewportWidth / zoom),
                             Math.Max(0, Scroll.ViewportHeight / zoom)), zoom);
        }
    }

    public void ScrollTo(double x, double y)
    {
        var zoom = Scroll.ZoomFactor;
        Scroll.ChangeView(x * zoom, y * zoom, null, true);
    }

    private void ZoomTo(double factor, Point center)
    {
        var zoom = (float)Math.Clamp(factor, 0.3, 3);
        Scroll.ChangeView(Math.Max(0, center.X * zoom - Scroll.ViewportWidth / 2), Math.Max(0, center.Y * zoom - Scroll.ViewportHeight / 2), zoom);
    }

    private Point ViewCenter
    {
        get
        {
            var (visible, _) = Viewport;
            return new Point(visible.X + visible.Width / 2, visible.Y + visible.Height / 2);
        }
    }

    public void ZoomIn() => ZoomTo(Scroll.ZoomFactor * 1.25, ViewCenter);
    public void ZoomOut() => ZoomTo(Scroll.ZoomFactor / 1.25, ViewCenter);

    public void ZoomToFit()
    {
        if (Canvas.ContentBounds is not { } content || Scroll.ViewportWidth <= 0)
        {
            Scroll.ChangeView(0, 0, 1);
            return;
        }
        var padded = new Rect(content.X - 50, content.Y - 50, content.Width + 100, content.Height + 100);
        var factor = Math.Min(Scroll.ViewportWidth / Math.Max(padded.Width, 1), Scroll.ViewportHeight / Math.Max(padded.Height, 1));
        ZoomTo(Math.Min(factor, 1.2), new Point(padded.X + padded.Width / 2, padded.Y + padded.Height / 2));
    }

    private void UpdateZoomLabel() =>
        zoomLabel.Text = (Scroll.ZoomFactor * 100).ToString("F0", CultureInfo.InvariantCulture) + " %";
}
