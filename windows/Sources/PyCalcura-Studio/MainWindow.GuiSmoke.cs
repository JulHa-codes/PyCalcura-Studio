using System.Text;
using Windows.Foundation;

namespace PyCalcuraStudio;

/// `--smoke-tool gui`: scripted check of the GUI builder (the counterpart of GuiSmokeTest.swift). Creates a window
/// class, inserts elements (one inside a Tabs page), connects a callback by double-click, edits the user code in the
/// editor, renames the button (the user code and the callback follow), undoes and redoes, saves, runs the window in
/// the session (the console is used while it is open, the callback changes the workspace) and reopens the saved
/// script in a new builder. Then the canvas through its pointer entry points and commands: click selection, copy and
/// paste, dragging into a Tabs page, resizing with a handle, duplicate, a context menu entry, and deleting (the
/// orphaned callback is reported) with undo.
public sealed partial class MainWindow
{
    private sealed class GuiSmokeFailure(string message) : Exception(message);

    partial void StartGuiSmoke(string tool, string? file, ref bool started)
    {
        if (tool != "gui") return;
        started = true;
        RunGuiSmoke();
    }

    private static void GuiCheck(bool condition, string message)
    {
        if (!condition) throw new GuiSmokeFailure(message);
    }

    /// Polls `condition` every 50 ms.
    private static async Task GuiWait(string what, Func<bool> condition, int attempts = 200)
    {
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        throw new GuiSmokeFailure($"Waiting for {what} timed out");
    }

    /// Waits until the builder's script reflects its layout.
    private static async Task GuiSynced(GuiBuilderWindow builder, string what)
    {
        var synced = builder.Synced();
        if (await Task.WhenAny(synced, Task.Delay(TimeSpan.FromSeconds(30))) != synced)
        {
            throw new GuiSmokeFailure($"The script was not updated ({what}): {builder.StatusText}");
        }
    }

