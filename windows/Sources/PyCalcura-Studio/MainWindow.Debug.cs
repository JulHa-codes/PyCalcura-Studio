using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;

namespace PyCalcuraStudio;

/// Running scripts and cells, the debugger and tkinter app windows of the session.
public sealed partial class MainWindow
{
    private void RunScript()
    {
        // The worker process opens the app window of the script: it may take the foreground (Windows blocks that otherwise).
        WindowSupport.AllowForegroundForAll();
        // GUI scripts always run under the debugger, so breakpoints set later still pause callbacks.
        if (tabs.Any(tab => tab.Breakpoints.Count > 0) || IsGuiScript(SelectedTab?.Text ?? "")) _ = StartDebugging(false);
        else _ = ExecuteSelectedScript();
    }

    public static bool IsGuiScript(string source) =>
        source.StartsWith("# >>> pycalcura-studio-gui-layout", StringComparison.Ordinal)
        || source.Contains("\n# >>> pycalcura-studio-gui-layout", StringComparison.Ordinal);

    private void RunScript_Click(object sender, RoutedEventArgs e) => RunScript();
    private void DebugScript_Click(object sender, RoutedEventArgs e) => _ = StartDebugging(true);
    private void RunSection_Click(object sender, RoutedEventArgs e) => RunSection();
    private void ToggleBreakpoint_Click(object sender, RoutedEventArgs e) => ToggleBreakpoint();
    private void DebugContinue_Click(object sender, RoutedEventArgs e) => ResumeDebugging("continue");
    private void DebugStepOver_Click(object sender, RoutedEventArgs e) => ResumeDebugging("step_over");
    private void DebugStepIn_Click(object sender, RoutedEventArgs e) => ResumeDebugging("step_in");
    private void DebugStop_Click(object sender, RoutedEventArgs e) => DebugStop();

    private async void DebugStop()
    {
        if (CanStopApp && !CanResume)
        {
            var reply = await Request("app_stop");
            if (!reply.Ok) AppendOutput(reply.Message + "\n", true);
        }
        else
        {
            ResumeDebugging("stop");
        }
    }

    /// F5: continue while paused, otherwise run the script (with the debugger if breakpoints are set).
    private void RunOrContinue()
    {
        if (DebugState == DebugStateKind.Paused) ResumeDebugging("continue");
        else if (DebugState == DebugStateKind.Idle && WorkerReady && !Busy && SelectedTab is not null) RunScript();
    }

    private async Task<string?> DescribeVariable(string name, EditorTab editor)
    {
        // While paused the values belong to the file being executed.
        var available = WorkerReady && !debugConsoleBusy
                        && (DebugState == DebugStateKind.Paused ? editor == debugEditor : !Busy || AppRunning);
        if (!available) return null;
        var reply = await Request("peek", Params(("name", name)));
        if (!reply.Ok || reply.Result.Bool("found") != true || reply.Result.Str("type") is not { } type
            || reply.Result.Str("text") is not { } text) return null;
        var shape = string.Join(" × ", reply.Result.Ints("shape"));
        return $"{name}  ·  {type}{(shape.Length == 0 ? "" : "  ·  " + shape)}\n{text}";
    }

    /// Runs the `# %%` (or `%%`) section around the cursor. Leading blank lines keep the line numbers of
    /// tracebacks aligned with the editor.
    private void RunSection()
    {
        if (SelectedTab is not { } editor || !WorkerReady || Busy) return;
        if (continuation.Length > 0)
        {
            AppendOutput("Finish the pending console command with a blank line before running a section.\n", true);
            return;
        }
        var lines = editor.Text.Replace("\r\n", "\n").Split('\n');
        var cursor = Math.Clamp(editor.SelectedLine - 1, 0, Math.Max(lines.Length - 1, 0));
        static bool Marker(string line)
        {
            var text = line.Trim();
            return text.StartsWith("# %%", StringComparison.Ordinal) || text.StartsWith("#%%", StringComparison.Ordinal)
                   || text.StartsWith("%%", StringComparison.Ordinal);
        }
        var start = cursor;
        while (start > 0 && !Marker(lines[start])) start -= 1;
        var end = cursor + 1;
        while (end < lines.Length && !Marker(lines[end])) end += 1;
        var section = string.Join("\n", lines[start..end]);
        var source = new string('\n', start) + section;
        AppendOutput($"Run section {start + 1}–{end} of {editor.DisplayName}\n");
        _ = RunRequest("execute", Params(("source", source), ("filename", editor.Filename)));
    }

    private void ToggleBreakpoint()
    {
        if (SelectedTab is { } editor) editor.ToggleBreakpoint(editor.SelectedLine);
    }

    private JsonObject DebugBreakpoints
    {
        get
        {
            var breakpoints = new JsonObject();
            foreach (var editor in tabs)
            {
                var lines = editor.Breakpoints;
                if (lines.Count > 0) breakpoints[editor.DebugFilename] = new JsonArray([.. lines.Select(line => (JsonNode)line)]);
            }
            return breakpoints;
        }
    }

