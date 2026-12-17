using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.System;

namespace PyCalcuraStudio;

/// What the GUI builder needs from the main window.
public interface IGuiBuilderHost
{
    Task<Reply> GuiRequest(string method, JsonObject parameters);
    /// The editor tab of the builder's script: the open tab, the file reopened, or a new untitled tab with `text`.
    EditorTab GuiEditor(string? path, string name, string text);
    void GuiShow(EditorTab editor);
    void GuiRun(EditorTab editor);
    void GuiSave(EditorTab editor, GuiBuilderWindow builder, Action completion);
    void GuiBuilderClosed(GuiBuilderWindow builder);
}

/// Drag-and-drop editor for a window class; keeps a Python script in sync (gui_builder.py). The counterpart of
/// GuiBuilderWindowController.
public sealed partial class GuiBuilderWindow : Window, IGuiCanvasHost
{
    private const string DefaultHint = "Drag elements from the palette onto the window. Double-click an element to write its callback.";
    private static int windowCount;

    private readonly IGuiBuilderHost host;
    public EditorTab? Editor { get; private set; }
    private string? scriptPath;
    private readonly string scriptName;
    public GuiLibrary Library { get; private set; } = GuiLibrary.Empty;
    public GuiForm Form { get; private set; }
    /// The layout the editor text was last generated from or parsed into.
    private GuiForm syncedForm;
    /// The editor text after the last generation or parse.
    private string? syncedText;
    private bool syncScheduled;
    private bool syncInFlight;
    private bool waitingForEditable;
    private readonly List<Action> afterSync = [];
    private readonly List<(string Action, GuiForm Form)> undoStack = [];
    private readonly List<(string Action, GuiForm Form)> redoStack = [];
    private bool closed;