    private async void RunGuiSmoke()
    {
        GuiClipboard.UseSystem = false;
        _ = Task.Delay(TimeSpan.FromSeconds(150)).ContinueWith(_ => DispatcherQueue.TryEnqueue(() => FinishSmoke($"gui: Timed out ({smokeStep})")));
        try
        {
            var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"pycalcura-studio-gui-smoke-{Guid.NewGuid()}");
            Directory.CreateDirectory(directory);
            smokeDirectory = directory;
            smokeStep = "gui library";
            var builder = NewGuiBuilder("SmokeApp");
            await GuiWait("library and first script", () => builder.Editor is not null);

            smokeStep = "gui insert";
            var button = await GuiSmokeInsert(builder);
            smokeStep = "gui user code";
            await GuiSmokeEditUserCode(builder);
            smokeStep = "gui rename";
            await GuiSmokeRename(builder, button);
            smokeStep = "gui undo";
            await GuiSmokeUndoRedo(builder, button);
            smokeStep = "gui save and run";
            await GuiSmokeSaveAndRun(builder, directory);
            smokeStep = "gui reopen";
            var reopened = await GuiSmokeReopen(builder);
            smokeStep = "gui canvas";
            await GuiSmokeCanvas(reopened);
            smokeSuccessLine = "PYCALCURA_STUDIO_SMOKE_OK gui insert tabs-page callback user-code rename undo redo save run console "
                               + "workspace reopen canvas";
            FinishSmoke(null);
        }
        catch (Exception error)
        {
            FinishSmoke($"gui: {error.Message}");
        }
    }

    private static string GuiText(GuiBuilderWindow builder) => builder.Editor?.Text ?? "";

    private static async Task<int> GuiSmokeInsert(GuiBuilderWindow builder)
    {
        var origin = GuiCanvas.ContentOrigin;
        builder.CanvasInsert("Button", new Point(origin.X + 80, origin.Y + 30));
        var button = builder.Form.Widgets.LastOrDefault()?.Uid ?? 0;
        builder.CanvasInsert("Entry", new Point(origin.X + 260, origin.Y + 30));
        builder.CanvasInsert("Tabs", new Point(origin.X + 200, origin.Y + 180));
        GuiCheck(builder.Form.Widgets.LastOrDefault() is { Type: "Tabs" }, "Tabs not inserted");
        var tabs = builder.Form.Widgets[^1];
        var inside = builder.Canvas.ContentRect(tabs.Uid);
        builder.CanvasInsert("Label", new Point(inside.X + inside.Width / 2, inside.Y + inside.Height / 2));
        GuiCheck(builder.Form.Widgets.Count == 4 && builder.Form.Widgets[^1].Parent == tabs.Uid,
                 $"Label was not placed inside the Tabs page: {builder.Form.LayoutJson}");
        // Double-click on the button: connect the click callback and show it.
        var frame = builder.Canvas.AbsoluteFrame(builder.Form.Widget(button)!);
        builder.Canvas.DoubleClick(new Point(frame.X + frame.Width / 2, frame.Y + frame.Height / 2));
        await GuiSynced(builder, "callback");
        return button;
    }

    private static async Task GuiSmokeEditUserCode(GuiBuilderWindow builder)
    {
        var editor = builder.Editor!;
        var source = GuiText(builder);
        foreach (var expected in new[] { "class SmokeApp(tk.Tk):", "self.btn1 = ttk.Button(", "def on_btn1_click(self):",
                                         "self.lbl1 = ttk.Label(self.tabs1_page1", "# >>> pycalcura-studio-gui-layout" })
        {
            GuiCheck(source.Contains(expected, StringComparison.Ordinal), $"Script lacks {expected}");
        }
        // The editor control loads asynchronously; the revealed selection is applied once it is shown.
        await GuiWait("the editor", () => editor.IsLoaded);
        var selected = editor.SelectedText;
        GuiCheck(selected.Contains("btn1: clicked", StringComparison.Ordinal) || selected.Contains("pass", StringComparison.Ordinal),
                 $"The callback was not revealed (selection: {selected})");
        // The user writes the callbacks: click the button after start, count in the workspace, close later.
        source = source.Replace(
            "    def setup(self):\n        \"\"\"Window: window built.\"\"\"\n        pass\n",
            "    def setup(self):\n        \"\"\"Window: window built.\"\"\"\n        self.after(300, self.btn1.invoke)\n", StringComparison.Ordinal);
        source = source.Replace(
            "    def on_btn1_click(self):\n        \"\"\"btn1: clicked.\"\"\"\n        pass\n",
            "    def on_btn1_click(self):\n        \"\"\"btn1: clicked.\"\"\"\n        global smoke_clicks\n"
            + "        smoke_clicks = smoke_clicks + 1 if 'smoke_clicks' in globals() else 1\n"
            + "        print('smoke click', self.btn1['text'])\n        self.after(2500, self.destroy)\n", StringComparison.Ordinal);
        GuiCheck(source.Contains("self.after(300, self.btn1.invoke)", StringComparison.Ordinal)
                 && source.Contains("smoke_clicks = ", StringComparison.Ordinal), "Could not edit the generated stubs");
        editor.ReplaceText(source);
        GuiCheck(editor.Text == source, "The edited script was not applied to the editor");
    }

    private static async Task GuiSmokeRename(GuiBuilderWindow builder, int button)
    {
        builder.RenameWidget(button, "btn_go");
        await GuiSynced(builder, "rename");
        var source = GuiText(builder);
        foreach (var expected in new[] { "def on_btn_go_click(self):", "self.after(300, self.btn_go.invoke)",
                                         "print('smoke click', self.btn_go['text'])", "command=self.on_btn_go_click" })
        {
            GuiCheck(source.Contains(expected, StringComparison.Ordinal), $"After the rename the script lacks {expected}");
        }
        // Docstrings belong to the user and keep their text; code references must follow the rename.
        GuiCheck(!source.Contains("self.btn1", StringComparison.Ordinal) && !source.Contains("on_btn1_click", StringComparison.Ordinal),
                 "A code reference to btn1 is still in the script");
    }

    private static async Task GuiSmokeUndoRedo(GuiBuilderWindow builder, int button)
    {
        builder.Undo();
        await GuiSynced(builder, "undo");
        var text = GuiText(builder);
        GuiCheck(builder.Form.Widget(button)?.Name == "btn1" && text.Contains("self.btn1.invoke", StringComparison.Ordinal)
                 && text.Contains("def on_btn1_click(self):", StringComparison.Ordinal),
                 $"Undo did not restore btn1 (name {builder.Form.Widget(button)?.Name ?? "-"}):\n{text}");
        builder.Redo();
        await GuiSynced(builder, "redo");
        GuiCheck(GuiText(builder).Contains("self.btn_go.invoke", StringComparison.Ordinal), "Redo did not rename again");
    }

    private async Task GuiSmokeSaveAndRun(GuiBuilderWindow builder, string directory)
    {
        var editor = builder.Editor!;
        var path = System.IO.Path.Combine(directory, "smoke_app.py");
        Save(editor, path);
        GuiCheck(editor.Path == System.IO.Path.GetFullPath(path) && File.ReadAllText(path, Encoding.UTF8) == GuiText(builder),
                 "The script was not saved");
        GuiRun(editor);
        await GuiWait("the app window", () => AppRunning, attempts: 400);
        GuiCheck(ConsoleReady, "The console is not ready while the app runs");
        await SendConsole("smoke_during = 7");
        await GuiWait("the app to close", () => !AppRunning && !Busy, attempts: 400);
        var check = await Request("console", Params(("source", "assert smoke_clicks == 1 and smoke_during == 7, (smoke_clicks, smoke_during)")));
        GuiCheck(check.Ok, $"Workspace after the run: {check.Message}");
        GuiCheck(editor.IsEditable, "The script tab stayed read-only after the run");
    }

    private async Task<GuiBuilderWindow> GuiSmokeReopen(GuiBuilderWindow old)
    {
        var editor = old.Editor!;
        old.Close();
        await GuiWait("the builder to close", () => !guiBuilders.Contains(old));
        Editors.SelectedItem = editor.Item;
        ShowSelectedEditor();
        OpenGuiBuilder();
        var reopened = guiBuilders.FirstOrDefault(builder => builder.Edits(editor));
        GuiCheck(reopened is not null && reopened != old, "Could not reopen the builder");
        await GuiWait("the parsed layout", () => reopened!.Form.Widgets.Count == 4);
        var names = reopened!.Form.Widgets.Select(widget => widget.Name).ToHashSet();
        GuiCheck(names.SetEquals(["btn_go", "txt1", "tabs1", "lbl1"]) && reopened.Form.ClassName == "SmokeApp",
                 $"Reopened layout differs: {string.Join(", ", names)}");
        return reopened;
    }

    /// Canvas commands through the pointer entry points and the edit commands.
    private static async Task GuiSmokeCanvas(GuiBuilderWindow builder)
    {
        var canvas = builder.Canvas;
        var form = builder.Form;
        var entry = form.Widgets.First(widget => widget.Name == "txt1");
        var tabs = form.Widgets.First(widget => widget.Name == "tabs1");
        // Select by click, copy and paste: a new name, offset by 16, no callbacks.
        var frame = canvas.AbsoluteFrame(entry);
        var center = new Point(frame.X + frame.Width / 2, frame.Y + frame.Height / 2);
        canvas.MouseDown(center);
        canvas.MouseUp(center);
        GuiCheck(canvas.Selection.SetEquals([entry.Uid]), "Clicking did not select the text field");
        GuiCheck(canvas.Copy(), "Copy failed");
        await canvas.Paste();
        var pasted = builder.Form.Widgets[^1];
        GuiCheck(builder.Form.Widgets.Count == 5 && pasted.Type == "Entry" && pasted.Name == "txt2" && pasted.X == entry.X + 16
                 && canvas.Selection.SetEquals([pasted.Uid]), $"Paste did not add txt2: {builder.Form.LayoutJson}");
        // Drag the copy into the Tabs page: it becomes a child of the page shown.
        var pastedFrame = canvas.AbsoluteFrame(pasted);
        var start = new Point(pastedFrame.X + 10, pastedFrame.Y + 10);
        var inside = canvas.ContentRect(tabs.Uid);
        var target = new Point(inside.X + 20, inside.Bottom - 20);
        canvas.MouseDown(start);
        canvas.MouseDragged(new Point(start.X + 5, start.Y + 5));
        canvas.MouseDragged(target);
        canvas.MouseUp(target);
        var moved = builder.Form.Widget(pasted.Uid) ?? throw new GuiSmokeFailure("The pasted element is gone");
        GuiCheck(moved.Parent == tabs.Uid && moved.Page == canvas.Pages.GetValueOrDefault(tabs.Uid),
                 $"Dragging into the Tabs page did not reparent the element: {builder.Form.LayoutJson}");
        // Resize with the bottom right handle (snapped to the 8 px grid).
        var absolute = canvas.AbsoluteFrame(moved);
        var handle = new Point(absolute.Right, absolute.Bottom);
        canvas.MouseDown(handle);
        canvas.MouseDragged(new Point(handle.X + 37, handle.Y + 11));
        canvas.MouseUp(new Point(handle.X + 37, handle.Y + 11));
        var resized = builder.Form.Widget(pasted.Uid)!;
        GuiCheck(resized.Width > moved.Width && (resized.X + resized.Width) % GuiCanvas.GridStep == 0,
                 $"Resizing did not snap the right edge: {resized.X} {resized.Width}");
        // Duplicate inside the page.
        canvas.Select([pasted.Uid]);
        await canvas.Duplicate();
        var duplicate = builder.Form.Widgets[^1];
        GuiCheck(duplicate.Parent == tabs.Uid && duplicate.Name == "txt3", $"Duplicate failed: {builder.Form.LayoutJson}");
        // Context menu entries act on the selection.
        var menu = canvas.ContextMenu(new Point(canvas.AbsoluteFrame(duplicate).X + 4, canvas.AbsoluteFrame(duplicate).Y + 4));
        GuiCheck(ModelCanvas.Perform(menu, "Send to Back") && builder.Form.Widgets[0].Uid == duplicate.Uid, "Send to Back failed");
        // Deleting the button and the Tabs widget removes the page contents too; undo brings all back with the callback.
        var go = builder.Form.Widgets.First(widget => widget.Name == "btn_go");
        canvas.Select([go.Uid, tabs.Uid]);
        canvas.Delete();
        GuiCheck(builder.Form.Widgets.All(widget => widget.Name is not ("btn_go" or "tabs1" or "lbl1" or "txt2" or "txt3")),
                 $"Delete left elements behind: {builder.Form.LayoutJson}");
        await GuiSynced(builder, "delete");
        GuiCheck(builder.StatusText.Contains("on_btn_go_click", StringComparison.Ordinal),
                 $"Deleting did not report the orphaned callback: {builder.StatusText}");
        builder.Undo();
        await GuiSynced(builder, "undo delete");
        GuiCheck(builder.Form.Widgets.Count == 6 && builder.Form.Widgets.Any(widget => widget.Name == "btn_go"
                 && widget.Events.GetValueOrDefault("click") == "on_btn_go_click"), "Undo did not restore the deleted elements");
        GuiCheck(GuiText(builder).Contains("command=self.on_btn_go_click", StringComparison.Ordinal), "The restored button lost its callback");
    }
}
