using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Controls;

namespace PyCalcuraStudio;

/// GUI builder windows (the GUI builder part of IDEWindowController): File menu entries, the toolbar button and the
/// host of the builder windows.
public sealed partial class MainWindow : IGuiBuilderHost
{
    private readonly List<GuiBuilderWindow> guiBuilders = [];
    private AppBarButton? guiButton;

    public IReadOnlyList<GuiBuilderWindow> GuiBuilders => guiBuilders;

    partial void InitGui()
    {
        var button = new AppBarButton { Label = "GUI", Icon = new FontIcon { Glyph = "" } };
        ToolTipService.SetToolTip(button, "Design the window of the current GUI script, or start a new GUI");
        button.Click += (_, _) => OpenGuiBuilder();
        // After Import, like the tools group on macOS.
        var index = Toolbar.PrimaryCommands.IndexOf(ImportButton);
        Toolbar.PrimaryCommands.Insert(index < 0 ? Toolbar.PrimaryCommands.Count : index + 1, button);
        guiButton = button;
    }

    partial void GuiFileMenu(MenuBarItem files, MenuItemFactory item)
    {
        item(files, "newGui", "New GUI…", NewGui);
        item(files, "openGui", "Open in GUI Builder", OpenGuiBuilder);
    }

    partial void UpdateGuiControls()
    {
        if (menuItems.TryGetValue("openGui", out var open)) open.IsEnabled = SelectedTab is not null;
        if (guiButton is not null) guiButton.IsEnabled = SelectedTab is not null;
        // A builder waiting for its script tab to become editable catches up now.
        if (DebugState == DebugStateKind.Idle && !AppRunning)
        {
            foreach (var builder in guiBuilders.ToList()) builder.EditorBecameEditable();
        }
    }

    private async void NewGui()
    {
        var value = await Prompt("New GUI", "Name of the window class. The builder creates a Python script with this class; "
                                 + "you then write the callbacks.", "MyApp", "Create");
        if (value is null) return;
        var name = value.Trim();
        if (!GuiForm.IsIdentifier(name))
        {
            ShowError($"“{name}” is not a valid Python class name.", "Could not create the GUI");
            return;
        }
        NewGuiBuilder(name);
    }

    private GuiBuilderWindow NewGuiBuilder(string className)
    {
        var builder = new GuiBuilderWindow(this, className);
        guiBuilders.Add(builder);
        builder.Activate();
        return builder;
    }

    /// Opens the builder of the selected tab: its open builder, a new one for a builder script, or a new GUI.
    private void OpenGuiBuilder()
    {
        if (SelectedTab is not { } editor)
        {
            NewGui();
            return;
        }
        if (guiBuilders.FirstOrDefault(builder => builder.Edits(editor)) is { } existing)
        {
            existing.Activate();
            return;
        }
        if (!IsGuiScript(editor.Text))
        {
            NewGui();
            return;
        }
        var opened = new GuiBuilderWindow(this, editor);
        guiBuilders.Add(opened);
        opened.Activate();
    }

    public async Task<Reply> GuiRequest(string method, JsonObject parameters)
    {
        if (!WorkerReady) return new Reply(null, new WorkerError("Python is not ready yet."));
        return await Request(method, parameters);
    }

    public EditorTab GuiEditor(string? path, string name, string text)
    {
        if (path is not null)
        {
            if (OpenEditor(path) is { } existing) return existing;
            if (OpenScript(path, reportError: false) && OpenEditor(path) is { } opened) return opened;
        }
        var editor = new EditorTab(null, name, text, isDirty: true);
        AddEditor(editor);
        return editor;
    }

    public void GuiShow(EditorTab editor)
    {
        if (!tabs.Contains(editor)) AddEditor(editor);
        Editors.SelectedItem = editor.Item;
        ShowSelectedEditor();
        Activate();
        editor.Focus();
    }

    public void GuiRun(EditorTab editor)
    {
        if (!WorkerReady || Busy)
        {
            AppendOutput(AppRunning ? "The app is already running.\n" : "Python is busy; run the GUI when it is ready.\n", true);
            return;
        }
        if (!tabs.Contains(editor)) AddEditor(editor);
        Editors.SelectedItem = editor.Item;
        ShowSelectedEditor();
        RunScript();
    }

    public void GuiSave(EditorTab editor, GuiBuilderWindow builder, Action completion)
    {
        if (DebugState != DebugStateKind.Idle || AppRunning)
        {
            AppendOutput("Stop the running script before saving.\n", true);
            return;
        }
        if (editor.Path is { } path)
        {
            Save(editor, path);
            completion();
            return;
        }
        if (FileDialogs.SaveFile(builder.Handle, ActiveDirectory, editor.Name, [PythonFilter]) is not { } destination) return;
        Save(editor, destination);
        completion();
    }

    public void GuiBuilderClosed(GuiBuilderWindow builder) => guiBuilders.Remove(builder);
}