    public GuiCanvas Canvas { get; } = new();
    private readonly ScrollViewer scroll = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Enabled, ZoomMode = ZoomMode.Disabled,
    };
    private readonly Grid root = new();
    private readonly StackPanel palette = new() { Spacing = 1 };
    private readonly StackPanel inspector = new() { Spacing = 10, Padding = new Thickness(12, 8, 12, 16) };
    private readonly TextBlock status = new() { FontSize = 11.5, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly FontIcon statusIcon = new() { Glyph = "", FontSize = 13 };
    private readonly Dictionary<string, TextBox> geometryFields = [];
    private readonly Dictionary<string, MenuFlyoutItem> menuItems = [];

    /// The last status line (read by the smoke test).
    public string StatusText => status.Text;
    public bool CanUndo => undoStack.Count > 0;
    public bool CanRedo => redoStack.Count > 0;
    public string? UndoActionName => undoStack.Count > 0 ? undoStack[^1].Action : null;
    public nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    /// Opens the builder for an editor tab that holds a builder script.
    public GuiBuilderWindow(IGuiBuilderHost host, EditorTab editor)
    {
        this.host = host;
        Editor = editor;
        scriptPath = editor.Path;
        scriptName = editor.Name;
        Form = new GuiForm();
        syncedForm = Form;
        SetUp();
        LoadLibrary(() => Reparse(force: true));
    }

    /// Starts a new window class; the script tab is created by the first generation.
    public GuiBuilderWindow(IGuiBuilderHost host, string className)
    {
        this.host = host;
        Form = new GuiForm { ClassName = className, Title = className };
        syncedForm = Form;
        scriptName = $"{className}.py";
        SetUp();
        LoadLibrary(Sync);
    }

    private void SetUp()
    {
        WindowSupport.Prepare(this, "GUI Builder", 1180, 760, 760, 460, cascade: windowCount++);
        Build();
        UpdateTitle();
        SetStatus(DefaultHint);
        Closed += (_, _) => WindowClosed();
        Activated += (_, args) => { if (args.WindowActivationState != WindowActivationState.Deactivated) BecameActive(); };
    }

    /// Whether this builder edits `tab` (or the file it shows).
    public bool Edits(EditorTab tab)
    {
        if (Editor is not null && Editor == tab) return true;
        return tab.Path is { } path && scriptPath is { } current && string.Equals(System.IO.Path.GetFullPath(path), System.IO.Path.GetFullPath(current),
                                                                                    StringComparison.OrdinalIgnoreCase);
    }

    // MARK: Layout

    private void Build()
    {
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Background = Theme.Resource("StudioCanvasBrush");
        root.Children.Add(BuildMenu());
        var toolbar = BuildToolbar();
        Grid.SetRow(toolbar, 1);
        root.Children.Add(toolbar);

        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200), MinWidth = 160, MaxWidth = 300 });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 320 });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(300), MinWidth = 250, MaxWidth = 420 });
        Grid.SetRow(body, 2);
        root.Children.Add(body);

        // Element palette.
        var left = new Grid { Background = Theme.Resource("StudioCardHeaderBrush") };
        left.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        left.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        left.Children.Add(Caption("ELEMENTS", ""));
        var paletteScroll = new ScrollViewer { Content = palette, Padding = new Thickness(6, 4, 6, 8) };
        AutomationProperties.SetName(palette, "Elements");
        Grid.SetRow(paletteScroll, 1);
        left.Children.Add(paletteScroll);
        body.Children.Add(left);
        AddSplitter(body, 1);

        // Canvas and the floating status card.
        var center = new Grid();
        Grid.SetColumn(center, 2);
        body.Children.Add(center);
        Canvas.Host = this;
        scroll.Content = Canvas;
        scroll.Background = Theme.ModelBackground.Brush;
        scroll.SizeChanged += (_, _) => Canvas.UpdateSize();
        center.Children.Add(scroll);
        var hudRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        statusIcon.VerticalAlignment = VerticalAlignment.Center;
        status.VerticalAlignment = VerticalAlignment.Center;
        status.MaxWidth = 560;
        hudRow.Children.Add(statusIcon);
        hudRow.Children.Add(status);
        var hud = new Border
        {
            Style = (Style)Application.Current.Resources["StudioCardStyle"], Child = hudRow, Padding = new Thickness(10, 7, 12, 7),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(14),
            Translation = new System.Numerics.Vector3(0, 0, 16), Shadow = new ThemeShadow(),
        };
        center.Children.Add(hud);
        AddSplitter(body, 3);

        // Inspector.
        var right = new Grid { Background = Theme.Resource("StudioCardBrush") };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        right.Children.Add(Caption("INSPECTOR", ""));
        var inspectorScroll = new ScrollViewer { Content = inspector };
        AutomationProperties.SetName(inspector, "Inspector");
        Grid.SetRow(inspectorScroll, 1);
        right.Children.Add(inspectorScroll);
        Grid.SetColumn(right, 4);
        body.Children.Add(right);

        Content = root;
        root.ActualThemeChanged += (_, _) =>
        {
            Theme.Dark = root.ActualTheme == ElementTheme.Dark;
            scroll.Background = Theme.ModelBackground.Brush;
            RebuildPalette();
            RebuildInspector();
            Canvas.Redraw();
        };
        Theme.Dark = root.ActualTheme == ElementTheme.Dark;
        root.Loaded += (_, _) =>
        {
            Canvas.UpdateSize();
            Canvas.Focus(FocusState.Programmatic);
        };
        RebuildInspector();
    }

    private static void AddSplitter(Grid grid, int column)
    {
        var splitter = new Splitter();
        Grid.SetColumn(splitter, column);
        grid.Children.Add(splitter);
    }

    private static StackPanel Caption(string title, string glyph)
    {
        var caption = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(12, 10, 12, 6) };
        caption.Children.Add(new FontIcon { Glyph = glyph, FontSize = 11, Foreground = Theme.Resource("StudioMutedBrush") });
        caption.Children.Add(new TextBlock { Text = title, Style = (Style)Application.Current.Resources["StudioCaptionStyle"] });
        return caption;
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
                    // Text fields of the inspector keep their own clipboard and undo keys.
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
        Item(file, "save", "Save Script", SaveScript, VirtualKey.S, ctrl);
        Item(file, "script", "Show Script", ShowScript);
        Separator(file);
        Item(file, "run", "Run App", RunApp, VirtualKey.R, ctrl);
        Separator(file);
        Item(file, "close", "Close", Close, VirtualKey.W, ctrl);

        var edit = Submenu("Edit");
        Item(edit, "undo", "Undo", Undo, VirtualKey.Z, ctrl, canvasOnly: true);
        Item(edit, "redo", "Redo", Redo, VirtualKey.Y, ctrl, canvasOnly: true);
        Separator(edit);
        Item(edit, "cut", "Cut", Canvas.Cut, VirtualKey.X, ctrl, canvasOnly: true);
        Item(edit, "copy", "Copy", () => Canvas.Copy(), VirtualKey.C, ctrl, canvasOnly: true);
        Item(edit, "paste", "Paste", () => _ = Canvas.Paste(), VirtualKey.V, ctrl, canvasOnly: true);
        Item(edit, "duplicate", "Duplicate", () => _ = Canvas.Duplicate(), VirtualKey.D, ctrl, canvasOnly: true);
        Item(edit, "delete", "Delete", Canvas.Delete, text: "Del");
        Separator(edit);
        Item(edit, "selectAll", "Select All", Canvas.SelectAll, VirtualKey.A, ctrl, canvasOnly: true);

        var arrange = Submenu("Arrange");
        Item(arrange, "front", "Bring to Front", Canvas.BringToFront);
        Item(arrange, "back", "Send to Back", Canvas.SendToBack);

        // Ctrl+Shift+Z redoes as well; F5 runs like in the main window.
        var redo = new KeyboardAccelerator { Key = VirtualKey.Z, Modifiers = ctrlShift };
        redo.Invoked += (_, args) =>
        {
            if (FocusManager.GetFocusedElement(root.XamlRoot) is TextBox) return;
            args.Handled = true;
            Redo();
        };
        root.KeyboardAccelerators.Add(redo);
        var run = new KeyboardAccelerator { Key = VirtualKey.F5 };
        run.Invoked += (_, args) =>
        {
            args.Handled = true;
            RunApp();
        };
        root.KeyboardAccelerators.Add(run);
        // The items are loaded each time their menu opens.
        foreach (var top in new[] { edit, arrange })
        {
            foreach (var entry in top.Items.OfType<MenuFlyoutItem>()) entry.Loaded += (_, _) => UpdateMenuState();
        }
        return bar;
    }

    /// Enables the Edit and Arrange items like the menu validation on macOS.
    private void UpdateMenuState()
    {
        void Enable(string key, bool value)
        {
            if (menuItems.TryGetValue(key, out var item)) item.IsEnabled = value;
        }
        var selected = Canvas.Selection.Count > 0;
        Enable("undo", CanUndo);
        Enable("redo", CanRedo);
        foreach (var key in new[] { "cut", "copy", "duplicate", "delete", "front", "back" }) Enable(key, selected);
        Enable("paste", GuiClipboard.HasContent);
        Enable("selectAll", Form.Widgets.Count > 0);
    }

    private CommandBar BuildToolbar()
    {
        var bar = new CommandBar
        {
            DefaultLabelPosition = CommandBarDefaultLabelPosition.Right, IsDynamicOverflowEnabled = true,
            HorizontalAlignment = HorizontalAlignment.Left, Background = Theme.Transparent,
        };
        AppBarButton Tool(string label, string glyph, Action action, string tip)
        {
            var button = new AppBarButton { Label = label, Icon = new FontIcon { Glyph = glyph } };
            ToolTipService.SetToolTip(button, tip);
            button.Click += (_, _) => action();
            bar.PrimaryCommands.Add(button);
            return button;
        }
        Tool("Save", "", SaveScript, "Save the script (Ctrl+S)");
        Tool("Script", "", ShowScript, "Show the script in the editor");
        bar.PrimaryCommands.Add(new AppBarSeparator());
        Tool("Delete", "", Canvas.Delete, "Delete the selected elements (Del)");
        Tool("Bring to Front", "", Canvas.BringToFront, "Draw the selected elements above the others");
        bar.PrimaryCommands.Add(new AppBarSeparator());
        Tool("Run App", "", RunApp, "Run the window in the session (Ctrl+R, F5)").Foreground = Theme.Resource("StudioAccentBrush");
        return bar;
    }

    private void UpdateTitle()
    {
        var name = Editor?.DisplayName ?? (scriptPath is { } path ? System.IO.Path.GetFileName(path) : scriptName);
        Title = $"GUI Builder – {name}";
    }

    private enum StatusKind { Info, Warning, Error }

    private void SetStatus(string text, StatusKind kind = StatusKind.Info)
    {
        status.Text = text;
        status.Foreground = kind == StatusKind.Error ? Theme.Danger.Brush : Theme.Text.Brush;
        statusIcon.Glyph = kind switch { StatusKind.Error => "", StatusKind.Warning => "", _ => "" };
        statusIcon.Foreground = kind switch
        {
            StatusKind.Error => Theme.Danger.Brush, StatusKind.Warning => Theme.Amber.Brush, _ => Theme.Accent.Brush,
        };
    }

    // MARK: Library

    private async void LoadLibrary(Action next)
    {
        SetStatus("Waiting for Python…");
        var reply = await host.GuiRequest("gui_library", []);
        if (closed) return;
        if (!reply.Ok)
        {
            SetStatus($"The element library is unavailable: {reply.Message}", StatusKind.Error);
            return;
        }
        if (GuiLibrary.From(reply.Result) is not { } library) return;
        Library = library;
        RebuildPalette();
        Canvas.Redraw();
        SetStatus(DefaultHint);
        next();
    }

    /// Segoe Fluent Icons glyph of a palette entry.
    private static string Glyph(string type) => type switch
    {
        "Label" => "", "Button" => "", "Checkbox" => "", "Radio" => "", "Slider" => "",
        "Entry" => "", "Spinbox" => "", "Dropdown" => "", "TextArea" => "", "ListBox" => "",
        "Table" => "", "ProgressBar" => "", "Separator" => "", "Group" => "", "Tabs" => "",
        "Canvas" => "", "Plot" => "", _ => "",
    };

    private void RebuildPalette()
    {
        palette.Children.Clear();
        foreach (var category in Library.Categories)
        {
            palette.Children.Add(new TextBlock
            {
                Text = category.ToUpperInvariant(), FontSize = 10.5, FontWeight = FontWeights.Bold, CharacterSpacing = 60,
                Foreground = Theme.Muted.Brush, Margin = new Thickness(4, 10, 4, 4),
            });
            foreach (var spec in Library.Widgets.Where(widget => widget.Category == category)) palette.Children.Add(PaletteRow(spec));
        }
    }

    private Border PaletteRow(GuiWidgetSpec spec)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(new FontIcon { Glyph = Glyph(spec.Type), FontSize = 13, Foreground = Theme.Accent.Brush, Width = 18 });
        row.Children.Add(new TextBlock { Text = spec.Label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var item = new Border
        {
            Child = row, Padding = new Thickness(6, 5, 6, 5), CornerRadius = new CornerRadius(5), Background = Theme.Transparent,
            CanDrag = true, Tag = spec.Type,
        };
        ToolTipService.SetToolTip(item, $"{spec.Label} – drag onto the window");
        AutomationProperties.SetName(item, spec.Label);
        item.PointerEntered += (_, _) => item.Background = Theme.Resource("StudioAccentSoftBrush");
        item.PointerExited += (_, _) => item.Background = Theme.Transparent;
        item.DragStarting += (_, args) =>
        {
            args.Data.Properties[GuiCanvas.WidgetTypeProperty] = spec.Type;
            args.Data.SetText(spec.Type);
            args.Data.RequestedOperation = DataPackageOperation.Copy;
        };
        item.DoubleTapped += (_, _) => InsertFromPalette(spec.Type);
        return item;
    }

    /// Double-click on a palette entry: inserts the element into the window.
    public void InsertFromPalette(string type)
    {
        var content = Canvas.WindowContentRect;
        var offset = Form.Widgets.Count % 6 * 16;
        CanvasInsert(type, new Point(content.X + 100 + offset, content.Y + 40 + offset));
        Canvas.Focus(FocusState.Programmatic);
    }

    // MARK: Canvas host

    public Size CanvasViewport => new(scroll.ViewportWidth, scroll.ViewportHeight);

    public void CanvasPreview(GuiForm form)
    {
        Form = form;
        Canvas.Redraw();
        RefreshGeometryFields();
    }

    public void CanvasCommit(GuiForm form, GuiForm before, string action)
    {
        if (form.Same(before))
        {
            Form = form;
            Canvas.Redraw();
            return;
        }
        // One undo step per change.
        undoStack.Add((action, before));
        redoStack.Clear();
        Form = form;
        Canvas.Select(Canvas.Selection);  // drops deleted widgets
        Canvas.UpdateSize();
        RebuildInspector();
        ScheduleSync();
    }

    public void Undo()
    {
        if (undoStack.Count == 0)
        {
            WindowSupport.Beep();
            return;
        }
        var (action, form) = undoStack[^1];
        undoStack.RemoveAt(undoStack.Count - 1);
        redoStack.Add((action, Form));
        Restore(form);
    }

    public void Redo()
    {
        if (redoStack.Count == 0)
        {
            WindowSupport.Beep();
            return;
        }
        var (action, form) = redoStack[^1];
        redoStack.RemoveAt(redoStack.Count - 1);
        undoStack.Add((action, Form));
        Restore(form);
    }

    private void Restore(GuiForm form)
    {
        Form = form.Clone();
        Canvas.Select(Canvas.Selection);
        Canvas.UpdateSize();
        RebuildInspector();
        ScheduleSync();
    }

    public void CanvasInsert(string type, Point point)
    {
        if (Library.Spec(type) is not { } spec) return;
        var before = Form.Clone();
        var next = Form.Clone();
        var placement = Canvas.Placement(type, point);
        var props = spec.Props.ToDictionary(prop => prop.Name, prop => prop.DefaultValue);
        var name = next.UniqueName(spec.Prefix);
        if (type == "Button") props["text"] = "Button";
        var uid = next.MakeUid();
        next.Widgets.Add(new GuiWidget(uid, name, type, placement.Frame, "LT", props, [], placement.Parent, placement.Page));
        CanvasCommit(next, before, $"Add {spec.Label}");
        Canvas.Select([uid]);
    }

    public void CanvasSelectionChanged()
    {
        RebuildInspector();
        UpdateMenuState();
    }

    public void CanvasOpen(int uid)
    {
        if (Form.Widget(uid) is not { } widget || Library.Spec(widget.Type)?.Events.FirstOrDefault() is not { } first)
        {
            SetStatus("This element has no events.", StatusKind.Warning);
            return;
        }
        Connect(first.Name, uid);
    }

    /// Gives the event a callback (default name when empty) and shows its method in the script.
    private void Connect(string eventName, int? uid)
    {
        string callback;
        if (uid is { } id)
        {
            if (Form.Widget(id) is not { } widget) return;
            callback = widget.Events.GetValueOrDefault(eventName) ?? "";
            if (callback.Length == 0)
            {
                callback = $"on_{widget.Name}_{eventName}";
                var name = callback;
                Change("Connect Callback", form =>
                {
                    if (form.Index(id) is { } index) form.Widgets[index].Events[eventName] = name;
                });
            }
        }
        else
        {
            callback = Form.Events.GetValueOrDefault(eventName) ?? "";
            if (callback.Length == 0)
            {
                callback = eventName == "start" ? "setup" : $"on_{eventName}";
                var name = callback;
                Change("Connect Callback", form => form.Events[eventName] = name);
            }
        }
        WhenSynced(() =>
        {
            if (Editor is not { } editor) return;
            host.GuiShow(editor);
            if (!editor.RevealDefinition(callback)) SetStatus($"The method {callback} was not found in the script.", StatusKind.Warning);
        });
    }

    // MARK: Script synchronisation

    private async void ScheduleSync()
    {
        if (syncScheduled) return;
        syncScheduled = true;
        await Task.Delay(250);
        syncScheduled = false;
        Sync();
    }

    private bool NeedsSync => syncedText is null || !Form.Same(syncedForm) || syncScheduled;

    /// Runs `action` once the script reflects the current layout.
    public void WhenSynced(Action action)
    {
        if (!NeedsSync && !syncInFlight && Editor is not null)
        {
            action();
            return;
        }
        afterSync.Add(action);
        if (!syncScheduled && !syncInFlight) Sync();
    }

    /// Awaitable form of `WhenSynced` (smoke test).
    public Task Synced()
    {
        var done = new TaskCompletionSource();
        WhenSynced(() => done.TrySetResult());
        return done.Task;
    }

    /// The tab is read-only while a script runs; the builder catches up afterwards.
    public void EditorBecameEditable()
    {
        if (!waitingForEditable) return;
        waitingForEditable = false;
        Sync();
    }

    private EditorTab? CurrentEditor(string? text)
    {
        if (Editor is not null) return Editor;
        if (scriptPath is null && text is null) return null;
        var tab = host.GuiEditor(scriptPath, scriptName, text ?? "");
        Editor = tab;
        scriptPath = tab.Path;
        UpdateTitle();
        return tab;
    }

    private async void Sync()
    {
        if (Library.Widgets.Count == 0 || syncInFlight) return;
        var existing = CurrentEditor(null);
        if (existing is not null && !existing.IsEditable)
        {
            waitingForEditable = true;
            SetStatus("The script is running; the builder updates it when the run ends.", StatusKind.Warning);
            return;
        }
        var source = existing?.Text ?? "";
        var sent = Form.Clone();
        var parameters = new JsonObject { ["layout"] = sent.Layout, ["renames"] = sent.Renames(syncedForm) };
        if (source.Length > 0) parameters["source"] = source;
        syncInFlight = true;
        var reply = await host.GuiRequest("gui_generate", parameters);
        syncInFlight = false;
        if (!reply.Ok)
        {
            afterSync.Clear();
            if (!closed) SetStatus(Clean(reply.Message), StatusKind.Error);
            return;
        }
        if (reply.Result.Str("source") is not { } text) return;
        if (CurrentEditor(text) is not { } tab) return;
        if (existing is not null)
        {
            if (tab.Text != source)
            {
                // Edited meanwhile: generate again.
                Sync();
                return;
            }
            if (!tab.IsEditable)
            {
                waitingForEditable = true;
                return;
            }
            tab.ReplaceText(text);
        }
        syncedText = tab.Text;
        syncedForm = sent;
        Report(reply.Result, sent.Widgets.Count);
        if (!Form.Same(sent))
        {
            Sync();
            return;
        }
        var actions = afterSync.ToList();
        afterSync.Clear();
        foreach (var action in actions) action();
    }

    private void Report(JsonObject value, int elements)
    {
        var warnings = value.Strings("warnings");
        var orphaned = value.Strings("orphaned");
        if (orphaned.Count > 0) SetStatus($"No longer connected (kept in the script): {string.Join(", ", orphaned)}", StatusKind.Warning);
        else if (warnings.Count > 0) SetStatus(warnings[0], StatusKind.Warning);
        else SetStatus($"Script updated · {elements} element(s)");
    }

    private static string Clean(string message)
    {
        foreach (var prefix in new[] { "GuiScriptError: ", "_GuiError: ", "ValueError: " })
        {
            if (message.StartsWith(prefix, StringComparison.Ordinal)) return message[prefix.Length..];
        }
        return message;
    }

    /// Reads the layout from the script again when it was edited outside the builder.
    private async void Reparse(bool force = false)
    {
        if (Library.Widgets.Count == 0 || syncInFlight || CurrentEditor(null) is not { } editor) return;
        var text = editor.Text;
        if (!force && (text == syncedText || NeedsSync)) return;
        var reply = await host.GuiRequest("gui_parse", new JsonObject { ["source"] = text });
        if (closed) return;
        if (!reply.Ok)
        {
            SetStatus(Clean(reply.Message), StatusKind.Error);
            return;
        }
        if (reply.Result.Obj("layout") is not { } layout) return;
        var parsed = new GuiForm(layout);
        if (force || parsed.LayoutJson != Form.LayoutJson)
        {
            Form = parsed;
            undoStack.Clear();
            redoStack.Clear();
            Canvas.Select([]);
        }
        syncedForm = Form;
        syncedText = text;
        Canvas.UpdateSize();
        RebuildInspector();
        if (reply.Result.Strings("warnings") is { Count: > 0 } warnings) SetStatus(warnings[0], StatusKind.Warning);
    }

    // MARK: Actions

    public void RunApp() => WhenSynced(() => { if (Editor is { } editor) host.GuiRun(editor); });

    public void SaveScript() => WhenSynced(() =>
    {
        if (Editor is not { } editor) return;
        host.GuiSave(editor, this, () =>
        {
            scriptPath = editor.Path;
            UpdateTitle();
        });
    });

    public void ShowScript() => WhenSynced(() => { if (Editor is { } editor) host.GuiShow(editor); });

    // MARK: Window

    private void BecameActive()
    {
        if (closed) return;
        if (Editor is { } editor && editor.Path != scriptPath)
        {
            scriptPath = editor.Path;
            UpdateTitle();
        }
        UpdateTitle();
        Reparse();
    }

    private void WindowClosed()
    {
        if (closed) return;
        if (NeedsSync && Editor is not null) Sync();
        closed = true;
        host.GuiBuilderClosed(this);
    }

    // MARK: Inspector

    private void RebuildInspector()
    {
        inspector.Children.Clear();
        geometryFields.Clear();
        var selected = Canvas.Selection.Select(Form.Widget).OfType<GuiWidget>().OrderBy(widget => Form.Index(widget.Uid) ?? 0).ToList();
        if (selected.Count > 1) BuildMultipleInspector(selected);
        else if (selected.Count == 1) BuildWidgetInspector(selected[0]);
        else BuildWindowInspector();
    }

    private void Section(string title)
    {
        inspector.Children.Add(new TextBlock
        {
            Text = title.ToUpperInvariant(), FontSize = 10, FontWeight = FontWeights.Bold, CharacterSpacing = 80,
            Foreground = Theme.Muted.Brush, Margin = new Thickness(0, inspector.Children.Count > 0 ? 8 : 0, 0, 0),
        });
    }

    private void Rows(IEnumerable<(string Title, FrameworkElement View)> rows)
    {
        var list = rows.ToList();
        if (list.Count == 0) return;
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 6 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var index = 0; index < list.Count; index++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock
            {
                Text = list[index].Title, FontSize = 11.5, Foreground = Theme.Muted.Brush, TextAlignment = TextAlignment.Right,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
            };
            Grid.SetRow(label, index);
            grid.Children.Add(label);
            var view = list[index].View;
            Grid.SetRow(view, index);
            Grid.SetColumn(view, 1);
            grid.Children.Add(view);
        }
        inspector.Children.Add(grid);
    }

    /// A text field that reports its value on Enter or when it loses the focus (once per change).
    private static TextBox Field(string value, Action<string> action, string placeholder = "", bool mono = false, string? name = null)
    {
        var box = new TextBox
        {
            Text = value, PlaceholderText = placeholder, FontSize = 12, IsSpellCheckEnabled = false, MinHeight = 28,
            Padding = new Thickness(8, 4, 8, 4), Tag = value,
        };
        if (mono) box.FontFamily = Drawing.Mono;
        if (name is not null) AutomationProperties.SetName(box, name);
        void Commit()
        {
            if (box.Text == box.Tag as string) return;
            box.Tag = box.Text;
            action(box.Text);
        }
        box.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            args.Handled = true;
            Commit();
        };
        box.LostFocus += (_, _) => Commit();
        return box;
    }

    private TextBox NumberField(string key, double value, Action<double> action)
    {
        var box = Field(Rounded(value), text =>
        {
            if (double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) action(number);
            else RefreshGeometryFields();
        }, mono: true, name: key);
        box.Width = 64;
        box.TextAlignment = TextAlignment.Right;
        geometryFields[key] = box;
        return box;
    }

    private static string Rounded(double value) =>
        ((long)Math.Round(value, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);

    private static CheckBox Check(string title, bool value, Action<bool> action)
    {
        var box = new CheckBox { Content = title, IsChecked = value, MinWidth = 0, FontSize = 11.5, Padding = new Thickness(4, 0, 6, 0) };
        box.Click += (_, _) => action(box.IsChecked == true);
        return box;
    }

    private static ComboBox Choice(IReadOnlyList<string> choices, string value, Action<string> action)
    {
        var box = new ComboBox { FontSize = 12, MinWidth = 120 };
        foreach (var choice in choices) box.Items.Add(choice);
        box.SelectedItem = choices.Contains(value) ? value : null;
        box.SelectionChanged += (_, _) => { if (box.SelectedItem is string selected) action(selected); };
        return box;
    }

    private static Button SmallButton(string glyph, string tip, Action action)
    {
        var button = new Button
        {
            Content = new FontIcon { Glyph = glyph, FontSize = 14 }, Style = (Style)Application.Current.Resources["StudioIconButtonStyle"],
            Foreground = Theme.Accent.Brush,
        };
        ToolTipService.SetToolTip(button, tip);
        AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => action();
        return button;
    }

    private static StackPanel Pair(FrameworkElement a, FrameworkElement b)
    {
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        stack.Children.Add(a);
        stack.Children.Add(b);
        return stack;
    }

    private TextBlock Hint(string text, bool mono = false)
    {
        var hint = new TextBlock
        {
            Text = text, FontSize = mono ? 10.5 : 11, Foreground = Theme.Muted.Brush, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = mono,
        };
        if (mono) hint.FontFamily = Drawing.Mono;
        inspector.Children.Add(hint);
        return hint;
    }

    /// Applies `change` as one undoable step (no step when nothing changed).
    private void Change(string action, Action<GuiForm> change)
    {
        var before = Form.Clone();
        var next = Form.Clone();
        change(next);
        CanvasCommit(next, before, action);
    }

    /// Renames an element; callbacks still carrying the default name (`on_<old>_<event>`) follow it.
    public void RenameWidget(int uid, string name) => Change("Rename Element", form =>
    {
        if (form.Index(uid) is not { } index) return;
        var widget = form.Widgets[index];
        var old = widget.Name;
        widget.Name = name;
        foreach (var (eventName, callback) in widget.Events.ToList())
        {
            if (callback != $"on_{old}_{eventName}") continue;
            var renamed = $"on_{name}_{eventName}";
            if (!form.UsedNames.Contains(renamed)) widget.Events[eventName] = renamed;
        }
    });

    private bool ValidName(string name, string current)
    {
        if (name == current) return true;
        if (!GuiForm.IsIdentifier(name) || name.StartsWith('_'))
        {
            SetStatus($"“{name}” is not a valid Python name.", StatusKind.Error);
            return false;
        }
        if (Form.UsedNames.Contains(name))
        {
            SetStatus($"The name “{name}” is already used.", StatusKind.Error);
            return false;
        }
        return true;
    }

    private void BuildWindowInspector()
    {
        Section("Window");
        Rows([
            ("Class", Field(Form.ClassName, value =>
            {
                var name = value.Trim();
                if (!GuiForm.IsIdentifier(name))
                {
                    SetStatus($"“{name}” is not a valid class name.", StatusKind.Error);
                    RebuildInspector();
                    return;
                }
                Change("Rename Class", form => form.ClassName = name);
            }, mono: true, name: "Class")),
            ("Title", Field(Form.Title, value => Change("Window Title", form => form.Title = value), name: "Title")),
            ("Size", Pair(NumberField("width", Form.Width, value => Change("Window Size", form => form.Width = Math.Max(80, value))),
                          NumberField("height", Form.Height, value => Change("Window Size", form => form.Height = Math.Max(60, value))))),
            ("", Check("Resizable", Form.Resizable, value => Change("Window Resizable", form => form.Resizable = value))),
        ]);
        Section("Window Events");
        Rows(Library.WindowEvents.Select(spec => (spec.Label, EventRow(spec.Name, Form.Events.GetValueOrDefault(spec.Name) ?? "", null,
                                                                         spec.Name == "start" ? "setup" : $"on_{spec.Name}"))));
        Hint("Select an element to edit it. Callbacks become methods of the class; the builder adds new ones and never deletes your code.");
    }

    private void RefreshGeometryFields()
    {
        var selected = Canvas.Selection.Count == 1 ? Form.Widget(Canvas.Selection.First()) : null;
        var values = selected is { } widget
            ? new Dictionary<string, double> { ["x"] = widget.X, ["y"] = widget.Y, ["w"] = widget.Width, ["h"] = widget.Height }
            : new Dictionary<string, double> { ["width"] = Form.Width, ["height"] = Form.Height };
        foreach (var (key, value) in values)
        {
            if (!geometryFields.TryGetValue(key, out var box)) continue;
            box.Text = Rounded(value);
            box.Tag = box.Text;
        }
    }

    private FrameworkElement EventRow(string eventName, string callback, int? uid, string placeholder)
    {
        var field = Field(callback, value =>
        {
            var name = value.Trim();
            if (name.Length > 0 && (!GuiForm.IsIdentifier(name) || name.StartsWith('_')))
            {
                SetStatus($"“{name}” is not a valid method name.", StatusKind.Error);
                RebuildInspector();
                return;
            }
            Change(name.Length == 0 ? "Disconnect Callback" : "Set Callback", form =>
            {
                if (uid is { } id)
                {
                    if (form.Index(id) is { } index) form.Widgets[index].Events[eventName] = name;
                }
                else
                {
                    form.Events[eventName] = name;
                }
            });
        }, placeholder, mono: true, name: $"Callback {eventName}");
        var go = SmallButton("", "Show the callback in the script (creates it if needed)", () => Connect(eventName, uid));
        var grid = new Grid { ColumnSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(field);
        Grid.SetColumn(go, 1);
        grid.Children.Add(go);
        return grid;
    }

    private void BuildWidgetInspector(GuiWidget widget)
    {
        if (Library.Spec(widget.Type) is not { } spec) return;
        var uid = widget.Uid;
        Section(spec.Label);
        void Edit(string action, Action<GuiWidget> body) => Change(action, form =>
        {
            if (form.Index(uid) is { } index) body(form.Widgets[index]);
        });
        Rows([
            ("Name", Field(widget.Name, value =>
            {
                var name = value.Trim();
                if (!ValidName(name, widget.Name))
                {
                    RebuildInspector();
                    return;
                }
                RenameWidget(uid, name);
            }, mono: true, name: "Name")),
            ("Position", Pair(NumberField("x", widget.X, value => Edit("Move Element", item => item.X = value)),
                              NumberField("y", widget.Y, value => Edit("Move Element", item => item.Y = value)))),
            ("Size", Pair(NumberField("w", widget.Width, value => Edit("Resize Element", item => item.Width = Math.Max(4, value))),
                          NumberField("h", widget.Height, value => Edit("Resize Element", item => item.Height = Math.Max(2, value))))),
            ("Anchors", AnchorControl(widget)),
        ]);
        if (spec.Props.Count > 0)
        {
            Section("Properties");
            Rows(spec.Props.Select(prop =>
            {
                var value = widget.Props.GetValueOrDefault(prop.Name) ?? prop.DefaultValue;
                void Setter(string text) => Edit($"Change {prop.Label}", item => item.Props[prop.Name] = text);
                FrameworkElement control = prop.Kind switch
                {
                    "bool" => Check("", value == "true", on => Setter(on ? "true" : "false")),
                    "choice" => Choice(prop.Choices, value, Setter),
                    "number" => Field(value, text =>
                    {
                        var trimmed = text.Trim();
                        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                        {
                            SetStatus($"{prop.Label} must be a number.", StatusKind.Error);
                            RebuildInspector();
                            return;
                        }
                        Setter(trimmed);
                    }, mono: true, name: prop.Label),
                    "list" => Field(value, Setter, "comma-separated", name: prop.Label),
                    _ => Field(value, Setter, name: prop.Label),
                };
                return (prop.Label, control);
            }));
        }
        if (spec.Events.Count > 0)
        {
            Section("Events");
            Rows(spec.Events.Select(item => (item.Label, EventRow(item.Name, widget.Events.GetValueOrDefault(item.Name) ?? "", uid,
                                                                  $"on_{widget.Name}_{item.Name}"))));
        }
        Hint(AccessHint(widget), mono: true);
    }

    /// How callbacks reach the widget and its value.
    private static string AccessHint(GuiWidget widget)
    {
        var name = widget.Name;
        return widget.Type switch
        {
            "Entry" or "Spinbox" or "Dropdown" or "Slider" or "Checkbox" or "ProgressBar" => $"self.{name}\nself.{name}_var.get() / .set(…)",
            "Radio" => $"self.{name}\nself.{widget.Props.GetValueOrDefault("group") ?? "choice"}_var.get()",
            "Plot" => $"self.{name}_ax.plot(x, y)\nself.{name}_canvas.draw_idle()",
            "TextArea" => $"self.{name}.get('1.0', 'end-1c')",
            "ListBox" => $"self.{name}.curselection()",
            "Table" => $"self.{name}.insert('', 'end', values=(…))",
            "Tabs" => $"self.{name}_page1 … (page frames)",
            _ => $"self.{name}",
        };
    }

    private StackPanel AnchorControl(GuiWidget widget)
    {
        var uid = widget.Uid;
        var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var (letter, title) in new[] { ("L", "left"), ("T", "top"), ("R", "right"), ("B", "bottom") })
        {
            var box = Check(letter, widget.Anchors.Contains(letter, StringComparison.Ordinal), on => Change("Change Anchors", form =>
            {
                if (form.Index(uid) is not { } index) return;
                var anchors = form.Widgets[index].Anchors.Replace(letter, "", StringComparison.Ordinal);
                if (on) anchors += letter;
                form.Widgets[index].Anchors = new string("LRTB".Where(anchors.Contains).ToArray());
            }));
            ToolTipService.SetToolTip(box, $"Keep the distance to the {title} edge when the window is resized");
            stack.Children.Add(box);
        }
        return stack;
    }

    private void BuildMultipleInspector(List<GuiWidget> widgets)
    {
        Section($"{widgets.Count} Elements");
        var uids = widgets.Select(widget => widget.Uid).ToHashSet();
        Button Align(string title, string glyph, Action<GuiWidget, Rect> transform) => SmallButton(glyph, title, () =>
        {
            if (Form.Widget(widgets[0].Uid) is not { } first) return;
            var reference = first.Frame;
            Change(title, form =>
            {
                foreach (var widget in form.Widgets.Where(widget => uids.Contains(widget.Uid))) transform(widget, reference);
            });
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        row.Children.Add(Align("Align Left Edges", "", (widget, reference) => widget.X = reference.Left));
        row.Children.Add(Align("Align Centers", "", (widget, reference) => widget.X = reference.X + reference.Width / 2 - widget.Width / 2));
        row.Children.Add(Align("Align Right Edges", "", (widget, reference) => widget.X = reference.Right - widget.Width));
        row.Children.Add(Align("Align Top Edges", "", (widget, reference) => widget.Y = reference.Top));
        row.Children.Add(Align("Align Bottom Edges", "", (widget, reference) => widget.Y = reference.Bottom - widget.Height));
        row.Children.Add(Align("Same Width", "", (widget, reference) => widget.Width = reference.Width));
        row.Children.Add(Align("Same Height", "", (widget, reference) => widget.Height = reference.Height));
        inspector.Children.Add(row);
        Hint("Alignment uses the first selected element as reference.");
    }
}