    private async Task<Reply?> StartDebugging(bool stopOnEntry)
    {
        if (!WorkerReady || Busy || SelectedTab is not { } editor) return null;
        if (continuation.Length > 0)
        {
            AppendOutput("Finish the pending console command with a blank line before debugging a script.\n", true);
            return null;
        }
        debugEntry = editor;
        DebugState = DebugStateKind.Running;
        AppendOutput($"Debug {editor.DisplayName}\n");
        return await RunRequest("debug_start", Params(("source", editor.Text), ("filename", editor.Filename),
                                                      ("breakpoints", DebugBreakpoints), ("stop_on_entry", stopOnEntry)));
    }

    private async void DebugPaused(DebugLocation location)
    {
        if (DebugState == DebugStateKind.Idle) return;
        DebugState = DebugStateKind.Paused;
        debugLocation = location;
        debugEditor?.RevealExecutionLine(null);
        var editor = tabs.FirstOrDefault(tab => string.Equals(tab.DebugFilename, location.Filename, StringComparison.OrdinalIgnoreCase));
        var name = editor?.DisplayName ?? System.IO.Path.GetFileName(location.Filename);
        var function = location.Function == "<module>" ? "" : $" · {location.Function}";
        var label = $"Paused · {name}:{location.Line}{function}";
        SetStatus(label);
        DebugLocationLabel.Text = $"Paused at {name}, line {location.Line}{function}";
        if (editor is not null && editor.IsDirty && editor != debugEntry && editor.Path is not null)
        {
            SetStatus(label + " · Saved source is running");
        }
        else if (editor is not null)
        {
            Editors.SelectedItem = editor.Item;
            debugEditor = editor;
            editor.RevealExecutionLine(location.Line);
        }
        else if (System.IO.Path.IsPathFullyQualified(location.Filename) && OpenScript(location.Filename, reportError: false))
        {
            debugEditor = SelectedTab;
            debugEditor?.RevealExecutionLine(location.Line);
        }
        UpdateControls();
        // Show the variables of the paused frame (the locals inside a function).
        var reply = await Request("snapshot");
        if (reply.Ok) Apply(reply.Result);
        if (smokeDebugging) VerifySmokeDebugPause(location);
    }

    private async void ResumeDebugging(string action)
    {
        if (!CanResume) return;
        DebugState = DebugStateKind.Running;
        continuation = "";
        PromptLabel.Text = ">>>";
        foreach (var tab in tabs) tab.CloseHover();
        debugEditor?.RevealExecutionLine(null);
        SetStatus("Python running…");
        UpdateControls();
        var reply = await Request("debug_resume", Params(("action", action), ("breakpoints", DebugBreakpoints)));
        if (reply.Ok || !WorkerReady || debugLocation is not { } location) return;
        AppendOutput(reply.Message + "\n", true);
        DebugPaused(location);
    }

    private void ClearDebugging()
    {
        AppRunning = false;
        debugEditor?.RevealExecutionLine(null);
        debugEditor = null;
        debugEntry = null;
        debugLocation = null;
        DebugState = DebugStateKind.Idle;
        debugConsoleBusy = false;
        foreach (var tab in tabs) tab.CloseHover();
    }

    private async Task<Reply?> ExecuteSelectedScript()
    {
        if (SelectedTab is not { } editor) return null;
        if (continuation.Length > 0)
        {
            AppendOutput("Finish the pending console command with a blank line before running a script.\n", true);
            return null;
        }
        if (WorkerReady && !Busy) AppendOutput($"Run {editor.DisplayName}\n");
        return await RunRequest("execute", Params(("source", editor.Text), ("filename", editor.Filename)));
    }

    // MARK: App windows (tkinter scripts)

    private void AppEvent(string name, JsonObject message)
    {
        switch (name)
        {
            case "app_running":
                AppRunning = true;
                WindowSupport.AllowForegroundForAll();
                appTitle = message.Str("title") ?? "";
                SetStatus("App running");
                AppendOutput($"App window opened{(appTitle.Length == 0 ? "" : ": " + appTitle)}. The console stays usable; "
                             + "close the window or press Stop to end it.\n");
                break;
            case "workspace_changed":
                if (DebugState != DebugStateKind.Paused && !debugConsoleBusy) RefreshSnapshot();
                break;
            case "app_closed":
                AppRunning = false;
                appTitle = "";
                if (WorkerReady) SetStatus(Busy ? "Python running…" : "Python ready");
                break;
        }
        UpdateControls();
    }

    private void BreakpointsChangedWhileRunning()
    {
        if (!AppRunning || DebugState != DebugStateKind.Running) return;
        _ = Request("debug_breakpoints", Params(("breakpoints", DebugBreakpoints)));
    }
}
