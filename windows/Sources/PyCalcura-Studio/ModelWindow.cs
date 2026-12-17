using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;

namespace PyCalcuraStudio;

/// Graphical block diagram editor (MODELING.md, desktop editor; the counterpart of ModelWindowController).
public sealed partial class ModelWindow : Window, IModelCanvasHost
{
    public static readonly string[] FileExtensions = ["pkmodel", "xml", "mplmodel"];  // .mplmodel: files saved by earlier versions
    private static readonly FileDialogs.Filter[] ModelFilters = [new("Block diagram models", FileExtensions)];
    private static int windowCount;

    private readonly IdeRequest request;
    private readonly Action<string?> onOpen;
    private readonly Action<ModelWindow> onClose;
    public string? FilePath { get; private set; }
    public ModelDocument Model { get; private set; }
    public ModelLibrary Library { get; private set; } = ModelLibrary.Builtin;
    private List<string> path = [];
    private readonly List<(string Name, string Xml)> undoStack = [];
    private readonly List<(string Name, string Xml)> redoStack = [];
    public ModelCanvas Canvas { get; } = new();
    private readonly ScrollViewer scroll = new()
    {
        ZoomMode = ZoomMode.Enabled, MinZoomFactor = 0.25f, MaxZoomFactor = 4, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Enabled,
    };
    private readonly Grid root = new();
    private readonly TextBox search = new() { PlaceholderText = "Search blocks" };
    private readonly StackPanel libraryList = new() { Spacing = 1 };
    private readonly StackPanel breadcrumb = new() { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock status = new() { FontSize = 11.5, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap, MaxLines = 4, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly FontIcon statusIcon = new() { Glyph = "", FontSize = 13 };
    private readonly TextBlock blockCount = new() { FontSize = 10.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly Dictionary<string, AppBarButton> tools = [];
    private readonly Dictionary<string, MenuFlyoutItem> menuItems = [];
    private HashSet<string> errorPaths = [];
    public Dictionary<string, ModelScopeWindow> Scopes { get; } = [];
    public bool Busy { get; private set; }
    /// Signal widths from the last validation, keyed by flattened "block:output".
    private Dictionary<string, int> signalWidths = [];
    /// Open chart editors keyed by the dotted path of their StateMachine block.
    public Dictionary<string, ChartWindow> Charts { get; } = [];
    private bool edited;
    private bool closeConfirmed;
    private bool closed;
    /// The last status line (read by the smoke test).
    public string StatusText => status.Text;

    public bool IsEdited => edited;
    public bool CanUndo => undoStack.Count > 0;
    public bool CanRedo => redoStack.Count > 0;
    public IReadOnlyList<string> SystemPath => path;
    public nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    /// Opens a model file, or a new empty model when `path` is null. Unfinished (draft) diagrams load as they are;
    /// validation reports what is missing.
    public static ModelWindow Open(string? file, IdeRequest request, Action<string?> onOpen, Action<ModelWindow> onClose)
    {
        var document = new ModelDocument();
        if (file is not null)
        {
            document = ModelDocument.ReadFile(file);
            var stem = System.IO.Path.GetFileNameWithoutExtension(file);
            if (document.Name == "untitled" && ModelDocument.IsIdentifier(stem)) document.Name = stem;
        }
        return new ModelWindow(document, file, false, request, onOpen, onClose);
    }

    /// Opens a model sent by the worker (`model_open` event from `open_model`).
    public static ModelWindow FromXml(string xml, string name, string? file, IdeRequest request, Action<string?> onOpen,
                                      Action<ModelWindow> onClose)
    {
        var document = ModelDocument.Read(xml);
        if (document.Name == "untitled" && ModelDocument.IsIdentifier(name)) document.Name = name;
        return new ModelWindow(document, file, DiffersFromDisk(xml, file), request, onOpen, onClose);
    }

    private ModelWindow(ModelDocument document, string? file, bool edited, IdeRequest request, Action<string?> onOpen,
                        Action<ModelWindow> onClose)
    {
        this.request = request;
        this.onOpen = onOpen;
        this.onClose = onClose;
        Model = document;
        FilePath = file is null ? null : System.IO.Path.GetFullPath(file);
        this.edited = edited;
        WindowSupport.Prepare(this, "Model", 1100, 720, 640, 400, cascade: windowCount++);
        Model.PrepareLayout(Library);
        Build();
        UpdateTitle();
        ShowSystem();
        LoadLibrary();
        AppWindow.Closing += WindowClosing;
        Closed += (_, _) => Cleanup();
    }

    /// Whether `xml` describes a different model than the file at `file` (unsaved console changes).
    private static bool DiffersFromDisk(string xml, string? file)
    {
        if (file is null) return false;
        try
        {
            return ModelDocument.ReadFile(file).XmlString() != ModelDocument.Read(xml).XmlString();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ModelFormatError)
        {
            return true;
        }
    }

    /// Replaces the diagram with a version sent by the worker, keeping unsaved edits. Returns false when the window
    /// has unsaved changes and was left unchanged.
    public bool Reload(string xml, string name, string? file)
    {
        if (edited)
        {
            SetStatus($"open_model: {name} has unsaved changes here; the console version was not loaded.", true);
            return false;
        }
        ModelDocument document;
        try { document = ModelDocument.Read(xml); }
        catch (ModelFormatError)
        {
            SetStatus("open_model sent a model that could not be read.", true);
            return false;
        }
        if (document.Name == "untitled" && ModelDocument.IsIdentifier(name)) document.Name = name;
        document.PrepareLayout(Library);
        var before = Model.XmlString();
        if (before != document.XmlString())
        {
            undoStack.Add(("Reload Model", before));
            redoStack.Clear();
        }
        Model = document;
        if (file is not null) FilePath = System.IO.Path.GetFullPath(file);
        SetEdited(DiffersFromDisk(xml, FilePath));
        signalWidths.Clear();
        errorPaths.Clear();
        UpdateTitle();
        ShowSystem();
        SetStatus($"Opened {name} from the console.");
        return true;
    }

    // MARK: Layout

    private void Build()
    {
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Background = Theme.Resource("StudioCanvasBrush");
        var menu = BuildMenu();
        root.Children.Add(menu);
        var toolbar = BuildToolbar();
        Grid.SetRow(toolbar, 1);
        root.Children.Add(toolbar);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230), MinWidth = 170, MaxWidth = 360 });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 360 });
        Grid.SetRow(body, 2);
        root.Children.Add(body);

        // Library sidebar.
        var left = new Grid { Background = Theme.Resource("StudioCardHeaderBrush") };
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var caption = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(12, 10, 12, 0) };
        caption.Children.Add(new FontIcon { Glyph = "", FontSize = 11, Foreground = Theme.Resource("StudioMutedBrush") });
        caption.Children.Add(new TextBlock { Text = "BLOCK LIBRARY", Style = (Style)Application.Current.Resources["StudioCaptionStyle"] });
        left.Children.Add(caption);
        search.Margin = new Thickness(8, 8, 8, 6);
        AutomationProperties.SetName(search, "Search blocks");
        search.TextChanged += (_, _) => RebuildLibrary();
        Grid.SetRow(search, 1);
        left.Children.Add(search);
        var libraryScroll = new ScrollViewer { Content = libraryList, Padding = new Thickness(6, 0, 6, 8) };
        AutomationProperties.SetName(libraryList, "Block library");
        Grid.SetRow(libraryScroll, 2);
        left.Children.Add(libraryScroll);
        body.Children.Add(left);
        var splitter = new Splitter();
        Grid.SetColumn(splitter, 1);
        body.Children.Add(splitter);

        // Path bar, canvas and the floating status card.
        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(38) });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(right, 2);
        body.Children.Add(right);
        var pathBar = new Border { Background = Theme.Resource("StudioCardBrush"), Child = breadcrumb, Padding = new Thickness(10, 0, 10, 0) };
        AutomationProperties.SetName(breadcrumb, "System path");
        right.Children.Add(pathBar);
        var separator = new Border { Background = Theme.Resource("StudioCardBorderBrush") };
        Grid.SetRow(separator, 1);
        right.Children.Add(separator);
        Canvas.Host = this;
        scroll.Content = Canvas;
        scroll.Background = Theme.ModelBackground.Brush;
        // The hint on an empty canvas stays in the middle of the view.
        scroll.ViewChanged += (_, _) => { if (Canvas.System.Blocks.Count == 0) Canvas.Redraw(); };
        scroll.SizeChanged += (_, _) => Canvas.UpdateSize();
        Grid.SetRow(scroll, 2);
        right.Children.Add(scroll);
        var hudRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        statusIcon.Foreground = Theme.Resource("StudioAccentBrush");
        statusIcon.VerticalAlignment = VerticalAlignment.Center;
        status.VerticalAlignment = VerticalAlignment.Center;
        status.MaxWidth = 640;
        blockCount.Foreground = Theme.Resource("StudioMutedBrush");
        hudRow.Children.Add(statusIcon);
        hudRow.Children.Add(status);
        hudRow.Children.Add(blockCount);
        var hud = new Border
        {
            Style = (Style)Application.Current.Resources["StudioCardStyle"], Child = hudRow, Padding = new Thickness(10, 7, 12, 7),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(14),
            Translation = new System.Numerics.Vector3(0, 0, 16), Shadow = new ThemeShadow(),
        };
        Grid.SetRow(hud, 2);
        right.Children.Add(hud);
        Content = root;
        root.ActualThemeChanged += (_, _) =>
        {
            Theme.Dark = root.ActualTheme == ElementTheme.Dark;
            scroll.Background = Theme.ModelBackground.Brush;
            RebuildLibrary();
            Canvas.Redraw();
        };
        Theme.Dark = root.ActualTheme == ElementTheme.Dark;
        RebuildLibrary();
        root.Loaded += (_, _) => Canvas.Focus(FocusState.Programmatic);
    }

    private MenuBar BuildMenu()
    {
        var bar = new MenuBar();
        MenuBarItem Submenu(string title)
        {
            var item = new MenuBarItem { Title = title };
            bar.Items.Add(item);
            return item;
        }
        void Item(MenuBarItem menu, string key, string title, Action action, VirtualKey shortcut = VirtualKey.None,
                  VirtualKeyModifiers modifiers = VirtualKeyModifiers.None, string? text = null, bool canvasOnly = false)
        {
            var item = new MenuFlyoutItem { Text = title };
            item.Click += (_, _) => action();
            if (shortcut != VirtualKey.None)
            {
                var accelerator = new KeyboardAccelerator { Key = shortcut, Modifiers = modifiers };
                accelerator.Invoked += (_, args) =>
                {
                    // Text fields keep their own clipboard and undo keys.
                    if (!item.IsEnabled || (canvasOnly && FocusManager.GetFocusedElement(root.XamlRoot) is TextBox)) return;
                    args.Handled = true;
                    action();
                };
                item.KeyboardAccelerators.Add(accelerator);
            }
            if (text is not null) item.KeyboardAcceleratorTextOverride = text;
            menu.Items.Add(item);
            menuItems[key] = item;
        }
        void Separator(MenuBarItem menu) => menu.Items.Add(new MenuFlyoutSeparator());
        const VirtualKeyModifiers ctrl = VirtualKeyModifiers.Control;
        const VirtualKeyModifiers ctrlShift = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;

        var file = Submenu("File");
        Item(file, "new", "New Model", NewModel, VirtualKey.M, ctrlShift);
        Item(file, "open", "Open Model…", OpenModel, VirtualKey.O, ctrl);
        Separator(file);
        Item(file, "save", "Save Model", SaveModel, VirtualKey.S, ctrl);
        Item(file, "saveAs", "Save Model As…", SaveModelAs, VirtualKey.S, ctrlShift);
        Separator(file);
        Item(file, "export", "Export Code…", GenerateCode);
        Separator(file);
        Item(file, "close", "Close", Close, VirtualKey.W, ctrl);

        var edit = Submenu("Edit");
        Item(edit, "undo", "Undo", Undo, VirtualKey.Z, ctrl, canvasOnly: true);
        Item(edit, "redo", "Redo", Redo, VirtualKey.Y, ctrl, canvasOnly: true);
        Separator(edit);
        Item(edit, "cut", "Cut", Canvas.Cut, VirtualKey.X, ctrl, canvasOnly: true);
        Item(edit, "copy", "Copy", () => { if (!Canvas.CopySelection()) WindowSupport.Beep(); }, VirtualKey.C, ctrl, canvasOnly: true);
        Item(edit, "paste", "Paste", () => _ = Canvas.PasteFragment(), VirtualKey.V, ctrl, canvasOnly: true);
        Item(edit, "duplicate", "Duplicate", () => Canvas.DuplicateSelection(), VirtualKey.D, ctrl, canvasOnly: true);
        Item(edit, "delete", "Delete", Canvas.DeleteSelection, text: "Del");
        Separator(edit);
        Item(edit, "selectAll", "Select All", Canvas.SelectAll, VirtualKey.A, ctrl, canvasOnly: true);

        var diagram = Submenu("Diagram");
        Item(diagram, "rotate", "Rotate Block", Canvas.RotateBlocks, VirtualKey.R, ctrl, canvasOnly: true);
        Item(diagram, "flip", "Flip Block", Canvas.FlipBlocks, VirtualKey.I, ctrlShift, canvasOnly: true);
        Item(diagram, "nameLine", "Name Line…", Canvas.NameSelectedLine);
        Separator(diagram);
        Item(diagram, "config", "Configuration…", EditConfiguration);
        Item(diagram, "validate", "Validate", () => Validate(null), VirtualKey.F7);
        Item(diagram, "simulate", "Simulate", () => Simulate(null), VirtualKey.F5);

        var view = Submenu("View");
        Item(view, "up", "Go to Parent System", GoUp, VirtualKey.Up, VirtualKeyModifiers.Menu);
        Separator(view);
        Item(view, "zoomIn", "Zoom In", ZoomIn, (VirtualKey)0xBB, ctrl, "Ctrl++");
        Item(view, "zoomOut", "Zoom Out", ZoomOut, (VirtualKey)0xBD, ctrl, "Ctrl+-");
        Item(view, "fit", "Fit Diagram", ZoomToFit, VirtualKey.Number0, ctrl);
        // Ctrl+Shift+Z redoes as well.
        var redo = new KeyboardAccelerator { Key = VirtualKey.Z, Modifiers = ctrlShift };
        redo.Invoked += (_, args) =>
        {
            if (FocusManager.GetFocusedElement(root.XamlRoot) is TextBox) return;
            args.Handled = true;
            Redo();
        };
        root.KeyboardAccelerators.Add(redo);
        // The items are loaded each time their menu opens.
        foreach (var top in new[] { edit, diagram, view })
        {
            foreach (var entry in top.Items.OfType<MenuFlyoutItem>()) entry.Loaded += (_, _) => UpdateMenuState();
        }
        return bar;
    }

    /// Enables the Edit and Diagram items like the menu validation on macOS.
    private void UpdateMenuState()
    {
        void Enable(string key, bool value)
        {
            if (menuItems.TryGetValue(key, out var item)) item.IsEnabled = value;
        }
        var selected = Canvas.Selection.Count > 0;
        Enable("undo", CanUndo);
        Enable("redo", CanRedo);
        foreach (var key in new[] { "cut", "copy", "duplicate", "rotate", "flip" }) Enable(key, selected);
        Enable("nameLine", Canvas.SelectedLine is not null);
        Enable("delete", selected || Canvas.SelectedLine is not null);
        Enable("selectAll", Canvas.System.Blocks.Count > 0);
        Enable("validate", !Busy);
        Enable("simulate", !Busy);
        Enable("export", !Busy);
        Enable("up", path.Count > 0);
    }

    private CommandBar BuildToolbar()
    {
        var bar = new CommandBar
        {
            DefaultLabelPosition = CommandBarDefaultLabelPosition.Right, IsDynamicOverflowEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Left, Background = Theme.Transparent,
        };
        void Tool(string key, string label, string glyph, Action action, string tip, bool primary = true)
        {
            var button = new AppBarButton { Label = label, Icon = new FontIcon { Glyph = glyph } };
            ToolTipService.SetToolTip(button, tip);
            button.Click += (_, _) => action();
            tools[key] = button;
            bar.PrimaryCommands.Add(button);
        }
        Tool("new", "New", "", NewModel, "New model (Ctrl+Shift+M)");
        Tool("open", "Open", "", OpenModel, "Open a model file (Ctrl+O)");
        Tool("save", "Save", "", SaveModel, "Save the model (Ctrl+S)");
        Tool("up", "Up", "", GoUp, "Go to the parent system (Alt+Up)");
        bar.PrimaryCommands.Add(new AppBarSeparator());
        Tool("config", "Configuration", "", EditConfiguration, "Solver, step size and stop time");
        Tool("validate", "Validate", "", () => Validate(null), "Check the model for errors (F7)");
        Tool("simulate", "Simulate", "", () => Simulate(null), "Run the simulation and show scopes (F5)");
        Tool("codegen", "Export Code", "", GenerateCode, "Export the model as C11 code, a Python module or an FMU");
        bar.PrimaryCommands.Add(new AppBarSeparator());
        Tool("zoomOut", "Zoom Out", "", ZoomOut, "Zoom out (Ctrl+-)");
        Tool("fit", "Fit", "", ZoomToFit, "Fit diagram (Ctrl+0)");
        Tool("zoomIn", "Zoom In", "", ZoomIn, "Zoom in (Ctrl++)");
        tools["simulate"].Foreground = Theme.Resource("StudioAccentBrush");
        tools["validate"].Foreground = Theme.Resource("StudioSuccessBrush");
        return bar;
    }

    private void UpdateTools()
    {
        foreach (var key in new[] { "validate", "simulate", "codegen" }) tools[key].IsEnabled = !Busy;
        tools["up"].IsEnabled = path.Count > 0;
        UpdateMenuState();
    }

    private void UpdateTitle()
    {
        var name = FilePath is null ? $"{Model.Name} (Model)" : System.IO.Path.GetFileName(FilePath);
        Title = edited ? $"{name} •" : name;
    }

    private void SetEdited(bool value)
    {
        if (edited == value) return;
        edited = value;
        UpdateTitle();
    }

    public void SetStatus(string text, bool error = false)
    {
        status.Text = text;
        status.Foreground = error ? Theme.Danger.Brush : Theme.Text.Brush;
        var success = text.StartsWith("Model is valid", StringComparison.Ordinal) || text.StartsWith("Saved", StringComparison.Ordinal)
                      || text.StartsWith("Wrote", StringComparison.Ordinal);
        statusIcon.Glyph = error ? "" : success ? "" : text.StartsWith("Simulated", StringComparison.Ordinal) ? ""
            : text.EndsWith('…') ? "" : "";
        statusIcon.Foreground = error ? Theme.Danger.Brush : success ? Theme.Success.Brush : Theme.Accent.Brush;
    }

    // MARK: Library sidebar

    private async void LoadLibrary()
    {
        var reply = await request("model_library", []);
        if (closed || !reply.Ok || ModelLibrary.From(reply.Result) is not { Blocks.Count: > 0 } loaded) return;
        // The built-in table stays in use until the worker is ready.
        Library = loaded;
        Model.PrepareLayout(loaded);
        RebuildLibrary();
        Canvas.Redraw();
    }

    private void RebuildLibrary()
    {
        libraryList.Children.Clear();
        var query = search.Text.Trim().ToLowerInvariant();
        foreach (var category in Library.Categories)
        {
            var blocks = Library.Blocks.Where(block => block.Category == category
                && (query.Length == 0 || block.Type.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || category.Contains(query, StringComparison.OrdinalIgnoreCase))).ToList();
            if (blocks.Count == 0) continue;
            var tint = Theme.Category(category);
            var header = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(4, 10, 4, 4) };
            header.Children.Add(new FontIcon { Glyph = Theme.CategoryGlyph(category), FontSize = 11, Foreground = tint.Brush });
            header.Children.Add(new TextBlock
            {
                Text = category.ToUpperInvariant(), FontSize = 10.5, FontWeight = FontWeights.Bold, CharacterSpacing = 60, Foreground = tint.Brush,
            });
            header.Children.Add(new TextBlock
            {
                Text = blocks.Count.ToString(CultureInfo.InvariantCulture), FontSize = 10, FontWeight = FontWeights.SemiBold,
                Foreground = Theme.Muted.Brush,
            });
            libraryList.Children.Add(header);
            foreach (var spec in blocks) libraryList.Children.Add(LibraryRow(spec, tint));
        }
    }

    private Border LibraryRow(ModelBlockSpec spec, Theme.Pair tint)
    {
        var chip = new Grid { Width = 16, Height = 12 };
        chip.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(4), Background = new SolidColorBrush(Theme.WithAlpha(tint.Color, 0.16)),
            BorderBrush = new SolidColorBrush(Theme.WithAlpha(tint.Color, 0.55)), BorderThickness = new Thickness(1),
        });
        chip.Children.Add(new Border { Width = 3, HorizontalAlignment = HorizontalAlignment.Left, Background = tint.Brush, CornerRadius = new CornerRadius(4, 0, 0, 4) });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        row.Children.Add(chip);
        row.Children.Add(new TextBlock { Text = spec.Type, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var item = new Border
        {
            Child = row, Padding = new Thickness(6, 4, 6, 4), CornerRadius = new CornerRadius(5), Background = Theme.Transparent,
            CanDrag = true, Tag = spec.Type,
        };
        var names = string.Join(", ", spec.Params.Select(param => param.Name));
        var tip = names.Length == 0 ? spec.Type : $"{spec.Type} ({names})";
        if (spec.Description.Length > 0) tip += "\n" + spec.Description;
        ToolTipService.SetToolTip(item, tip);
        AutomationProperties.SetName(item, spec.Type);
        item.PointerEntered += (_, _) => item.Background = Theme.Resource("StudioAccentSoftBrush");
        item.PointerExited += (_, _) => item.Background = Theme.Transparent;
        item.DragStarting += (_, args) =>
        {
            args.Data.Properties[ModelCanvas.BlockTypeProperty] = spec.Type;
            args.Data.SetText(spec.Type);
            args.Data.RequestedOperation = DataPackageOperation.Copy;
        };
        item.DoubleTapped += (_, _) => InsertFromLibrary(spec.Type);
        return item;
    }

    /// Double-click on a library entry: inserts the block near the middle of the visible canvas.
    public void InsertFromLibrary(string type)
    {
        var (visible, _) = CanvasViewport;
        var offset = CurrentSystem.Blocks.Count % 8 * 16;
        CanvasInsert(type, new Point(visible.X + visible.Width / 2 - 35 + offset, visible.Y + visible.Height / 2 - 22 + offset));
        Canvas.Focus(FocusState.Programmatic);
    }

    // MARK: Navigation

    public ModelSystem CurrentSystem
    {
        get
        {
            var system = Model.Root;
            foreach (var id in path)
            {
                if (system.Block(id)?.System is not { } inner) break;
                system = inner;
            }
            return system;
        }
    }

    private void ShowSystem()
    {
        // Drop path entries that no longer exist (after undo, for example).
        var system = Model.Root;
        var valid = new List<string>();
        foreach (var id in path)
        {
            if (system.Block(id)?.System is not { } inner) break;
            valid.Add(id);
            system = inner;
        }
        path = valid;
        Canvas.System = system;
        RefreshCharts();
        Canvas.UpdateSize();
        RefreshErrorMarks();
        RefreshSignalWidths();
        breadcrumb.Children.Clear();
        var names = new List<string> { Model.Name };
        names.AddRange(path);
        for (var index = 0; index < names.Count; index++)
        {
            if (index > 0) breadcrumb.Children.Add(new FontIcon { Glyph = "", FontSize = 9, Foreground = Theme.Muted.Brush });
            var current = index == names.Count - 1;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            content.Children.Add(new FontIcon { Glyph = index == 0 ? "" : "", FontSize = 12 });
            content.Children.Add(new TextBlock { Text = names[index], FontSize = 12, FontWeight = current ? FontWeights.SemiBold : FontWeights.Normal });
            var button = new Button
            {
                Content = content, Style = (Style)Application.Current.Resources["StudioIconButtonStyle"],
                Foreground = current ? Theme.Accent.Brush : Theme.Muted.Brush, Tag = index,
            };
            ToolTipService.SetToolTip(button, index == 0 ? "Model root" : $"Submodel {names[index]}");
            var level = index;
            button.Click += (_, _) =>
            {
                path = [.. path.Take(level)];
                ShowSystem();
            };
            breadcrumb.Children.Add(button);
        }
        UpdateBlockCount();
        UpdateTools();
    }

    private void UpdateBlockCount()
    {
        var system = CurrentSystem;
        var blocks = system.Blocks.Count;
        blockCount.Text = $"{blocks} block{(blocks == 1 ? "" : "s")} · {system.Connections.Count} lines";
    }

    public void GoUp()
    {
        if (path.Count == 0) return;
        path.RemoveAt(path.Count - 1);
        ShowSystem();
    }

    // MARK: Canvas host and editing

    public string CanvasSnapshot() => Model.XmlString();

    public void CanvasDidChange(string actionName, string before)
    {
        undoStack.Add((actionName, before));
        redoStack.Clear();
        SetEdited(true);
        errorPaths.Clear();
        RefreshErrorMarks();
        UpdateBlockCount();
        UpdateTools();
    }

    public void Undo()
    {
        if (undoStack.Count == 0)
        {
            WindowSupport.Beep();
            return;
        }
        var (name, xml) = undoStack[^1];
        undoStack.RemoveAt(undoStack.Count - 1);
        redoStack.Add((name, Model.XmlString()));
        Restore(xml);
        SetStatus($"Undo {name}");
    }

    public void Redo()
    {
        if (redoStack.Count == 0)
        {
            WindowSupport.Beep();
            return;
        }
        var (name, xml) = redoStack[^1];
        redoStack.RemoveAt(redoStack.Count - 1);
        undoStack.Add((name, Model.XmlString()));
        Restore(xml);
        SetStatus($"Redo {name}");
    }

    private void Restore(string xml)
    {
        ModelDocument restored;
        try { restored = ModelDocument.Read(xml); }
        catch (ModelFormatError) { return; }
        restored.PrepareLayout(Library);
        Model = restored;
        SetEdited(true);
        UpdateTitle();
        ShowSystem();
    }

    private void Edit(string actionName, Action body)
    {
        var before = Model.XmlString();
        body();
        CanvasDidChange(actionName, before);
        Canvas.UpdateSize();
        Canvas.Redraw();
    }

    public void CanvasInsert(string type, Point point)
    {
        var system = CurrentSystem;
        var block = new ModelBlock(system.UniqueId(type), type, parameters: Library.InitialParams(type, system));
        if (type == "Submodel")
        {
            var inner = new ModelSystem();
            var input = new ModelBlock("in1", "Input", 40, 80, parameters: [new ModelParam("port", "1")]);
            var output = new ModelBlock("out1", "Output", 240, 80, parameters: [new ModelParam("port", "1")]);
            inner.Blocks = [input, output];
            inner.Connections = [new ModelConnection("in1", 1, "out1", 1)];
            foreach (var item in inner.Blocks)
            {
                var size = Library.DefaultSize(item);
                item.Width = size.Width;
                item.Height = size.Height;
            }
            block.System = inner;
        }
        if (type == "StateMachine") block.Chart = new ChartModel();
        var blockSize = Library.DefaultSize(block);
        block.Frame = new Rect(Math.Round(Math.Max(0, (point.X - blockSize.Width / 2) / 10), MidpointRounding.AwayFromZero) * 10,
                               Math.Round(Math.Max(0, (point.Y - blockSize.Height / 2) / 10), MidpointRounding.AwayFromZero) * 10,
                               blockSize.Width, blockSize.Height);
        Edit($"Add {type}", () => system.Blocks.Add(block));
        Canvas.Select([block.Id]);
    }

    public void CanvasOpen(ModelBlock block)
    {
        if (block.Type == "Submodel" && block.System is not null)
        {
            path.Add(block.Id);
            ShowSystem();
        }
        else if (block.Type == "StateMachine")
        {
            OpenChart(block);
        }
        else
        {
            EditParameters(block);
        }
    }

    public void CanvasShowParameters(ModelBlock block) => EditParameters(block);

    public void CanvasSelectionChanged()
    {
        var selection = Canvas.Selection;
        if (selection.Count == 1 && CurrentSystem.Block(selection.First()) is { } block)
        {
            var parameters = string.Join(", ", block.Params.Select(param => $"{param.Name}={param.Value}"));
            SetStatus($"{block.Id} ({block.Type})" + (parameters.Length == 0 ? "" : $": {parameters}"));
        }
        else if (selection.Count > 1)
        {
            SetStatus($"{selection.Count} blocks selected");
        }
        UpdateMenuState();
    }

    public Task<string?> CanvasPrompt(string title, string message, string value) => Prompt(title, message, value);

    public (Rect Visible, double Zoom) CanvasViewport
    {
        get
        {
            var zoom = Math.Max(scroll.ZoomFactor, 0.01);
            return (new Rect(scroll.HorizontalOffset / zoom, scroll.VerticalOffset / zoom, Math.Max(0, scroll.ViewportWidth / zoom),
                             Math.Max(0, scroll.ViewportHeight / zoom)), zoom);
        }
    }

    public void CanvasScrollTo(double x, double y)
    {
        var zoom = scroll.ZoomFactor;
        scroll.ChangeView(x * zoom, y * zoom, null, true);
    }

    /// Removes lines that point at ports a block no longer has.
    private void PruneConnections(ModelSystem system) =>
        system.Connections.RemoveAll(line =>
            system.Block(line.From) is not { } source || system.Block(line.To) is not { } target
            || line.Output > Library.Ports(source).Outputs || line.Input > Library.Ports(target).Inputs);

    /// Smoke runs answer prompts through this instead of a dialog (receives the prompt title).
    public static Func<string, string?>? SmokePrompt { get; set; }
    /// Title of the last prompt answered by `SmokePrompt`.
    public static string? LastSmokePrompt { get; set; }

    /// A one-field text dialog; null when cancelled.
    public async Task<string?> Prompt(string title, string message, string value)
    {
        if (SmokePrompt is { } answer)
        {
            LastSmokePrompt = title;
            return answer(title);
        }
        var field = new TextBox { Text = value, IsSpellCheckEnabled = false, MinWidth = 320 };
        AutomationProperties.SetName(field, "Name");
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 });
        panel.Children.Add(field);
        var dialog = new ContentDialog
        {
            Title = title, Content = panel, PrimaryButtonText = "OK", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) => field.Focus(FocusState.Programmatic);
        return await WindowSupport.ShowDialog(dialog, root) == ContentDialogResult.Primary ? field.Text : null;
    }

    private static Grid FormGrid() => new() { ColumnSpacing = 10, RowSpacing = 6, ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) } } };

    private static void AddRow(Grid grid, string label, FrameworkElement field)
    {
        var row = grid.RowDefinitions.Count;
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetRow(text, row);
        grid.Children.Add(text);
        Grid.SetRow(field, row);
        Grid.SetColumn(field, 1);
        grid.Children.Add(field);
        AutomationProperties.SetName(field, label.TrimEnd(':'));
    }

    private async void EditParameters(ModelBlock block)
    {
        var system = CurrentSystem;
        var spec = Library.Spec(block.Type);
        var names = spec?.Params.Select(param => param.Name).ToList() ?? [];
        foreach (var param in block.Params) if (!names.Contains(param.Name)) names.Add(param.Name);
        var grid = FormGrid();
        TextBox Field(string value, string placeholder) => new() { Text = value, PlaceholderText = placeholder, Width = 260, IsSpellCheckEnabled = false };
        var idField = Field(block.Id, "identifier");
        AddRow(grid, "Block ID:", idField);
        var fields = new List<(string Name, TextBox Field)>();
        foreach (var name in names)
        {
            var defaultValue = spec?.Params.FirstOrDefault(param => param.Name == name).Value ?? "";
            var input = Field(block.Param(name) ?? "", defaultValue.Length == 0 ? "required" : defaultValue);
            fields.Add((name, input));
            AddRow(grid, $"{name}:", input);
        }
        var sampleField = Field(block.SampleTime ?? "", "inherited");
        if (block.Type != "Submodel") AddRow(grid, "Sample time:", sampleField);
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = names.Count == 0 ? "This block has no parameters." :
                "Numbers use matrix literal syntax, vectors as [1 2 3]. A numeric field may also name a workspace variable (K, plant.num); "
                + "its value is read when the model runs. Empty fields use the library default.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Foreground = Theme.Muted.Brush,
        });
        panel.Children.Add(grid);
        var dialog = new ContentDialog
        {
            Title = $"{block.Type} Parameters", Content = new ScrollViewer { Content = panel, MaxHeight = 520 }, PrimaryButtonText = "OK",
            CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) => (fields.Count > 0 ? fields[0].Field : idField).Focus(FocusState.Programmatic);
        if (await WindowSupport.ShowDialog(dialog, root) != ContentDialogResult.Primary) return;
        ApplyParameters(block, system, idField.Text, fields.Select(field => (field.Name, field.Field.Text)).ToList(), sampleField.Text);
    }

    /// Applies the values of the parameter dialog; an invalid or used block ID is rejected.
    public bool ApplyParameters(ModelBlock block, ModelSystem system, string id, IReadOnlyList<(string Name, string Value)> values, string sample)
    {
        var newId = id.Trim();
        if (newId != block.Id && (!ModelDocument.IsIdentifier(newId) || system.Block(newId) is not null))
        {
            SetStatus($"“{newId}” is not a valid, unused block ID.", true);
            WindowSupport.Beep();
            return false;
        }
        Edit("Change Parameters", () =>
        {
            if (newId != block.Id) system.Rename(block.Id, newId);
            foreach (var (name, value) in values)
            {
                var text = value.Trim();
                block.SetParam(name, text.Length == 0 ? null : text);
            }
            var sampleTime = sample.Trim();
            block.SampleTime = sampleTime.Length == 0 ? null : sampleTime;
            var size = Library.DefaultSize(block);
            if (block.Direction.IsVertical()) block.Width = Math.Max(block.Width, size.Width);
            else block.Height = Math.Max(block.Height, size.Height);
            PruneConnections(system);
        });
        ShowSystem();
        Canvas.Select([newId]);
        if (block.Type == "FMU") RefreshFmuPorts(block);
        return true;
    }

    /// Reads the inputs and outputs of an FMU block's file and updates its port counts.
    private async void RefreshFmuPorts(ModelBlock block)
    {
        if (block.Param("file") is not { Length: > 0 } file) return;
        var reply = await request("model_fmu_info", Json.Object(("path", file)));
        if (closed) return;
        if (!reply.Ok)
        {
            SetStatus(CleanError(reply.Message), true);
            return;
        }
        var inputs = reply.Result.Arr("inputs")?.Count ?? 0;
        var outputs = reply.Result.Arr("outputs")?.Count ?? 0;
        if (block.Param("inputs") == inputs.ToString(CultureInfo.InvariantCulture)
            && block.Param("outputs") == outputs.ToString(CultureInfo.InvariantCulture)) return;
        Edit("Update FMU Ports", () =>
        {
            block.SetParam("inputs", inputs.ToString(CultureInfo.InvariantCulture));
            block.SetParam("outputs", outputs.ToString(CultureInfo.InvariantCulture));
            PruneConnections(CurrentSystem);
        });
        ShowSystem();
        SetStatus($"FMU {reply.Result.Str("name") ?? file}: {inputs} input(s), {outputs} output(s).");
    }

    // MARK: Chart editors (M31, section 6)

    /// Block at a path of IDs from the root (submodels first, the block last).
    public ModelBlock? BlockAt(IReadOnlyList<string> blockPath) =>
        blockPath.Count > 0 && SystemAt(blockPath) is { } system ? system.Block(blockPath[^1]) : null;

    private ModelSystem? SystemAt(IReadOnlyList<string> blockPath)
    {
        var system = Model.Root;
        foreach (var id in blockPath.Take(blockPath.Count - 1))
        {
            if (system.Block(id)?.System is not { } inner) return null;
            system = inner;
        }
        return system;
    }

    /// Opens (or brings to front) the chart editor of a StateMachine block of the current system.
    public ChartWindow OpenChart(ModelBlock block)
    {
        var blockPath = path.Append(block.Id).ToList();
        var key = string.Join(".", blockPath);
        if (Charts.TryGetValue(key, out var existing))
        {
            existing.Activate();
            return existing;
        }
        block.Chart ??= new ChartModel();
        var controller = new ChartWindow(this, blockPath, closedWindow =>
        {
            foreach (var (name, value) in Charts.ToList()) if (value == closedWindow) Charts.Remove(name);
        });
        Charts[key] = controller;
        controller.Activate();
        return controller;
    }

    /// Re-reads every chart editor after the document was replaced (undo, reload, rename).
    private void RefreshCharts()
    {
        foreach (var (key, controller) in Charts.ToList())
        {
            if (BlockAt(controller.BlockPath) is { Type: "StateMachine", Chart: not null })
            {
                controller.Reload();
            }
            else
            {
                Charts.Remove(key);
                controller.Close();
            }
        }
    }

    /// Applies a chart edit as one undoable change of the model document. The chart switches to its canonical form,
    /// lines to ports the chart no longer has are removed, and the canvas is redrawn.
    public void EditChart(IReadOnlyList<string> blockPath, string actionName, Action<ChartModel> body)
    {
        if (BlockAt(blockPath) is not { } block || SystemAt(blockPath) is not { } system) return;
        var chart = block.Chart ?? new ChartModel();
        Edit(actionName, () =>
        {
            block.Chart = chart;
            body(chart);
            chart.Raw = null;
            PruneConnections(system);
        });
    }

    /// `model_validate` with `draft: true` on the current document (chart editor live validation).
    public async Task<(List<string>? Errors, string? Failure)> ValidateDraft()
    {
        var reply = await request("model_validate", Json.Object(("xml", Model.XmlString()), ("draft", true)));
        if (!reply.Ok) return (null, reply.Message);
        return (Messages(reply.Result), null);
    }

    private static List<string> Messages(JsonObject result) =>
        [.. (result.Arr("errors") ?? []).Select(item => CleanError(Json.AsString(item) ?? item?.ToJsonString() ?? ""))];

    // MARK: Model configuration

    private async void EditConfiguration()
    {
        TextBox Field(string value) => new() { Text = value, Width = 200, IsSpellCheckEnabled = false };
        var name = Field(Model.Name);
        var solver = new ComboBox { Width = 200 };
        foreach (var item in ModelDocument.Solvers) solver.Items.Add(item);
        if (!ModelDocument.Solvers.Contains(Model.Solver)) solver.Items.Add(Model.Solver);
        solver.SelectedItem = Model.Solver;
        TextBox step = Field(Model.FixedStep), start = Field(Model.StartTime), stop = Field(Model.StopTime);
        var external = Field(Model.ExternalInput);
        external.PlaceholderText = "none (workspace variable)";
        var grid = FormGrid();
        AddRow(grid, "Model name:", name);
        AddRow(grid, "Solver:", solver);
        AddRow(grid, "Fixed step size:", step);
        AddRow(grid, "Start time:", start);
        AddRow(grid, "Stop time:", stop);
        AddRow(grid, "External input:", external);
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = "Fixed-step solver settings used by Validate, Simulate and code export. External input names a workspace variable "
                   + "[t, u1, …, un] (or a struct with time and values) that drives the top-level Input blocks during simulation.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Foreground = Theme.Muted.Brush,
        });
        panel.Children.Add(grid);
        var dialog = new ContentDialog
        {
            Title = "Model Configuration", Content = panel, PrimaryButtonText = "OK", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await WindowSupport.ShowDialog(dialog, root) != ContentDialogResult.Primary) return;
        ApplyConfiguration(name.Text, solver.SelectedItem as string ?? "ode4", step.Text, start.Text, stop.Text, external.Text);
    }

    /// Applies the configuration dialog; invalid times or a bad external input name are rejected.
    public bool ApplyConfiguration(string name, string solver, string step, string start, string stop, string external)
    {
        var values = new[] { step, start, stop }.Select(value => value.Trim()).ToArray();
        var numbers = values.Select(ModelDocument.Number).ToArray();
        if (numbers[0] is not { } h || numbers[1] is not { } t0 || numbers[2] is not { } t1 || h <= 0 || t1 <= t0)
        {
            SetStatus("Step size must be positive and the stop time must exceed the start time.", true);
            WindowSupport.Beep();
            return false;
        }
        var externalName = external.Trim();
        if (!ModelDocument.IsWorkspaceName(externalName))
        {
            SetStatus("External input must be a workspace variable name such as u_in or data.u.", true);
            WindowSupport.Beep();
            return false;
        }
        var newName = name.Trim();
        Edit("Model Configuration", () =>
        {
            Model.ExternalInput = externalName;
            if (ModelDocument.IsIdentifier(newName)) Model.Name = newName;
            Model.Solver = solver;
            Model.FixedStep = values[0];
            Model.StartTime = values[1];
            Model.StopTime = values[2];
        });
        UpdateTitle();
        ShowSystem();
        SetStatus($"Solver {Model.Solver}, step {values[0]}, t = {values[1]} … {values[2]}");
        return true;
    }

    // MARK: Files

    private void NewModel() => onOpen(null);

    private void OpenModel()
    {
        var folder = FilePath is null ? null : System.IO.Path.GetDirectoryName(FilePath);
        foreach (var file in FileDialogs.OpenFiles(Handle, folder, ModelFilters, multiple: true)) onOpen(file);
    }

    public void SaveModel()
    {
        if (FilePath is { } file) Write(file);
        else SaveModelAs();
    }

    public void SaveModelAs()
    {
        var folder = FilePath is null ? null : System.IO.Path.GetDirectoryName(FilePath);
        var name = FilePath is null ? $"{Model.Name}.pkmodel" : System.IO.Path.GetFileName(FilePath);
        if (FileDialogs.SaveFile(Handle, folder, name, ModelFilters) is { } file) Write(file);
    }

    /// Saves the diagram as XML version 2. Unfinished diagrams (drafts) are saved as they are.
    public bool Write(string file)
    {
        try
        {
            File.WriteAllText(file, Model.XmlString(), new UTF8Encoding(false));
            FilePath = System.IO.Path.GetFullPath(file);
            SetEdited(false);
            UpdateTitle();
            SetStatus($"Saved {System.IO.Path.GetFileName(file)}");
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowError(error.Message, $"Could not save {System.IO.Path.GetFileName(file)}");
            return false;
        }
    }

    /// Asks before discarding unsaved changes (used when quitting).
    public async Task<bool> ConfirmDiscard()
    {
        if (!edited) return true;
        Activate();
        var dialog = new ContentDialog
        {
            Title = $"Discard changes to {Title.TrimEnd(' ', '•')}?", PrimaryButtonText = "Discard Changes", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
        };
        var discard = await WindowSupport.ShowDialog(dialog, root) == ContentDialogResult.Primary;
        if (discard) SetEdited(false);
        return discard;
    }

    private async void WindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!edited || closeConfirmed) return;
        args.Cancel = true;
        var dialog = new ContentDialog
        {
            Title = $"Save changes to {Title.TrimEnd(' ', '•')}?", PrimaryButtonText = "Save", SecondaryButtonText = "Don’t Save",
            CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
        };
        switch (await WindowSupport.ShowDialog(dialog, root))
        {
            case ContentDialogResult.Primary:
                SaveModel();
                if (!edited) CloseNow();
                break;
            case ContentDialogResult.Secondary:
                CloseNow();
                break;
        }
    }

    /// Closes without asking (after the question, when quitting, and in smoke runs).
    public void CloseNow()
    {
        closeConfirmed = true;
        Close();
    }

    private void Cleanup()
    {
        if (closed) return;
        closed = true;
        foreach (var window in Scopes.Values.ToList()) window.Close();
        Scopes.Clear();
        foreach (var window in Charts.Values.ToList()) window.Close();
        Charts.Clear();
        onClose(this);
    }

    private async void ShowError(string details, string message)
    {
        var dialog = new ContentDialog
        {
            Title = message, Content = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            CloseButtonText = "OK",
        };
        await WindowSupport.ShowDialog(dialog, root);
    }

    // MARK: Worker actions

    private async Task<JsonObject?> Run(string method, JsonObject? extra, string label, Action<string>? failure = null)
    {
        if (Busy)
        {
            WindowSupport.Beep();
            failure?.Invoke("The editor is busy");
            return null;
        }
        Busy = true;
        SetStatus($"{label}…");
        UpdateTools();
        if (!Library.FromWorker) LoadLibrary();
        var parameters = extra ?? [];
        parameters["xml"] = Model.XmlString();
        var reply = await request(method, parameters);
        Busy = false;
        if (closed) return null;
        UpdateTools();
        if (reply.Ok) return reply.Result;
        var message = CleanError(reply.Message);
        MarkErrors([message]);
        SetStatus(message, true);
        failure?.Invoke(message);
        return null;
    }

    private static string CleanError(string message)
    {
        foreach (var prefix in new[] { "ModelError: ", "ValueError: " })
        {
            if (message.StartsWith(prefix, StringComparison.Ordinal)) return message[prefix.Length..];
        }
        return message;
    }

    /// Validates the model; `completion` receives the error messages (empty when valid).
    public async void Validate(Action<List<string>>? completion)
    {
        var value = await Run("model_validate", null, "Validating", message => completion?.Invoke([message]));
        if (value is null) return;
        var errors = Messages(value);
        ApplySignalWidths(value);
        MarkErrors(errors);
        if (errors.Count == 0)
        {
            var inputs = value.Arr("inputs")?.Count ?? 0;
            var outputs = value.Arr("outputs")?.Count ?? 0;
            var states = value.Arr("states")?.Count ?? 0;
            SetStatus($"Model is valid: {inputs} input(s), {outputs} output(s), {states} block(s) with state.");
        }
        else
        {
            SetStatus(string.Join("\n", errors), true);
        }
        completion?.Invoke(errors);
    }

    /// Simulates and opens scope windows; `completion` receives null on success, else the error.
    public async void Simulate(Action<string?>? completion)
    {
        var value = await Run("model_simulate", null, "Simulating", message => completion?.Invoke(message));
        if (value is null) return;
        MarkErrors([]);
        ShowResults(value);
        RefreshWidthsQuietly();
        completion?.Invoke(null);
    }

    // MARK: Signal widths (vector lines)

    /// Reads `signals` (list of block, output, width) from a `model_validate` result.
    private void ApplySignalWidths(JsonObject value)
    {
        if (value.Arr("signals") is null) return;
        var widths = new Dictionary<string, int>();
        foreach (var entry in value.Objects("signals"))
        {
            if (entry.Str("block") is not { } block) continue;
            widths[$"{block}:{entry.Int("output") ?? 1}"] = entry.Int("width") ?? 1;
        }
        signalWidths = widths;
        RefreshSignalWidths();
    }

    /// After a simulation the line widths are refreshed with a silent validation.
    private async void RefreshWidthsQuietly()
    {
        var reply = await request("model_validate", Json.Object(("xml", Model.XmlString())));
        if (!closed && reply.Ok) ApplySignalWidths(reply.Result);
    }

    private void RefreshSignalWidths()
    {
        var prefix = path.Count == 0 ? "" : string.Join(".", path) + ".";
        var local = new Dictionary<string, int>();
        foreach (var (key, width) in signalWidths)
        {
            if (!key.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rest = key[prefix.Length..];
            // Only blocks of this level, not inner blocks of submodels.
            var colon = rest.LastIndexOf(':');
            if (colon < 0 || rest[..colon].Contains('.')) continue;
            local[rest] = width;
        }
        Canvas.SignalWidths = local;
    }

    /// Code export targets: C11 source, dependency-free Python module or FMI 2.0 Co-Simulation FMU.
    private static readonly string[] ExportTitles = ["C11 source (.c)", "Python module (.py)", "FMU – FMI 2.0 Co-Simulation (.fmu)"];

    private async void GenerateCode()
    {
        var picker = new ComboBox { MinWidth = 300 };
        foreach (var title in ExportTitles) picker.Items.Add(title);
        picker.SelectedIndex = Math.Clamp(Settings.Shared.ModelExportTarget, 0, ExportTitles.Length - 1);
        AutomationProperties.SetName(picker, "Export format");
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = "C and Python reproduce the simulation step by step. The FMU contains the C sources and, if a C compiler is "
                   + "installed, a binary for this computer. Workspace variables are inlined with their current values.",
            TextWrapping = TextWrapping.Wrap, MaxWidth = 420, Foreground = Theme.Muted.Brush,
        });
        panel.Children.Add(picker);
        var dialog = new ContentDialog
        {
            Title = "Export Model Code", Content = panel, PrimaryButtonText = "Export…", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await WindowSupport.ShowDialog(dialog, root) != ContentDialogResult.Primary || picker.SelectedIndex < 0) return;
        Settings.Shared.ModelExportTarget = picker.SelectedIndex;
        Settings.Shared.Save();
        await Export(picker.SelectedIndex);
    }

    private async Task Export(int target)
    {
        var folder = FilePath is null ? null : System.IO.Path.GetDirectoryName(FilePath);
        if (target == 2)
        {
            if (FileDialogs.SaveFile(Handle, folder, $"{Model.Name}.fmu", [new FileDialogs.Filter("FMU", "fmu")]) is not { } fmu) return;
            if (await Run("model_export_fmu", Json.Object(("path", fmu)), "Exporting FMU") is not { } value) return;
            var binary = value.Str("binary");
            SetStatus($"Wrote {System.IO.Path.GetFileName(fmu)}" + (binary is null ? " (C sources only, no compiler found)." : $" with a {binary} binary."));
            return;
        }
        var python = target == 1;
        if (await Run("model_codegen", Json.Object(("language", python ? "python" : "c")), $"Generating {(python ? "Python" : "C")} code")
            is not { } result || result.Str("source") is not { } source) return;
        SetStatus($"Code generated ({source.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length} lines).");
        var name = python ? $"{Model.Name}_model.py" : $"{Model.Name}.c";
        var filter = python ? new FileDialogs.Filter("Python module", "py") : new FileDialogs.Filter("C source", "c");
        if (FileDialogs.SaveFile(Handle, folder, name, [filter]) is not { } file) return;
        try
        {
            File.WriteAllText(file, source, new UTF8Encoding(false));
            SetStatus($"Wrote {System.IO.Path.GetFileName(file)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowError(error.Message, $"Could not write {System.IO.Path.GetFileName(file)}");
        }
    }

    private void ShowResults(JsonObject value)
    {
        var time = (value.Arr("time") ?? []).Select(Json.AsDouble).ToList();
        var signals = value.Obj("signals") ?? [];
        (string Name, List<double?> Values)? Series(string name) =>
            signals[name] is JsonArray values ? (name, values.Select(Json.AsDouble).ToList()) : null;
        var logged = value.Obj("logged") ?? [];
        var outputs = value.Strings("outputs");
        var scopeIds = new HashSet<string>();
        CollectScopes(Model.Root, "", scopeIds);
        var windows = new List<(string Title, List<(string Name, List<double?> Values)> Entries)>();
        var rest = outputs.Select(Series).OfType<(string, List<double?>)>().ToList();
        foreach (var name in logged.Select(pair => pair.Key).Order(StringComparer.Ordinal))
        {
            var entries = logged.Strings(name).Select(Series).OfType<(string, List<double?>)>().ToList();
            if (scopeIds.Contains(name)) windows.Add(($"Plot: {name}", entries));
            else rest.AddRange(entries);
        }
        if (rest.Count > 0 || windows.Count == 0)
        {
            var shown = rest.Count == 0
                ? signals.Select(pair => pair.Key).Order(StringComparer.Ordinal).Select(Series).OfType<(string, List<double?>)>().ToList()
                : rest;
            windows.Insert(0, ($"Simulation Results: {Model.Name}", shown));
        }
        foreach (var (title, entries) in windows)
        {
            if (!Scopes.TryGetValue(title, out var window))
            {
                window = new ModelScopeWindow(title, () => Scopes.Remove(title));
                Scopes[title] = window;
            }
            window.Show(time, entries);
        }
        var rows = value.Int("rows") ?? time.Count;
        var decimation = value.Int("decimation") ?? 1;
        SetStatus($"Simulated {rows} steps" + (decimation > 1 ? $" (showing every {decimation}th row)" : "") + $", {signals.Count} signal(s).");
    }

    private static void CollectScopes(ModelSystem system, string prefix, HashSet<string> ids)
    {
        foreach (var block in system.Blocks)
        {
            if (block.Type == "SignalPlot") ids.Add(prefix + block.Id);
            if (block.System is { } inner) CollectScopes(inner, prefix + block.Id + ".", ids);
        }
    }

    // MARK: Error marks

    private static void AllPaths(ModelSystem system, string prefix, HashSet<string> paths)
    {
        foreach (var block in system.Blocks)
        {
            paths.Add(prefix + block.Id);
            if (block.System is { } inner) AllPaths(inner, prefix + block.Id + ".", paths);
        }
    }

    [GeneratedRegex("['\"‘“]([A-Za-z_][A-Za-z0-9_.]*)['\"’”]")]
    private static partial Regex QuotedName();

    [GeneratedRegex(@"[A-Za-z_][A-Za-z0-9_]*(?:\.[A-Za-z_][A-Za-z0-9_]*)*")]
    private static partial Regex BareName();

    /// Marks blocks whose (flattened) IDs appear in error messages; quoted names win.
    private void MarkErrors(IEnumerable<string> messages)
    {
        var known = new HashSet<string>();
        AllPaths(Model.Root, "", known);
        var found = new HashSet<string>();
        foreach (var message in messages)
        {
            var quoted = QuotedName().Matches(message).Select(match => match.Groups[1].Value).Where(known.Contains).ToList();
            if (quoted.Count > 0)
            {
                found.UnionWith(quoted);
                continue;
            }
            found.UnionWith(BareName().Matches(message).Select(match => match.Value).Where(known.Contains));
        }
        errorPaths = found;
        RefreshErrorMarks();
    }

    private void RefreshErrorMarks()
    {
        var prefix = path.Count == 0 ? "" : string.Join(".", path) + ".";
        Canvas.ErrorIds = [.. CurrentSystem.Blocks.Select(block => block.Id).Where(id =>
        {
            var full = prefix + id;
            return errorPaths.Contains(full) || errorPaths.Any(item => item.StartsWith(full + ".", StringComparison.Ordinal));
        })];
    }

    // MARK: Zoom

    private void ZoomTo(double factor, Point center)
    {
        var zoom = (float)Math.Clamp(factor, 0.25, 4);
        scroll.ChangeView(Math.Max(0, center.X * zoom - scroll.ViewportWidth / 2), Math.Max(0, center.Y * zoom - scroll.ViewportHeight / 2), zoom);
    }

    private Point ViewCenter
    {
        get
        {
            var (visible, _) = CanvasViewport;
            return new Point(visible.X + visible.Width / 2, visible.Y + visible.Height / 2);
        }
    }

    public void ZoomIn() => ZoomTo(scroll.ZoomFactor * 1.25, ViewCenter);
    public void ZoomOut() => ZoomTo(scroll.ZoomFactor / 1.25, ViewCenter);

    public void ZoomToFit()
    {
        if (Canvas.ContentBounds is not { } content)
        {
            scroll.ChangeView(0, 0, 1);
            return;
        }
        var padded = new Rect(content.X - 40, content.Y - 40, content.Width + 80, content.Height + 80);
        var factor = Math.Min(scroll.ViewportWidth / Math.Max(padded.Width, 1), scroll.ViewportHeight / Math.Max(padded.Height, 1));
        ZoomTo(Math.Min(factor, 1.5), new Point(padded.X + padded.Width / 2, padded.Y + padded.Height / 2));
    }
}
