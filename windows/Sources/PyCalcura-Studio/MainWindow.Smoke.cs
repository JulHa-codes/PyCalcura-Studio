using System.Text;
using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace PyCalcuraStudio;

/// `--smoke-test`: scripted check of the window against a real worker (the same steps as on macOS): editor tabs
/// and saving, console history, .m import, search paths, help, variables, plots, a worker crash with restart,
/// and the debugger. Prints PYCALCURA_STUDIO_SMOKE_OK or PYCALCURA_STUDIO_SMOKE_FAILED and exits.
public sealed partial class MainWindow
{
    private bool smokeStarted;
    private bool smokeWorkspaceVisible;
    private readonly Dictionary<int, string> smokePlots = [];
    private bool smokeEditVerified;
    private bool smokeDebugging;
    private bool smokeUsedPausedConsole;
    private bool smokeExpectingCrash;
    private bool smokeRestarting;
    private bool smokeCheckingClose;
    private bool smokeFinished;
    private string? smokeDirectory;
    /// The step a smoke run is in, named by the timeout message.
    private string smokeStep = "start";
    /// The result line of a successful run (the model smoke test sets its own).
    private string smokeSuccessLine = "PYCALCURA_STUDIO_SMOKE_OK tabs save history paths help workspace plots restart m-import debugger";
    private readonly List<(int Line, string Action)> smokeDebugSteps = [];

    private async void StartSmoke()
    {
        smokeStarted = true;
        try
        {
            smokeStep = "editor tabs";
            PrepareSmokeEditors();
            if (smokeScript is not null && !OpenScript(smokeScript)) throw new WorkerError("Could not open requested script");
            await SendConsole("smoke_scalar = 41");
            await SendConsole("smoke_scalar += 1");
            await ReplayHistoryEntry(0);
            smokeStep = "console";
            await VerifySmokeConsole();
        }
        catch (Exception error)
        {
            FinishSmoke(error.Message);
        }
    }

