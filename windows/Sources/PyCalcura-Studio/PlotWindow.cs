using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Foundation;
using Windows.System;

namespace PyCalcuraStudio;

/// One figure (the counterpart of PlotWindowController): the chart with zoom, pan, value labels, crosshair and 3-D
/// rotation, the layers and attributes sidebars, and export through `exportgraphics`.
public sealed class PlotWindow : Window
{
    private readonly int id;
    private readonly IdeRequest request;
    private readonly Action onClose;
    private readonly Action<string>? onCommand;
    private readonly ChartView chart = new();
    private readonly TextBlock status = new() { FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock coordinates = new() { FontSize = 11, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Cascadia Mono, Consolas") };
    private readonly Dictionary<PlotMode, ToggleButton> modeButtons = [];
    private readonly ToggleButton layersButton = new();
    private readonly ToggleButton attributesButton = new();
    private readonly LayersPanel layersPanel = new();
    private readonly AttributesPanel attributesPanel = new();
    private readonly Grid split = new();
    private readonly DispatcherTimer resizeTimer = new() { Interval = TimeSpan.FromMilliseconds(75) };
    private int? revision;
    private bool requestInFlight;
    private bool refreshPending;
    private bool suppressClose;
    private readonly Dictionary<int, AxesView> views = [];
    private PlotMode? mode;
    private JsonObject? info;
    private bool infoLoading;
    private readonly List<Action<JsonObject>> infoCallbacks = [];
    private PlotSelection selection = PlotSelection.Whole;
    private (int Panel, Point Start, (double Azimuth, double Elevation) View)? rotation;
    private bool rotationInFlight;
    private (int Panel, double Azimuth, double Elevation)? pendingRotation;
    private bool updatingModes;

    public JsonObject? Info => info;

    public PlotWindow(int id, IdeRequest request, Action onClose, Action<string>? onFirstDraw = null, Action<string>? onCommand = null)
    {
        this.id = id;
        this.request = request;
        this.onClose = onClose;
        this.onCommand = onCommand;
        WindowSupport.Prepare(this, $"Plot {id}", 760, 540, 420, 300, cascade: id);
        chart.Controller = this;
        chart.OnFirstDraw = title => onFirstDraw?.Invoke(title);
        layersPanel.OnSelect = Select;
        layersPanel.OnVisibility = (panel, item, visible) => Edit(new JsonObject { ["Visible"] = visible }, panel, item);
        attributesPanel.OnEdit = Edit;
        attributesPanel.OnSelect = value =>
        {
            Select(value);
            layersPanel.Select(value);
        };
        attributesPanel.Info = () => info;
        Build();
        UpdateStatus();
        resizeTimer.Tick += (_, _) =>
        {
            resizeTimer.Stop();
            UpdatePlot();
        };
        chart.SizeChanged += (_, _) =>
        {
            resizeTimer.Stop();
            resizeTimer.Start();
        };
        Closed += (_, _) =>
        {
            resizeTimer.Stop();
            if (!suppressClose) this.onClose();
            suppressClose = true;
        };
    }

    // MARK: Layout

    private void Build()
    {
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Padding = new Thickness(8, 6, 8, 6) };
        ToggleButton Toggle(ToggleButton button, string glyph, string label, Action action)
        {
            button.Content = new FontIcon { Glyph = glyph, FontSize = 15 };
            button.Padding = new Thickness(8, 5, 8, 5);
            ToolTipService.SetToolTip(button, label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            button.Click += (_, _) => action();
            return button;
        }
        Button Plain(string glyph, string label, Action action)
        {
            var button = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 15 }, Padding = new Thickness(8, 5, 8, 5) };
            ToolTipService.SetToolTip(button, label);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, label);
            button.Click += (_, _) => action();
            return button;
        }
        FrameworkElement Space() => new Border { Width = 10 };
        toolbar.Children.Add(Toggle(layersButton, "\uE8A0", "Layers", ToggleLayers));
        toolbar.Children.Add(Plain("\uEDE1", "Export", Export));
        toolbar.Children.Add(Space());
        foreach (var value in PlotModes.All)
        {
            var button = new ToggleButton();
            Toggle(button, value.Glyph(), value.Title(), () =>
            {
                if (!updatingModes) SetMode(mode == value ? null : value);
            });
            modeButtons[value] = button;
            toolbar.Children.Add(button);
        }
        toolbar.Children.Add(Plain("\uE72C", "Restore View", RestoreView));
        toolbar.Children.Add(Space());
        toolbar.Children.Add(Plain("\uE8FD", "Legend", () => ToggleAxesFlag("legend")));
        toolbar.Children.Add(Plain("\uE80A", "Grid", () => ToggleAxesFlag("grid")));
        toolbar.Children.Add(Plain("\uE790", "Colorbar", () => ToggleAxesFlag("colorbar")));
        var header = new Grid();
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new ScrollViewer
        {
            Content = toolbar, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Enabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollMode = ScrollMode.Disabled,
        });
        var right = Toggle(attributesButton, "\uE8A0", "Attributes", ToggleAttributes);
        right.Margin = new Thickness(4, 6, 8, 6);
        Grid.SetColumn(right, 1);
        header.Children.Add(right);

        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0), MinWidth = 0, MaxWidth = 420 });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 200 });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0) });
        split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0), MinWidth = 0, MaxWidth = 520 });
        var leftSplitter = new Splitter();
        var rightSplitter = new Splitter();
        Grid.SetColumn(leftSplitter, 1);
        Grid.SetColumn(chart, 2);
        Grid.SetColumn(rightSplitter, 3);
        Grid.SetColumn(attributesPanel, 4);
        layersPanel.Visibility = Visibility.Collapsed;
        attributesPanel.Visibility = Visibility.Collapsed;
        leftSplitter.Visibility = Visibility.Collapsed;
        rightSplitter.Visibility = Visibility.Collapsed;
        split.Children.Add(layersPanel);
        split.Children.Add(leftSplitter);
        split.Children.Add(chart);
        split.Children.Add(rightSplitter);
        split.Children.Add(attributesPanel);

        status.Foreground = Theme.Resource("StudioMutedBrush");
        coordinates.Foreground = Theme.Resource("StudioMutedBrush");
        var bar = new Grid { Padding = new Thickness(10, 3, 10, 4), ColumnSpacing = 10 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(status);
        Grid.SetColumn(coordinates, 1);
        bar.Children.Add(coordinates);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(header);
        Grid.SetRow(split, 1);
        root.Children.Add(split);
        Grid.SetRow(bar, 2);
        root.Children.Add(bar);
        Content = root;

        void Accelerator(VirtualKey key, VirtualKeyModifiers modifiers, Action action)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) =>
            {
                action();
                args.Handled = true;
            };
            root.KeyboardAccelerators.Add(accelerator);
        }
        Accelerator(VirtualKey.S, VirtualKeyModifiers.Control, Export);
        Accelerator(VirtualKey.C, VirtualKeyModifiers.Control, chart.CopyFigure);
        Accelerator(VirtualKey.Number0, VirtualKeyModifiers.Control, RestoreView);
        Accelerator(VirtualKey.W, VirtualKeyModifiers.Control, Close);
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }

    // MARK: Toolbar

    public void SetMode(PlotMode? value)
    {
        mode = value;
        updatingModes = true;
        foreach (var (key, button) in modeButtons) button.IsChecked = key == value;
        updatingModes = false;
        chart.Mode = value;
        if (value == PlotMode.Rotate) LoadInfo(false, _ => { });
        UpdateStatus();
    }

    private void UpdateStatus(string? message = null) =>
        status.Text = message ?? (mode is { } current ? current.Hint()
            : "Scroll to zoom · double-click to restore the view · choose a tool in the toolbar");

    public void RestoreView()
    {
        if (views.Count == 0) return;
        views.Clear();
        UpdatePlot();
    }

    public void ToggleAxesFlag(string key) => LoadInfo(false, values =>
    {
        if (CurrentPanel(values) is not { } panel) return;
        Edit(new JsonObject { [key] = !(panel.Bool(key) ?? false) }, panel.Int("panel"), null);
    });

    public void ToggleLayers() => ToggleSidebar(layersPanel, 0, 210);

    public void ToggleAttributes() => ToggleSidebar(attributesPanel, 4, 290);

    /// Shows or hides a sidebar; the window grows by its width so the plot keeps its size.
    private void ToggleSidebar(FrameworkElement view, int column, double width)
    {
        var showing = view.Visibility == Visibility.Collapsed;
        var definition = split.ColumnDefinitions[column];
        var splitter = split.ColumnDefinitions[column == 0 ? 1 : 3];
        var current = definition.ActualWidth;
        view.Visibility = showing ? Visibility.Visible : Visibility.Collapsed;
        split.Children.OfType<Splitter>().ElementAt(column == 0 ? 0 : 1).Visibility = view.Visibility;
        definition.MinWidth = showing ? (column == 0 ? 160 : 240) : 0;
        definition.Width = new GridLength(showing ? width : 0);
        splitter.Width = new GridLength(showing ? 6 : 0);
        (column == 0 ? layersButton : attributesButton).IsChecked = showing;
        var scale = WindowSupport.Scale(this);
        var delta = (int)((showing ? width + 6 : -(current + 6)) * scale);
        var position = AppWindow.Position;
        var size = AppWindow.Size;
        var area = Microsoft.UI.Windowing.DisplayArea.GetFromWindowId(AppWindow.Id, Microsoft.UI.Windowing.DisplayAreaFallback.Nearest).WorkArea;
        var newWidth = Math.Min(area.Width, Math.Max(1, size.Width + delta));
        var x = column == 0 ? position.X - (newWidth - size.Width) : position.X;
        x = Math.Clamp(x, area.X, Math.Max(area.X, area.X + area.Width - newWidth));
        if (AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Maximized })
        {
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(x, position.Y, newWidth, size.Height));
        }
        if (showing) LoadInfo(false, _ => { });
    }

    public void Export()
    {
        var path = FileDialogs.SaveFile(WinRT.Interop.WindowNative.GetWindowHandle(this), null, $"Plot {id}.png",
            [new FileDialogs.Filter("PNG image", "png"), new FileDialogs.Filter("PDF document", "pdf"), new FileDialogs.Filter("SVG image", "svg")],
            "Export the plot as PNG, PDF or SVG using its full data");
        if (path is null) return;
        var escaped = path.Replace('\\', '/').Replace("'", "\\'");
        onCommand?.Invoke($"exportgraphics({id}, '{escaped}')");
    }

    // MARK: Figure info, selection and editing

    private JsonObject? CurrentPanel(JsonObject values)
    {
        var panels = values.Objects("panels").ToList();
        var wanted = selection switch
        {
            PlotSelection.Axes axes => axes.Panel,
            PlotSelection.Item item => item.Panel,
            _ => (int?)null,
        };
        if (wanted is { } number && panels.FirstOrDefault(entry => entry.Int("panel") == number) is { } match) return match;
        var current = values.Int("current");
        return panels.FirstOrDefault(entry => entry.Int("panel") == current) ?? panels.FirstOrDefault();
    }

    public async void LoadInfo(bool force, Action<JsonObject> completion)
    {
        if (info is not null && !force)
        {
            completion(info);
            return;
        }
        infoCallbacks.Add(completion);
        if (infoLoading) return;
        infoLoading = true;
        var reply = await request("figure_info", new JsonObject { ["figure"] = id });
        infoLoading = false;
        var callbacks = infoCallbacks.ToList();
        infoCallbacks.Clear();
        if (reply.Ok)
        {
            ApplyInfo(reply.Result);
            foreach (var callback in callbacks) callback(reply.Result);
        }
        else
        {
            UpdateStatus(reply.Message);
        }
    }

    private void ApplyInfo(JsonObject values)
    {
        info = values;
        layersPanel.Update(values);
        layersPanel.Select(selection);
        attributesPanel.Show(selection, values);
    }

    private void Select(PlotSelection value)
    {
        selection = value;
        if (info is not null) attributesPanel.Show(value, info);
        chart.Highlight = value;
    }

    public void SelectItem(int panel, int item)
    {
        if (layersPanel.Visibility == Visibility.Collapsed && attributesPanel.Visibility == Visibility.Collapsed) return;
        selection = new PlotSelection.Item(panel, item);
        layersPanel.Select(selection);
        if (info is not null) attributesPanel.Show(selection, info);
    }

    private void AdoptRevision(JsonObject values)
    {
        if (values.Objects("figures").FirstOrDefault(entry => entry.Int("id") == id)?.Int("revision") is { } value) revision = value;
    }

    private async void Edit(JsonObject changes, int? panel, int? item)
    {
        var parameters = new JsonObject { ["figure"] = id, ["changes"] = changes };
        if (panel is not null) parameters["panel"] = panel;
        if (item is not null) parameters["item"] = item;
        var reply = await request("figure_edit", parameters);
        if (reply.Ok)
        {
            AdoptRevision(reply.Result);
            if (reply.Result.Obj("info") is { } values) ApplyInfo(values);
            UpdatePlot();
        }
        else
        {
            UpdateStatus(reply.Message);
            if (info is not null) attributesPanel.Show(selection, info);
        }
    }

    // MARK: Views from pointer interaction

    private void SetView(AxesView view, int panel)
    {
        views[panel] = view;
        UpdatePlot();
    }

    private static bool Valid(AxesView view)
    {
        foreach (var range in new[] { view.X, view.Y })
        {
            if (range is not { } value) continue;
            var (lo, hi) = value;
            if (!double.IsFinite(lo) || !double.IsFinite(hi) || !(lo < hi) || !(hi - lo > Math.Abs(lo) * 1e-12)) return false;
        }
        return true;
    }

    private static (double, double) Scaled((double Lo, double Hi) range, bool log, double center, double factor)
    {
        var t = AxesGeometry.Forward(center, log);
        var a = t + (AxesGeometry.Forward(range.Lo, log) - t) * factor;
        var b = t + (AxesGeometry.Forward(range.Hi, log) - t) * factor;
        return (AxesGeometry.Inverse(Math.Min(a, b), log), AxesGeometry.Inverse(Math.Max(a, b), log));
    }

    public void Zoom(AxesGeometry geometry, Point point, double factor)
    {
        if (geometry.Spatial) return;
        var center = geometry.Data(point);
        var current = views.GetValueOrDefault(geometry.Panel) ?? new AxesView(null, null);
        var view = current with
        {
            X = Scaled(geometry.X, geometry.XLog, center.X, factor), Y = Scaled(geometry.Y, geometry.YLog, center.Y, factor),
        };
        if (Valid(view)) SetView(view, geometry.Panel);
    }

    public void Zoom(AxesGeometry geometry, Rect rect)
    {
        if (geometry.Spatial) return;
        var a = geometry.Data(new Point(rect.Left, rect.Top));
        var b = geometry.Data(new Point(rect.Right, rect.Bottom));
        var view = views.GetValueOrDefault(geometry.Panel) ?? new AxesView(null, null);
        var horizontalOnly = rect.Height < 6;
        var verticalOnly = rect.Width < 6;
        if (!verticalOnly) view = view with { X = (Math.Min(a.X, b.X), Math.Max(a.X, b.X)) };
        if (!horizontalOnly) view = view with { Y = (Math.Min(a.Y, b.Y), Math.Max(a.Y, b.Y)) };
        if (Valid(view)) SetView(view, geometry.Panel);
    }

    public void Pan(AxesGeometry geometry, Point delta)
    {
        if (geometry.Spatial) return;
        static (double, double) Shifted((double Lo, double Hi) range, bool log, double amount)
        {
            var a = AxesGeometry.Forward(range.Lo, log) + amount;
            var b = AxesGeometry.Forward(range.Hi, log) + amount;
            return (AxesGeometry.Inverse(Math.Min(a, b), log), AxesGeometry.Inverse(Math.Max(a, b), log));
        }
        // Screen y grows downwards: dragging down moves the visible range up.
        var dx = -delta.X * (geometry.TX.Hi - geometry.TX.Lo) / geometry.Rect.Width;
        var dy = delta.Y * (geometry.TY.Hi - geometry.TY.Lo) / geometry.Rect.Height;
        var view = new AxesView(Shifted(geometry.X, geometry.XLog, dx), Shifted(geometry.Y, geometry.YLog, dy));
        if (Valid(view)) SetView(view, geometry.Panel);
    }

    public async void RequestDataTip(AxesGeometry geometry, Point point, bool select)
    {
        var position = geometry.Data(point);
        var reply = await request("datatip", new JsonObject
        {
            ["figure"] = id, ["panel"] = geometry.Panel, ["x"] = position.X, ["y"] = position.Y,
            ["xscale"] = geometry.XPerPoint, ["yscale"] = geometry.YPerPoint,
        });
        if (!reply.Ok) return;
        var values = reply.Result;
        if (values.Bool("found") != true || values.Double("x") is not { } x || values.Double("y") is not { } y)
        {
            if (!select) UpdateStatus("No data point near the pointer");
            return;
        }
        var item = values.Int("item") ?? 0;
        if (select)
        {
            SelectItem(geometry.Panel, item);
            return;
        }
        var lines = new List<string>();
        if (values.Str("name") is { Length: > 0 } name) lines.Add(name);
        if (values.Double("value") is { } value)
        {
            lines.Add($"X {PlotFormat.Value(x)} Y {PlotFormat.Value(y)}");
            lines.Add($"[R,C] [{values.Int("row") ?? 0},{values.Int("column") ?? 0}]");
            lines.Add($"Value {PlotFormat.Value(value)}");
        }
        else
        {
            lines.Add($"X {PlotFormat.Value(x)}");
            lines.Add($"Y {PlotFormat.Value(y)}");
            if (values.Int("index") is { } index) lines.Add($"Index {index}");
        }
        chart.AddTip(new DataTip(geometry.Panel, x, y, lines));
        UpdateStatus($"Value label added · {chart.DataTips.Count} in plot");
    }

    public void ShowCoordinates(string text) => coordinates.Text = text;

    public void StartRotation(AxesGeometry geometry, Point point)
    {
        if (!geometry.Spatial)
        {
            UpdateStatus("Rotate 3D works on 3-D axes. Use Pan or Zoom for 2-D axes.");
            return;
        }
        var entry = info?.Objects("panels").FirstOrDefault(value => value.Int("panel") == geometry.Panel);
        var view = entry?.Arr("view")?.Select(Json.AsDouble).OfType<double>().ToList() ?? [];
        rotation = (geometry.Panel, point, (view.Count > 0 ? view[0] : -37.5, view.Count > 1 ? view[1] : 30));
    }

    public void ContinueRotation(Point point)
    {
        if (rotation is not { } current) return;
        var azimuth = current.View.Azimuth - (point.X - current.Start.X) * 0.6;
        // Screen y grows downwards: dragging up lowers the elevation as on macOS.
        var elevation = Math.Clamp(current.View.Elevation + (point.Y - current.Start.Y) * 0.6, -90, 90);
        coordinates.Text = $"Az {azimuth:0.0}°  El {elevation:0.0}°";
        pendingRotation = (current.Panel, azimuth, elevation);
        SendRotation();
    }

    public void EndRotation() => rotation = null;

    private async void SendRotation()
    {
        if (rotationInFlight || pendingRotation is not { } pending) return;
        pendingRotation = null;
        rotationInFlight = true;
        var reply = await request("figure_edit", new JsonObject
        {
            ["figure"] = id, ["panel"] = pending.Panel, ["changes"] = new JsonObject { ["view"] = new JsonArray(pending.Azimuth, pending.Elevation) },
        });
        rotationInFlight = false;
        if (reply.Ok)
        {
            AdoptRevision(reply.Result);
            if (reply.Result.Obj("info") is { } values) info = values;
            UpdatePlot();
        }
        if (pendingRotation is not null) SendRotation();
    }

    // MARK: Rendering

    public void SetRevision(int value)
    {
        if (revision == value) return;
        revision = value;
        views.Clear();
        chart.ClearTips();
        info = null;
        if (layersPanel.Visibility == Visibility.Visible || attributesPanel.Visibility == Visibility.Visible) LoadInfo(false, _ => { });
        UpdatePlot();
    }

    public void CloseWithoutRequest()
    {
        suppressClose = true;
        resizeTimer.Stop();
        Close();
    }

    private async void UpdatePlot()
    {
        if (suppressClose) return;
        if (requestInFlight)
        {
            refreshPending = true;
            return;
        }
        if (chart.ActualWidth <= 0 || chart.ActualHeight <= 0 || chart.XamlRoot is null)
        {
            // Not laid out yet: the first SizeChanged requests the plot.
            return;
        }
        var scale = chart.XamlRoot.RasterizationScale;
        var parameters = new JsonObject
        {
            ["figure"] = id,
            ["width"] = Math.Max(1, (int)(chart.ActualWidth * scale)),
            ["height"] = Math.Max(1, (int)(chart.ActualHeight * scale)),
        };
        if (views.Count > 0)
        {
            var encoded = new JsonObject();
            foreach (var (panel, view) in views)
            {
                encoded[panel.ToString()] = new JsonArray(
                    view.X is { } x ? x.Lo : null, view.X is { } x2 ? x2.Hi : null,
                    view.Y is { } y ? y.Lo : null, view.Y is { } y2 ? y2.Hi : null);
            }
            parameters["views"] = encoded;
        }
        requestInFlight = true;
        var reply = await request("plot", parameters);
        if (suppressClose) return;
        requestInFlight = false;
        if (reply.Ok)
        {
            if (ChartData.From(reply.Result) is { } data) chart.Data = data;
            else UpdateStatus("The worker returned invalid plot data.");
        }
        else
        {
            // An interactive view the worker rejects (for example a log axis at zero) is dropped.
            if (views.Count > 0)
            {
                views.Clear();
                refreshPending = true;
            }
            UpdateStatus(reply.Message);
        }
        if (refreshPending)
        {
            refreshPending = false;
            UpdatePlot();
        }
    }
}
