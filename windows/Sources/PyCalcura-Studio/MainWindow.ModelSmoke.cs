using System.Text.Json.Nodes;
using Windows.Foundation;

namespace PyCalcuraStudio;

/// `--smoke-model PATH`: scripted check of the block diagram editor (the counterpart of ModelSmokeTest.swift).
/// Opens a copy of the model, inserts and connects blocks, copies and pastes them, undoes and redoes, validates,
/// simulates (a scope window must appear), saves, reloads and compares, reopens the file via `open_model` in the
/// console and saves an unfinished (draft) diagram. Then canvas input as the pointer handlers send it: rotate/flip
/// (context menu and the window commands), naming a line by double-click and "Name Line…", dragging line segments,
/// right-drag and Alt-drag branching, context menu actions, and the chart editor (open by double-click, add data,
/// states and a transition, edit a label and a state, undo/redo) saved from the chart window.
public sealed partial class MainWindow
{
    private readonly List<string> modelSmokeNotes = [];

    private sealed class ModelSmokeFailure(string message) : Exception(message);

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new ModelSmokeFailure(message);
    }

    private static Task Later(int milliseconds = 300) => Task.Delay(milliseconds);

    private static Point BlockCenter(ModelBlock block) => new(block.X + block.Width / 2, block.Y + block.Height / 2);

    private static double Bottom(ModelSystem system) => system.Blocks.Count == 0 ? 0 : system.Blocks.Max(block => block.Y + block.Height);

    private async void StartModelSmoke(string source)
    {
        smokeStarted = true;
        ModelClipboard.UseSystem = false;
        try
        {
            smokeStep = "model open";
            var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"pycalcura-studio-model-smoke-{Guid.NewGuid()}");
            Directory.CreateDirectory(directory);
            smokeDirectory = directory;
            var copy = System.IO.Path.Combine(directory, "smoke model.xml");
            var sourceText = await File.ReadAllTextAsync(source);
            File.Copy(source, copy);
            var editor = OpenModel(copy) ?? throw new ModelSmokeFailure($"Could not open {source}");
            for (var attempt = 0; attempt < 100 && !editor.Library.FromWorker; attempt++) await Later(100);
            if (!editor.Library.FromWorker) modelSmokeNotes.Add("builtin-library");

            smokeStep = "model edit";
            var expected = await ModelSmokeEdit(editor);
            await Later();
            smokeStep = "model undo";
            ModelSmokeUndoRedo(editor);
            smokeStep = "model validate";
            await ModelSmokeValidateAndSimulate(editor, expected);
            smokeStep = "model save";
            var saved = ModelSmokeSave(editor, directory, sourceText, expected);
            smokeStep = "model open_model";
            await ModelSmokeOpenFromConsole(editor, saved);
            smokeStep = "model draft";
            await ModelSmokeDraft(directory);
            await Later();
            smokeStep = "model orientation";
            ModelSmokeOrientation(editor, expected[0]);
            await Later();
            smokeStep = "model line names";
            await ModelSmokeLineNames(editor, expected[0]);
            smokeStep = "model line drag";
            ModelSmokeDragLines(editor, expected[0]);
            await Later();
            smokeStep = "model branching";
            var sinks = ModelSmokeBranching(editor, expected[0]);
            await Later();
            smokeStep = "model context menus";
            ModelSmokeContextMenus(editor, sinks[1]);
            await Later();
            smokeStep = "chart open";
            var (chartEditor, chartBlock) = ModelSmokeOpenChart(editor);
            await Later();
            smokeStep = "chart edit";
            var (states, label, local) = await ModelSmokeEditChart(editor, chartEditor, chartBlock);
            await Later();
            smokeStep = "chart undo";
            await ModelSmokeChartUndo(editor, chartEditor, states[0], local);
            smokeStep = "chart save";
            chartEditor.SaveModel();
            Check(!editor.IsEdited, "Saving from the chart editor did not save the model");
            ModelSmokeCheckSaved(editor, expected[0], sinks, chartBlock, states, label);
            FinishModelSmoke(null);
        }
        catch (Exception error)
        {
            FinishModelSmoke(error.Message);
        }
    }

    private void FinishModelSmoke(string? error)
    {
        ModelWindow.SmokePrompt = null;
        ChartWindow.SmokeStateEdit = null;
        CloseModelWindows();
        var extra = modelSmokeNotes.Count == 0 ? "" : $" ({string.Join(", ", modelSmokeNotes)})";
        smokeSuccessLine = "PYCALCURA_STUDIO_SMOKE_OK model insert connect copy-paste branch duplicate undo validate simulate scope save "
                           + "reload open_model draft rotate flip line-name line-drag right-drag alt-drag context-menu chart-editor chart-save" + extra;
        FinishSmoke(error is null ? null : $"model: {error}");
    }

    private async Task<List<string>> ModelSmokeEdit(ModelWindow editor)
    {
        var canvas = editor.Canvas;
        var system = editor.CurrentSystem;
        var baseBlocks = system.Blocks.Count;
        var baseLines = system.Connections.Count;
        var origin = system.Blocks.FirstOrDefault(block => block.Type != "Input" && editor.Library.Ports(block).Outputs > 0)
                     ?? throw new ModelSmokeFailure("The smoke model needs a block with an output");
        var bottom = Bottom(system);
        editor.CanvasInsert("Gain", new Point(200, bottom + 80));
        var gain = canvas.Selection.FirstOrDefault() ?? throw new ModelSmokeFailure("Inserting a Gain block failed");
        editor.CanvasInsert("SignalPlot", new Point(340, bottom + 80));
        var scope = canvas.Selection.FirstOrDefault();
        Check(scope is not null && scope != gain, "Inserting a SignalPlot block failed");
        canvas.Connect(origin.Id, 1, gain, 1);
        canvas.Connect(gain, 1, scope!, 1);

        canvas.Select([gain, scope!]);
        Check(canvas.CopySelection(), "Copy did not fill the clipboard");
        var pasted = await canvas.PasteFragment();
        var current = editor.CurrentSystem;
        Check(pasted.Count == 2 && !pasted.Contains(gain) && !pasted.Contains(scope!)
              && current.Blocks.Select(block => block.Id).Distinct().Count() == current.Blocks.Count,
              $"Paste did not add two uniquely named blocks: {string.Join(", ", pasted)}");
        var pastedGain = pasted.FirstOrDefault(id => current.Block(id)?.Type == "Gain");
        var pastedScope = pasted.FirstOrDefault(id => current.Block(id)?.Type == "SignalPlot");
        Check(pastedGain is not null && pastedScope is not null
              && current.Connections.Any(line => line.From == pastedGain && line.Output == 1 && line.To == pastedScope && line.Input == 1),
              "Paste did not keep the inner line");
        canvas.Connect(origin.Id, 1, pastedGain!, 1);
        Check(canvas.BranchPoints(canvas.Routes()).Count > 0, "A fan-out line was not drawn with a branch point");
        canvas.Select([pastedScope!]);
        var duplicated = canvas.DuplicateSelection();
        Check(duplicated.Count == 1 && editor.CurrentSystem.Blocks.Count == baseBlocks + 5, "Duplicate did not add one block");
        canvas.Select(duplicated);
        canvas.DeleteSelection();
        modelSmokeBase = (baseBlocks, baseLines);
        return [gain, scope!, pastedGain!, pastedScope!];
    }

    /// Blocks and lines of the opened model before the edits.
    private (int Blocks, int Lines) modelSmokeBase;

    private void ModelSmokeUndoRedo(ModelWindow editor)
    {
        var after = editor.Model.XmlString();
        Check(editor.CanUndo, "Edits were not undoable");
        for (var undos = 0; editor.CanUndo && undos < 50; undos++) editor.Undo();
        Check(editor.CurrentSystem.Blocks.Count == modelSmokeBase.Blocks && editor.CurrentSystem.Connections.Count == modelSmokeBase.Lines,
              "Undo did not restore the original diagram");
        while (editor.CanRedo) editor.Redo();
        Check(editor.Model.XmlString() == after, "Redo did not restore the edited diagram");
    }

    private async Task ModelSmokeValidateAndSimulate(ModelWindow editor, List<string> expected)
    {
        var validated = new TaskCompletionSource<List<string>>();
        editor.Validate(errors => validated.TrySetResult(errors));
        var errors = await validated.Task;
        Check(errors.Count == 0, $"Validation failed: {string.Join("; ", errors)}");
        modelSmokeNotes.Add($"widths={editor.Canvas.SignalWidths.Count}");
        var simulated = new TaskCompletionSource<string?>();
        editor.Simulate(error => simulated.TrySetResult(error));
        if (await simulated.Task is { } failure) throw new ModelSmokeFailure($"Simulation failed: {failure}");
        var title = $"Plot: {expected[1]}";
        Check(editor.Scopes.ContainsKey(title), $"No scope window appeared ({string.Join(", ", editor.Scopes.Keys.Order())})");
    }

    private string ModelSmokeSave(ModelWindow editor, string directory, string sourceText, List<string> expected)
    {
        var file = System.IO.Path.Combine(directory, "saved model.xml");
        Check(editor.Write(file) && !editor.IsEdited, "Saving the model failed");
        var reloaded = ModelDocument.ReadFile(file);
        reloaded.PrepareLayout(editor.Library);
        Check(reloaded.XmlString() == editor.Model.XmlString(), "The saved model differs after reloading");
        Check(reloaded.Root.Blocks.Count == modelSmokeBase.Blocks + 4 && reloaded.Root.Connections.Count == modelSmokeBase.Lines + 4
              && expected.All(id => reloaded.Root.Block(id) is not null), "The saved model lacks the inserted blocks or lines");
        // Unedited charts are written back byte for byte (M31, section 6).
        var saved = File.ReadAllText(file);
        var charts = ChartModel.RawElements(sourceText) ?? [];
        Check(charts.All(saved.Contains), "An unedited <chart> was not preserved byte-exactly");
        if (charts.Count > 0) modelSmokeNotes.Add($"charts-preserved={charts.Count}");
        // Ctrl+S in the model window: an edit and its undo leave the model edited, saving clears that.
        editor.Canvas.Select([expected[0]]);
        editor.Canvas.DeleteSelection();
        editor.Undo();
        Check(editor.IsEdited, "Undo after saving did not mark the model edited");
        editor.SaveModel();
        Check(!editor.IsEdited, "Save did not save the model");
        return file;
    }

    private async Task ModelSmokeOpenFromConsole(ModelWindow editor, string file)
    {
        var before = modelOpenEvents;
        await SendConsole($"open_model({JsonValue.Create(file).ToJsonString()})");
        for (var attempt = 0; attempt < 50 && modelOpenEvents == before; attempt++) await Later(100);
        Check(modelOpenEvents > before, "No model_open event arrived");
        var full = System.IO.Path.GetFullPath(file);
        var windows = modelWindows.Where(window => string.Equals(window.FilePath, full, StringComparison.OrdinalIgnoreCase)).ToList();
        Check(windows.Count == 1 && windows[0] == editor && editor.Model.Root.Blocks.Count == modelSmokeBase.Blocks + 4,
              "open_model did not refresh the existing model window");
    }

    /// An unfinished diagram saves, reloads, and validates with errors instead of failing.
    private async Task ModelSmokeDraft(string directory)
    {
        var draft = OpenModel(null) ?? throw new ModelSmokeFailure("Could not open a new model");
        draft.CanvasInsert("Gain", new Point(100, 100));
        var file = System.IO.Path.Combine(directory, "draft.xml");
        Check(draft.Write(file) && ModelDocument.ReadFile(file).Root.Blocks.Count == 1, "Could not save and reload an unfinished diagram");
        var xml = draft.Model.XmlString();
        var strict = await Request("model_validate", Params(("xml", xml)));
        Check(strict.Ok && (strict.Result.Arr("errors")?.Count ?? 0) > 0, "Validating an unfinished diagram did not report errors");
        var loose = await Request("model_validate", Params(("xml", xml), ("draft", true)));
        Check(loose.Ok && loose.Result.Arr("errors") is { Count: 0 }, "Draft validation rejected an unfinished diagram");
        draft.CloseNow();
    }

    /// Rotate via the context menu and the window's Rotate/Flip commands; ports and line ends follow the orientation.
    private static void ModelSmokeOrientation(ModelWindow editor, string gainId)
    {
        var canvas = editor.Canvas;
        var gain = editor.CurrentSystem.Block(gainId) ?? throw new ModelSmokeFailure("The inserted Gain block is gone");
        canvas.Select([gainId]);
        Check(ModelCanvas.Perform(canvas.BlockMenu(gain), "Rotate") && gain.Direction == ModelOrientation.Down,
              $"Context menu Rotate did not turn the block down ({gain.Direction})");
        Check(Math.Abs(canvas.InputPoint(gain, 1).Y - gain.Y) < 0.01, "Input port of a rotated block is not on top");
        canvas.RotateBlocks();
        Check(gain.Direction == ModelOrientation.Left, $"Rotate did not turn the block to the left ({gain.Direction})");
        canvas.FlipBlocks();
        Check(gain.Direction == ModelOrientation.Right, $"Flip did not turn the block back ({gain.Direction})");
        canvas.RotateBlocks();
        var system = editor.CurrentSystem;
        var index = system.Connections.FindIndex(line => line.To == gainId && line.Input == 1);
        var input = canvas.InputPoint(gain, 1);
        Check(gain.Direction == ModelOrientation.Down && index >= 0 && canvas.Routes().TryGetValue(index, out var route)
              && Drawing.Distance(route[^1], input) < 0.01, "The line into a rotated block does not end at its input port");
    }

    /// A point on the last segment of a line (unique to that line, unlike a shared fan-out trunk).
    private static Point? PointOnLine(ModelCanvas canvas, int index)
    {
        if (!canvas.Routes().TryGetValue(index, out var route) || route.Count < 2) return null;
        var (a, b) = (route[^2], route[^1]);
        return new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2);
    }

    private static async Task ModelSmokeLineNames(ModelWindow editor, string gainId)
    {
        var canvas = editor.Canvas;
        var index = editor.CurrentSystem.Connections.FindIndex(line => line.To == gainId);
        if (index < 0 || PointOnLine(canvas, index) is not { } point) throw new ModelSmokeFailure("No line into the Gain block");
        var answer = "first";
        ModelWindow.SmokePrompt = _ => answer;
        ModelWindow.LastSmokePrompt = null;
        canvas.MouseDown(point);
        canvas.MouseUp(point);
        canvas.DoubleClick(point);
        Check(ModelWindow.LastSmokePrompt is not null, "Double-clicking a line did not ask for its name");
        await Later();
        Check(editor.CurrentSystem.Connections.ElementAtOrDefault(index)?.Name == "first", "Double-click naming did not set the line name");
        answer = ModelSmokeLineName;
        ModelWindow.LastSmokePrompt = null;
        Check(canvas.LineAt(point) == index && ModelCanvas.Perform(canvas.LineMenu(index), "Name Line…") && ModelWindow.LastSmokePrompt is not null,
              "Context menu Name Line… did not ask for a name");
        await Later();
        Check(editor.CurrentSystem.Connections.ElementAtOrDefault(index)?.Name == ModelSmokeLineName
              && canvas.LineLabelFrame(index, canvas.Routes()) is not null, "Name Line… did not rename the line");
    }

    private const string ModelSmokeLineName = "speed";

    /// Pulls every kind of segment sideways; the line stays orthogonal, is saved and can be reset.
    private static void ModelSmokeDragLines(ModelWindow editor, string gainId)
    {
        var canvas = editor.Canvas;
        var index = editor.CurrentSystem.Connections.FindIndex(line => line.To == gainId);
        if (index < 0 || !canvas.Routes().TryGetValue(index, out var raw)) throw new ModelSmokeFailure("No line to drag");
        var automatic = ModelLineRoute.Clean(raw);
        // A point of a segment that no block covers (blocks take precedence over lines).
        Point? Free(Point a, Point b) => new[] { 0.5, 0.3, 0.7, 0.2, 0.8 }
            .Select(t => new Point(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t))
            .Cast<Point?>()
            .FirstOrDefault(point => !editor.CurrentSystem.Blocks.Any(block => Drawing.Contains(Drawing.Inset(block.Frame, -9, -9), point!.Value)));
        static bool Same(Point a, Point b) => Math.Abs(a.X - b.X) < 0.01 && Math.Abs(a.Y - b.Y) < 0.01;
        var dragged = 0;
        for (var segment = 0; segment < automatic.Count - 1; segment++)
        {
            var (a, b) = (automatic[segment], automatic[segment + 1]);
            var horizontal = Math.Abs(a.Y - b.Y) < 0.01;
            if (Free(a, b) is not { } start) continue;
            dragged += 1;
            var end = horizontal ? new Point(start.X, start.Y + 40) : new Point(start.X + 40, start.Y);
            canvas.MouseDown(start);
            canvas.MouseDragged(end);
            canvas.MouseUp(end);
            var path = canvas.Routes().GetValueOrDefault(index) ?? [];
            var pairs = path.Zip(path.Skip(1)).ToList();
            Check(path.Count >= 2 && editor.CurrentSystem.Connections[index].Route.Count > 0
                  && Same(path[0], automatic[0]) && Same(path[^1], automatic[^1])
                  && pairs.All(pair => Math.Abs(pair.First.X - pair.Second.X) < 0.01 || Math.Abs(pair.First.Y - pair.Second.Y) < 0.01)
                  && pairs.Any(pair => horizontal
                      ? Math.Abs(pair.First.Y - pair.Second.Y) < 0.01 && Math.Abs(pair.First.Y - end.Y) <= 5
                      : Math.Abs(pair.First.X - pair.Second.X) < 0.01 && Math.Abs(pair.First.X - end.X) <= 5),
                  $"Dragging segment {segment} of the line gave {string.Join(" ", path)}");
            Check(editor.CanvasSnapshot().Contains(" route=\"", StringComparison.Ordinal), "The line route is not saved");
            // Context menu "Reset Line Route" restores the automatic course.
            var point = pairs.Select(pair => Free(pair.First, pair.Second)).FirstOrDefault(found => found is not null);
            Check(point is { } at && canvas.LineAt(at) is { } hit && ModelCanvas.Perform(canvas.LineMenu(hit), "Reset Line Route")
                  && editor.CurrentSystem.Connections.All(line => line.Route.Count == 0),
                  $"Reset Line Route did not work after segment {segment}");
        }
        Check(dragged > 0, "No segment of the line was free to drag");
    }

    /// Right-drag and Alt-drag from a line branch from the same output.
    private static List<string> ModelSmokeBranching(ModelWindow editor, string gainId)
    {
        var canvas = editor.Canvas;
        var bottom = Bottom(editor.CurrentSystem);
        editor.CanvasInsert("Discard", new Point(260, bottom + 90));
        var first = canvas.Selection.FirstOrDefault() ?? throw new ModelSmokeFailure("Inserting a Discard failed");
        editor.CanvasInsert("Discard", new Point(420, bottom + 90));
        var second = canvas.Selection.FirstOrDefault();
        Check(second is not null && second != first, "Inserting a Discard failed");
        var system = editor.CurrentSystem;
        var index = system.Connections.FindIndex(line => line.To == gainId);
        if (index < 0 || PointOnLine(canvas, index) is not { } start || system.Block(first) is not { } one
            || system.Block(second!) is not { } two)
        {
            throw new ModelSmokeFailure("Branching needs the line into the Gain block");
        }
        var source = system.Connections[index];
        canvas.RightDrag(start, canvas.InputPoint(one, 1));
        Check(editor.CurrentSystem.Connections.Any(line => line.From == source.From && line.Output == source.Output && line.To == first),
              "Right-drag from a line did not branch to the Discard");
        if (PointOnLine(canvas, index) is not { } again) throw new ModelSmokeFailure("The branched line vanished");
        var target = canvas.InputPoint(two, 1);
        canvas.MouseDown(again, alt: true);
        canvas.MouseDragged(new Point(again.X + 40, again.Y + 40));
        canvas.MouseDragged(target);
        canvas.MouseUp(target);
        Check(editor.CurrentSystem.Connections.Any(line => line.From == source.From && line.Output == source.Output && line.To == second),
              "Alt-drag from a line did not branch to the second Discard");
        return [first, second!];
    }

    /// Duplicate and Delete through the block context menu.
    private static void ModelSmokeContextMenus(ModelWindow editor, string sink)
    {
        var canvas = editor.Canvas;
        var block = editor.CurrentSystem.Block(sink) ?? throw new ModelSmokeFailure("Discard is gone");
        var count = editor.CurrentSystem.Blocks.Count;
        canvas.Select([block.Id]);
        Check(ModelCanvas.Perform(canvas.BlockMenu(block), "Duplicate") && editor.CurrentSystem.Blocks.Count == count + 1
              && canvas.Selection.FirstOrDefault() is { } copy && editor.CurrentSystem.Block(copy) is not null,
              "Context menu Duplicate did not add a block");
        var duplicate = editor.CurrentSystem.Block(canvas.Selection.First())!;
        Check(ModelCanvas.Perform(canvas.BlockMenu(duplicate), "Delete") && editor.CurrentSystem.Blocks.Count == count,
              "Context menu Delete did not remove the block");
    }

    /// Opens the chart editor by double-clicking a StateMachine block (an existing one, else a new one).
    private (ChartWindow Editor, string Block) ModelSmokeOpenChart(ModelWindow editor)
    {
        var canvas = editor.Canvas;
        var block = editor.CurrentSystem.Blocks.FirstOrDefault(block => block.Type == "StateMachine");
        if (block is null)
        {
            editor.CanvasInsert("StateMachine", new Point(260, Bottom(editor.CurrentSystem) + 100));
            block = canvas.Selection.FirstOrDefault() is { } id ? editor.CurrentSystem.Block(id) : null;
        }
        else
        {
            modelSmokeNotes.Add("chart-existing");
        }
        if (block is null) throw new ModelSmokeFailure("Could not insert a StateMachine block");
        var point = BlockCenter(block);
        canvas.MouseDown(point);
        canvas.MouseUp(point);
        canvas.DoubleClick(point);
        Check(editor.Charts.TryGetValue(block.Id, out var chartEditor), "Double-clicking a StateMachine block did not open the chart editor");
        Check(canvas.BlockMenu(block).Items.OfType<Microsoft.UI.Xaml.Controls.MenuFlyoutItem>().Any(item => item.Text == "Open Chart"),
              "The StateMachine block context menu lacks Open Chart");
        return (chartEditor!, block.Id);
    }

    private static async Task<(List<string> States, string Label, string Local)> ModelSmokeEditChart(ModelWindow editor, ChartWindow chartEditor,
                                                                                                    string blockId)
    {
        var chart = chartEditor.Chart ?? throw new ModelSmokeFailure("The chart editor has no chart");
        var canvas = chartEditor.Canvas;
        var go = chart.IsUsedName("go") ? chart.UniqueName("go") : "go";
        var label = $"[{go} > 0]";
        Check(chartEditor.AddData("input", go) is not null, "Adding chart data failed");
        var local = chartEditor.AddData("local") ?? throw new ModelSmokeFailure("Adding chart data failed");
        var inputs = editor.CurrentSystem.Block(blockId) is { } block ? editor.Library.Ports(block).Inputs : 0;
        Check(inputs == (chartEditor.Chart?.Data.Count(data => data.Scope == "input") ?? -1), "Chart input data did not become block inputs");
        canvas.Select(ChartSelection.None);
        chartEditor.AddStateAction();
        var first = canvas.Selection.State ?? throw new ModelSmokeFailure("Add State did not add a state");
        canvas.Select(ChartSelection.None);
        chartEditor.AddStateAction();
        var second = canvas.Selection.State;
        if (second is null || second == first || chartEditor.Chart?.State(second) is not { } target || canvas.BorderGrip(first) is not { } grip)
        {
            throw new ModelSmokeFailure("Add State did not add a second state");
        }
        // Drag from the border of the first state to the second one.
        var count = chartEditor.Chart?.Transitions.Count ?? 0;
        var end = new Point(target.X + target.Width / 2, target.Y + target.Height / 2);
        canvas.MouseDown(grip);
        canvas.MouseDragged(new Point(grip.X - 20, grip.Y + 30));
        canvas.MouseDragged(end);
        canvas.MouseUp(end);
        var transitions = chartEditor.Chart?.Transitions ?? [];
        Check(transitions.Count == count + 1 && transitions[^1].From == first && transitions[^1].To == second,
              "Dragging from a state border did not create a transition");
        canvas.SetDefault(first);
        Check(chartEditor.Chart?.Transitions.Any(transition => transition.IsDefault && transition.To == first) == true,
              "Set Default did not add a default transition");
        // Double-click the new transition to edit its label.
        var index = chartEditor.Chart?.Transitions.FindIndex(transition => transition.From == first && transition.To == second) ?? -1;
        if (index < 0 || canvas.ShapeOf(chartEditor.Chart!.Transitions[index]) is not { } shape)
        {
            throw new ModelSmokeFailure("The new transition has no shape");
        }
        ModelWindow.SmokePrompt = _ => label;
        ModelWindow.LastSmokePrompt = null;
        canvas.DoubleClick(shape.Samples[shape.Samples.Count / 2]);
        Check(ModelWindow.LastSmokePrompt is not null, "Double-clicking a transition did not ask for its label");
        await Later();
        Check(chartEditor.Chart?.Transitions.ElementAtOrDefault(index)?.Label == label, "Editing the transition label failed");
        // Double-click inside the first state to edit its actions.
        var state = chartEditor.Chart?.State(first) ?? throw new ModelSmokeFailure($"State {first} vanished");
        var asked = false;
        ChartWindow.SmokeStateEdit = current =>
        {
            asked = true;
            return new StateEdit(current.Id, $"{local} = 1;", current.During ?? "", current.Exit ?? "", current.IsParallel, current.HasHistory);
        };
        canvas.DoubleClick(new Point(state.X + state.Width / 2, state.Y + state.Height / 2));
        Check(asked, "Double-clicking a state did not open the state dialog");
        return ([first, second], label, local);
    }

    private async Task ModelSmokeChartUndo(ModelWindow editor, ChartWindow chartEditor, string first, string local)
    {
        var entry = $"{local} = 1;";
        Check(chartEditor.Chart?.State(first)?.Entry == entry, "The state entry action was not set");
        Check(editor.IsEdited && editor.CanUndo, "Chart edits did not mark the model edited");
        editor.Undo();
        Check(chartEditor.Chart?.State(first) is { Entry: null }, "Undo did not revert the state action in the chart editor");
        editor.Redo();
        Check(chartEditor.Chart?.State(first)?.Entry == entry, "Redo did not restore the state action");
        var errors = await chartEditor.ValidateNow();
        modelSmokeNotes.Add($"chart-draft-errors={errors.Count}");
    }

    private static void ModelSmokeCheckSaved(ModelWindow editor, string gainId, List<string> sinks, string chartBlock, List<string> states,
                                             string label)
    {
        var file = editor.FilePath ?? throw new ModelSmokeFailure("The model has no file");
        var reloaded = ModelDocument.ReadFile(file);
        Check(reloaded.Root.Block(gainId)?.Direction == ModelOrientation.Down, "The saved model lost the block orientation");
        Check(reloaded.Root.Connections.Any(line => line.To == gainId && line.Name == ModelSmokeLineName), "The saved model lost the line name");
        Check(sinks.All(id => reloaded.Root.Connections.Any(line => line.To == id)), "The saved model lost the branched lines");
        var chart = reloaded.Root.Block(chartBlock)?.Chart;
        Check(chart is not null && chart.Raw is not null && states.All(id => chart.State(id) is not null)
              && chart.Transitions.Any(transition => transition.From == states[0] && transition.To == states[1] && transition.Label == label)
              && chart.Data.Any(data => data.Scope == "input"), "The saved model lacks the chart edits");
        reloaded.PrepareLayout(editor.Library);
        Check(reloaded.XmlString() == editor.Model.XmlString(), "The saved chart model differs after reloading");
    }
}