    private void PrepareSmokeEditors()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"pycalcura-studio-{Guid.NewGuid()}");
        Directory.CreateDirectory(directory);
        smokeDirectory = directory;
        var first = System.IO.Path.Combine(directory, "first.py");
        var second = System.IO.Path.Combine(directory, "second.py");
        const string source = "smoke_editor = 7\n";
        var editor = new EditorTab(null, "first.py", source);
        AddEditor(editor);
        SaveEditor(editor, first);
        File.WriteAllText(second, "smoke_editor = 9\n", new UTF8Encoding(false));
        if (!OpenScript(second) || SelectedTab?.Path != System.IO.Path.GetFullPath(second))
        {
            throw new WorkerError("Could not switch to the second editor tab");
        }
        var conflict = false;
        try { SaveEditor(editor, second); } catch (EditorDestinationConflict) { conflict = true; }
        if (!conflict || File.ReadAllText(second) != "smoke_editor = 9\n")
        {
            throw new WorkerError("An editor overwrote a file owned by another tab");
        }
        RemoveTab(SelectedTab!);
        if (!OpenScript(first) || SelectedTab != editor) throw new WorkerError("Could not switch back to the saved editor tab");
        RemoveTab(editor);
        if (!OpenScript(first) || SelectedTab == editor || SelectedTab?.Text != source)
        {
            throw new WorkerError("Could not reopen the saved editor contents"
                + $" (same tab: {SelectedTab == editor}, text: {System.Text.Json.JsonSerializer.Serialize(SelectedTab?.Text)})");
        }
    }

    private async Task VerifySmokeConsole()
    {
        if (!variables.Any(variable => variable.Name == "smoke_scalar" && variable.Preview == "43") || !consoleSucceeded
            || !history.Take(2).SequenceEqual(["smoke_scalar += 1", "smoke_scalar += 1"]))
        {
            throw new WorkerError("Replaying console history did not execute the previous command");
        }
        var run = await ExecuteSelectedScript();
        if (run is not { Ok: true } || smokeDirectory is null) throw new WorkerError("Could not run the script from the editor");
        smokeStep = ".m import";
        await VerifySmokeMScriptImport(smokeDirectory);
    }

    private async Task VerifySmokeMScriptImport(string directory)
    {
        var valid = System.IO.Path.Combine(directory, "matrix.m");
        var invalid = System.IO.Path.Combine(directory, "unsupported.m");
        var missing = System.IO.Path.Combine(directory, "missing.m");
        const string original = "% Matrix product\nsmoke_mscript = [1, 2; 3, 4] * [2; 1];\n";
        File.WriteAllText(valid, original, new UTF8Encoding(false));
        File.WriteAllText(invalid, "% original line\nfunction foo()\nend\n", new UTF8Encoding(false));
        File.WriteAllText(missing, "x = 1;\ny = not_in_pycalcura_studio(x);\n", new UTF8Encoding(false));
        var tabCount = tabs.Count;
        var (_, unsupported) = await ImportMScript(invalid);
        if (unsupported is null || !unsupported.Message.Contains("unsupported.m:2:1:") || tabs.Count != tabCount)
        {
            throw new WorkerError(".m import did not report the original line");
        }
        var (_, absent) = await ImportMScript(missing);
        var functions = (absent as WorkerError)?.Diagnostic.Objects("functions").Select(entry => entry.Str("name")).ToList();
        if (functions is null || !functions.SequenceEqual(["not_in_pycalcura_studio"]) || tabs.Count != tabCount)
        {
            throw new WorkerError(".m import did not list the missing function");
        }
        var (editor, error) = await ImportMScript(valid);
        if (error is not null || editor is null || editor != SelectedTab || !editor.IsDirty || editor.Path is not null
            || editor.Name != "matrix.py" || !editor.IsEditable || variables.Any(variable => variable.Name == "smoke_mscript"))
        {
            throw new WorkerError(".m import did not open an unexecuted Python tab");
        }
        editor.Append("smoke_mscript_edit = 17\n");
        var run = await ExecuteSelectedScript();
        if (run is not { Ok: true }
            || !variables.Any(variable => variable.Name == "smoke_mscript" && variable.Shape.SequenceEqual([2, 1]))
            || !variables.Any(variable => variable.Name == "smoke_mscript_edit" && variable.Preview == "17"))
        {
            throw new WorkerError("Could not run the edited .m translation");
        }
        var slice = await Request("inspect", Params(("name", "smoke_mscript"), ("row", 0), ("column", 0), ("rows", 2), ("columns", 1)));
        var cells = slice.Result.Arr("values")?.Select(row => (row as JsonArray)?.FirstOrDefault())
            .Select(cell => double.TryParse(Json.AsString(cell), System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : double.NaN)
            .ToList();
        if (!slice.Ok || cells is null || !cells.SequenceEqual([4.0, 10.0]))
        {
            throw new WorkerError("Imported .m matrix product has incorrect values");
        }
        SaveEditor(editor, System.IO.Path.Combine(directory, editor.Name));
        if (File.ReadAllText(valid) != original) throw new WorkerError("Saving imported Python changed the .m source");
        smokeStep = "paths and help";
        await VerifySmokePathsAndHelp(directory);
    }

    private async Task VerifySmokePathsAndHelp(string directory)
    {
        var ordered = new List<string> { directory, ActiveDirectory };
        var reply = await RunRequest("paths", Params(("paths", ordered)));
        static string Normalize(string path) => Canonical(path).TrimEnd('\\').ToLowerInvariant();
        if (!reply.Ok || !paths.Select(Normalize).SequenceEqual(ordered.Select(Normalize)))
        {
            throw new WorkerError("Could not apply the ordered search paths");
        }
        var help = await Request("help", Params(("query", "linsolve")));
        if (!help.Ok || !help.Result.Objects("entries").Any(entry => entry.Str("name") == "linsolve"))
        {
            throw new WorkerError("Function reference lookup failed");
        }
        smokeStep = "fixture";
        await RunSmokeFixture();
    }

    private async Task RunSmokeFixture()
    {
        const string source = """
            smoke_matrix = ones(2, 3)
            figure(81)
            plot([0, 1], [0, 1])
            title('Smoke 81')
            figure(82)
            plot([0, 1], [1, 0])
            title('Smoke 82')
            figure(83)
            tiledlayout(1, 2)
            nexttile()
            histogram([0, 1, 1, 2, 4], 4)
            nexttile()
            surf(peaks(12))
            sgtitle('Smoke 83')
            """;
        var reply = await RunRequest("execute", Params(("source", source), ("filename", "<smoke.py>")));
        var matrix = variables.FirstOrDefault(variable => variable.Name == "smoke_matrix");
        if (!reply.Ok || matrix is null || !matrix.Shape.SequenceEqual([2, 3]) || !matrix.Editable
            || !figures.ContainsKey(81) || !figures.ContainsKey(82) || !figures.ContainsKey(83))
        {
            throw new WorkerError("Script did not create an editable matrix and figure");
        }
        OpenWorkspace(matrix);
        var edit = await Request("edit", Params(("name", matrix.Name), ("row", 0), ("column", 1), ("value", "8.5")));
        if (!edit.Ok) throw new WorkerError("Matrix edit failed");
        Apply(edit.Result);
        var inspection = await Request("inspect", Params(("name", matrix.Name), ("row", 0), ("column", 1), ("rows", 1), ("columns", 1)));
        var display = Json.AsString((inspection.Result.Arr("values")?.FirstOrDefault() as JsonArray)?.FirstOrDefault());
        if (!inspection.Ok || !double.TryParse(display, System.Globalization.CultureInfo.InvariantCulture, out var value) || value != 8.5)
        {
            throw new WorkerError("Edited matrix value is incorrect");
        }
        smokeEditVerified = true;
        smokeStep = "workspace and plot windows";
        CheckSmokeProgress();
    }

    private async void CheckSmokeProgress()
    {
        if (!smokeWorkspaceVisible || smokePlots.GetValueOrDefault(81) != "Smoke 81" || smokePlots.GetValueOrDefault(82) != "Smoke 82"
            || smokePlots.GetValueOrDefault(83) != "Smoke 83" || !smokeEditVerified || smokeCheckingClose
            || smokeDirectory is not { } directory) return;
        smokeCheckingClose = true;
        smokeStep = "close and restart";
        try
        {
            _ = Request("execute", Params(("source", "figure(81)"), ("filename", "<smoke-close.py>")))
                .ContinueWith(task => { }, TaskScheduler.Default);
            figures[81].Close();
            var snapshot = await Request("snapshot");
            if (!snapshot.Ok || figures.ContainsKey(81) || snapshot.Result.Objects("figures").Any(entry => entry.Int("id") == 81))
            {
                throw new WorkerError("Closed plot window reappeared after a script");
            }
            var archive = System.IO.Path.Combine(directory, "Workspace.pkworkspace");
            var saved = await RunRequest("save", Params(("path", archive), ("names", new[] { "smoke_scalar", "smoke_matrix" })));
            if (!saved.Ok) throw new WorkerError("Could not save the workspace before restart");
            smokeExpectingCrash = true;
            var crash = await Request("execute", Params(("source", "import os\nos._exit(23)"), ("filename", "<smoke-crash.py>")));
            if (crash.Ok) throw new WorkerError("Worker unexpectedly survived crash fixture");
        }
        catch (Exception error)
        {
            FinishSmoke(error.Message);
        }
    }

    private async void VerifySmokeRestart(Reply reply)
    {
        if (!smokeRestarting) return;
        try
        {
            if (!reply.Ok || reply.Result.Arr("variables") is not { Count: 0 } || reply.Result.Arr("figures") is not { Count: 0 }
                || smokeDirectory is not { } directory)
            {
                throw new WorkerError("Restart did not return an empty workspace");
            }
            var loaded = await RunRequest("load", Params(("path", System.IO.Path.Combine(directory, "Workspace.pkworkspace"))));
            if (!loaded.Ok || !variables.Any(variable => variable.Name == "smoke_scalar" && variable.Preview == "43")
                || !variables.Any(variable => variable.Name == "smoke_matrix" && variable.Preview.Contains("8.5")))
            {
                throw new WorkerError("Workspace values were not restored after restart");
            }
            smokeStep = "debugger";
            StartSmokeDebugger();
        }
        catch (Exception error)
        {
            FinishSmoke(error.Message);
        }
    }

    private async void StartSmokeDebugger()
    {
        const string source = """
            def smoke_own_function(value):
                angle = cosd(value)
                return angle + 2
            debug_value = smoke_own_function(0)
            debug_count = len([debug_value])
            debug_result = debug_value + debug_count
            assert debug_result == 4
            """;
        var editor = new EditorTab(null, "Debugger smoke.py", source);
        AddEditor(editor);
        // The editor configures itself once it is in the visual tree.
        for (var attempt = 0; attempt < 100 && !(editor.IsLoaded && editor.Text == source); attempt++) await Task.Delay(50);
        editor.ToggleBreakpoint(7);
        if (!editor.Breakpoints.SequenceEqual([7]) || !WorkerReady || Busy)
        {
            FinishSmoke("The editor did not set the debugger breakpoint");
            return;
        }
        smokeDebugSteps.AddRange([(1, "step_over"), (4, "step_in"), (2, "step_in"), (3, "step_over"),
                                  (5, "step_in"), (6, "continue"), (7, "continue")]);
        smokeDebugging = true;
        var reply = await StartDebugging(true);
        smokeDebugging = false;
        if (reply is not { Ok: true } || smokeDebugSteps.Count > 0 || DebugState != DebugStateKind.Idle
            || DebugBar.Visibility != Visibility.Collapsed || SelectedTab?.ExecutionLine is not null
            || !variables.Any(variable => variable.Name == "debug_result" && double.TryParse(variable.Preview,
                System.Globalization.CultureInfo.InvariantCulture, out var value) && value == 4))
        {
            FinishSmoke("The debugger did not finish the script and restore editor controls");
            return;
        }
        FinishSmoke(null);
    }

    private async void VerifySmokeDebugPause(DebugLocation location)
    {
        if (smokeDebugSteps.Count == 0)
        {
            FinishSmoke($"Unexpected debugger pause at line {location.Line}");
            return;
        }
        var stop = smokeDebugSteps[0];
        var button = stop.Action switch { "continue" => ContinueDebugButton, "step_in" => StepInButton, _ => StepOverButton };
        if (location.Filename != debugEntry?.DebugFilename || location.Line != stop.Line || SelectedTab?.ExecutionLine != stop.Line
            || !button.IsEnabled || DebugBar.Visibility != Visibility.Visible
            || (location.Function != "<module>" && !variables.Any(variable => variable.Name == "value")))
        {
            FinishSmoke($"Unexpected debugger pause at line {location.Line}");
            return;
        }
        smokeDebugSteps.RemoveAt(0);
        if (location.Function != "<module>" && !smokeUsedPausedConsole)
        {
            smokeUsedPausedConsole = true;
            await SendConsole("smoke_local = value + 1");
            if (!variables.Any(variable => variable.Name == "smoke_local" && variable.Preview == "1"))
            {
                FinishSmoke("The console did not run in the paused function");
                return;
            }
            var text = await DescribeVariable("smoke_local", debugEditor!);
            if (text?.EndsWith("\n1") != true)
            {
                FinishSmoke("No mouse-over value for a local variable");
                return;
            }
        }
        // The same handler as the debug bar buttons and their F5/F10/F11 shortcuts.
        ResumeDebugging(stop.Action);
        if (DebugState == DebugStateKind.Paused) FinishSmoke("A debugger command had no effect");
    }

    private void FinishSmoke(string? error)
    {
        if (!smoke || smokeFinished) return;
        smokeFinished = true;
        Stop();
        if (smokeDirectory is not null)
        {
            try { Directory.Delete(smokeDirectory, true); } catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
        }
        if (error is not null)
        {
            WriteSmokeResult($"PYCALCURA_STUDIO_SMOKE_FAILED {error}", true);
            SmokeExit.Now(1);
        }
        WriteSmokeResult(smokeSuccessLine, false);
        SmokeExit.Now(0);
    }

    /// Writes to the inherited stdout/stderr and, with `--smoke-result PATH`, to a file (a GUI process may have no console).
    private static void WriteSmokeResult(string line, bool isError)
    {
        try
        {
            (isError ? Console.Error : Console.Out).WriteLine(line);
            (isError ? Console.Error : Console.Out).Flush();
        }
        catch (IOException) { }
        var arguments = Environment.GetCommandLineArgs();
        var index = Array.IndexOf(arguments, "--smoke-result");
        if (index >= 0 && index + 1 < arguments.Length)
        {
            // An unusable path (e.g. unquoted with a space) must not keep the app from exiting.
            try { File.WriteAllText(arguments[index + 1], line + "\n"); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                                          or NotSupportedException) { }
        }
    }
}
