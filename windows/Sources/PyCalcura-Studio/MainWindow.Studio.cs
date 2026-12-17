using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace PyCalcuraStudio;

/// IDE side of Optimizer Studio and Network Lab (STUDIO.md, "Desktop"; the counterpart of
/// IDEWindowController+Studio.swift): opens the tool windows, implements IStudioHost, routes job events by tag and
/// shows the running job in the status bar.
///
/// Network Lab plugs in through the partial methods declared below (`InitNetworkLab`, `NetworkFileMenu`,
/// `UpdateNetworkControls`, `OpenNetworkTool`, `StartNetworkSmoke`) and registers its windows with
/// `RegisterStudioWindow`; job routing, the job indicator, quitting and the host API then work for it unchanged.
public sealed partial class MainWindow : IStudioHost
{
    public const string OptimizerSpecMarker = "# >>> pycalcura-studio-optim-spec";
    public const string NetworkSpecMarker = "# >>> pycalcura-studio-net-spec";

    /// Every open tool window (Optimizer Studio and Network Lab), for job routing and quitting.
    private readonly List<IStudioToolWindow> studioWindows = [];
    private readonly List<OptimizerWindow> optimizerWindows = [];
    /// The running job (`job_started` … `job_finished`).
    private StudioJobInfo? studioJob;
    /// The job was started outside a Run (e.g. a profile request), so the IDE marked itself busy for it.
    private bool studioHoldsBusy;
    private readonly Dictionary<int, Action<StudioChange>> studioObservers = [];
    private int nextStudioObserver;
    private StudioSessionState? lastStudioSession;
    private string? lastStudioDirectory;
    private readonly StudioJobIndicator studioIndicator = new();
    private AppBarButton? optimizeButton;

    // MARK: Network Lab extension points (implemented in MainWindow.Network*.cs when present)

    /// Called once from InitStudio (toolbar button, state).
    partial void InitNetworkLab();
    /// Adds "New Network…" to the File menu after "New Optimization…".
    partial void NetworkFileMenu(MenuBarItem files, MenuItemFactory item);
    /// Called from UpdateStudioControls (enables its menu items and toolbar button).
    partial void UpdateNetworkControls();
    /// Opens (or shows) Network Lab for a definition script and/or a spec; sets opened.
    partial void OpenNetworkTool(string? path, JsonObject? spec, ref bool opened);
    /// `--smoke-tool network`: starts its check and sets started.
    partial void StartNetworkSmoke(string tool, string? file, ref bool started);

    // MARK: Hooks

    partial void InitStudio()
    {
        // Job indicator in the status bar, before the folder label.
        if (Status.Parent is Grid bar)
        {
            bar.ColumnDefinitions.Insert(2, new ColumnDefinition { Width = GridLength.Auto });
            foreach (var child in bar.Children.OfType<FrameworkElement>())
            {
                var column = Grid.GetColumn(child);
                if (column >= 2) Grid.SetColumn(child, column + 1);
            }
            studioIndicator.Margin = new Thickness(0, 0, 12, 0);
            Grid.SetColumn(studioIndicator, 2);
            bar.Children.Add(studioIndicator);
        }
        studioIndicator.OnStop = () => _ = StudioStop();
        studioIndicator.OnShow = () =>
        {
            if (studioJob?.Tag is { } tag) studioWindows.FirstOrDefault(window => window.StudioTag == tag)?.Activate();
        };
        optimizeButton = AddStudioToolbarButton("Optimize", StudioGlyphs.Optimizer,
                                                "Fit model parameters or minimize an objective in Optimizer Studio (Ctrl+Alt+O)",
                                                NewOptimization);
        InitNetworkLab();
    }

    /// Adds a button for a studio tool to the main toolbar (after the existing buttons, behind a separator).
    public AppBarButton AddStudioToolbarButton(string label, string glyph, string tip, Action action)
    {
        if (!Toolbar.PrimaryCommands.OfType<AppBarSeparator>().Any(separator => separator.Tag as string == "studio"))
        {
            Toolbar.PrimaryCommands.Add(new AppBarSeparator { Tag = "studio" });
        }
        var button = new AppBarButton
        {
            Label = label, Icon = new FontIcon { Glyph = glyph, Foreground = Theme.Resource("StudioAccentBrush") },
        };
        ToolTipService.SetToolTip(button, tip);
        button.Click += (_, _) => action();
        Toolbar.PrimaryCommands.Add(button);
        return button;
    }

    partial void StudioFileMenu(MenuBarItem files, MenuItemFactory item)
    {
        const VirtualKeyModifiers ctrlAlt = VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu;
        files.Items.Add(new MenuFlyoutSeparator());
        item(files, "newOptimization", "New Optimization…", NewOptimization, VirtualKey.O, ctrlAlt);
        NetworkFileMenu(files, item);
        item(files, "openInStudio", "Open in Studio", OpenInStudio);
    }

    partial void UpdateStudioControls()
    {
        if (!WorkerReady && studioJob is not null) StudioWorkerStopped("Python stopped");
        var idle = DebugState == DebugStateKind.Idle;
        if (menuItems.TryGetValue("newOptimization", out var newItem)) newItem.IsEnabled = idle;
        if (menuItems.TryGetValue("openInStudio", out var openItem)) openItem.IsEnabled = idle && SelectedTab is not null;
        if (optimizeButton is not null) optimizeButton.IsEnabled = idle;
        UpdateNetworkControls();
        StudioSessionChanged();
    }

    partial void HandleStudioEvent(string name, JsonObject message, ref bool handled)
    {
        switch (name)
        {
            case "studio_open":
                handled = StudioOpenRequested(message);
                return;
            case "job_started":
                studioJob = new StudioJobInfo(message);
                if (!Busy)
                {
                    Busy = true;
                    studioHoldsBusy = true;
                }
                SetStatus($"Running · {studioJob.Title}");
                break;
            case "job_progress":
                studioJob ??= new StudioJobInfo(message);
                studioJob.Update(message);
                break;
            case "job_finished":
                studioJob = null;
                if (studioHoldsBusy)
                {
                    studioHoldsBusy = false;
                    Busy = false;
                }
                if (WorkerReady) SetStatus(Busy ? "Python running…" : "Python ready");
                break;
            default:
                return;
        }
        handled = true;
        studioIndicator.Show(studioJob);
        if (name != "job_progress") UpdateControls();
        if (message.Str("tag") is { } tag) studioWindows.FirstOrDefault(window => window.StudioTag == tag)?.StudioJobEvent(name, message);
    }

    partial void StudioVariablesChanged()
    {
        var values = variables;
        foreach (var observer in studioObservers.Values.ToList()) observer(new StudioChange.Variables(values));
        if (lastStudioDirectory is null || !SamePath(lastStudioDirectory, ActiveDirectory))
        {
            lastStudioDirectory = ActiveDirectory;
            var directory = ActiveDirectory;
            foreach (var observer in studioObservers.Values.ToList()) observer(new StudioChange.Directory(directory));
        }
    }

    /// Python stopped (crash or restart): a running job ends as failed for its window, the indicator disappears.
    private void StudioWorkerStopped(string message)
    {
        if (studioJob is not { } job) return;
        studioJob = null;
        studioHoldsBusy = false;
        studioIndicator.Show(null);
        var frame = new JsonObject
        {
            ["v"] = 1, ["event"] = "job_finished", ["job"] = job.Id, ["status"] = "failed",
            ["summary"] = new JsonObject { ["message"] = message }, ["elapsed"] = job.Elapsed, ["tag"] = job.Tag,
        };
        if (job.Tag is { } tag) studioWindows.FirstOrDefault(window => window.StudioTag == tag)?.StudioJobEvent("job_finished", frame);
    }

    /// Quitting asks every tool window with unsaved changes.
    partial void StudioDiscardChecks(List<Func<Task<bool>>> checks)
    {
        foreach (var window in studioWindows.ToList()) checks.Add(window.ConfirmDiscard);
    }

    partial void StartStudioSmoke(string tool, string? file, ref bool started)
    {
        if (tool == "optimizer")
        {
            started = true;
            new StudioSmokeTest(StudioSmokeHost()).RunOptimizer();
            return;
        }
        StartNetworkSmoke(tool, file, ref started);
    }

    /// The IDE side of StudioSmokeTest (also for the Network Lab check).
    private StudioSmokeTest.Host StudioSmokeHost() => new(
        this,
        Console: async source =>
        {
            if (!ConsoleReady) return "The console is not ready";
            await SendConsole(source);
            return null;
        },
        Busy: () => Busy,
        Step: step => smokeStep = step,
        Finish: (error, success) =>
        {
            if (error is null) smokeSuccessLine = success;
            foreach (var window in studioWindows.ToList()) window.CloseNow();
            FinishSmoke(error);
        },
        UseDirectory: directory => smokeDirectory = directory);

    /// Tells observers about session state changes (called from UpdateControls).
    private void StudioSessionChanged()
    {
        var state = StudioSession;
        if (state == lastStudioSession) return;
        lastStudioSession = state;
        foreach (var observer in studioObservers.Values.ToList()) observer(new StudioChange.Session(state));
    }

    // MARK: IStudioHost

    public async Task<Reply> StudioRequest(string method, JsonObject? parameters = null)
    {
        if (!WorkerReady) return new Reply(null, new WorkerError("Python is not ready yet."));
        return await Request(method, parameters ?? []);
    }

    public string StudioDirectory => ActiveDirectory;
    public IReadOnlyList<WorkspaceVariable> StudioVariables => variables;
    public StudioJobInfo? StudioJob => studioJob;

    public StudioSessionState StudioSession => new(WorkerReady, Busy, DebugState != DebugStateKind.Idle, AppRunning, studioJob?.Tag,
                                                   studioJob?.Title, studioJob is not null);

    public StudioObservation StudioObserve(Action<StudioChange> handler)
    {
        var id = nextStudioObserver++;
        studioObservers[id] = handler;
        return new StudioObservation(() => studioObservers.Remove(id));
    }

    public EditorTab? StudioShowScript(string path, string? text, bool reveal)
    {
        path = System.IO.Path.GetFullPath(path);
        var previous = SelectedTab;
        EditorTab editor;
        if (OpenEditor(path) is { } existing)
        {
            string? content = text;
            if (content is null)
            {
                try { content = File.ReadAllText(path); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { content = null; }
            }
            if (content is not null && content != existing.Text) existing.Text = content;
            try
            {
                // Marks the tab saved; the file already holds this text (written by *_generate).
                existing.Save(path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                StudioLog($"Could not save {System.IO.Path.GetFileName(path)}: {error.Message}", true);
            }
            editor = existing;
        }
        else
        {
            if (text is not null)
            {
                try
                {
                    var current = File.Exists(path) ? File.ReadAllText(path) : null;
                    if (current != text) File.WriteAllText(path, text, new System.Text.UTF8Encoding(false));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    if (!smoke) ShowError(error, $"Could not write {System.IO.Path.GetFileName(path)}");
                    return null;
                }
            }
            if (!OpenScript(path, reportError: !smoke) || OpenEditor(path) is not { } opened) return null;
            editor = opened;
            if (!reveal && previous is not null && previous != opened) Editors.SelectedItem = previous.Item;
        }
        if (reveal)
        {
            Editors.SelectedItem = editor.Item;
            Activate();
            editor.Focus();
        }
        ReloadBrowser();
        UpdateControls();
        return editor;
    }

    public bool StudioRunScript(string path, Action<Reply> completion)
    {
        if (!StudioSession.CanRun)
        {
            StudioLog(Busy ? "Python is busy; run again when it is ready." : "Python is not ready to run the script.", true);
            return false;
        }
        if (continuation.Length > 0)
        {
            StudioLog("Finish the pending console command with a blank line before running a script.", true);
            return false;
        }
        string source;
        try
        {
            source = File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            StudioLog($"Could not read {System.IO.Path.GetFileName(path)}: {error.Message}", true);
            return false;
        }
        AppendOutput($"Run {System.IO.Path.GetFileName(path)}\n");
        RunStudioScript(source, System.IO.Path.GetFullPath(path), completion);
        return true;
    }

    private async void RunStudioScript(string source, string filename, Action<Reply> completion)
    {
        var reply = await RunRequest("execute", Params(("source", source), ("filename", filename)));
        completion(reply);
    }

    public async Task<Exception?> StudioStop()
    {
        var reply = await StudioRequest("job_stop");
        if (reply.Error is null) return null;
        StudioLog(reply.Message, true);
        return reply.Error;
    }

    public void StudioLog(string text, bool isError) => AppendOutput(text.EndsWith('\n') ? text : text + "\n", isError);

    public void StudioRefresh() => RefreshSnapshot();

    public void StudioClosed(IStudioToolWindow window)
    {
        studioWindows.Remove(window);
        if (window is OptimizerWindow optimizer) optimizerWindows.Remove(optimizer);
        UpdateControls();
    }

    /// Adds a tool window to job routing and the quit check (Network Lab calls this for its windows).
    public void RegisterStudioWindow(IStudioToolWindow window)
    {
        if (!studioWindows.Contains(window)) studioWindows.Add(window);
    }

    // MARK: Opening tools

    /// The tool whose definition script `source` is ("optimizer", "network"), if any.
    public static string? StudioToolOf(string source)
    {
        bool Has(string marker) => source.StartsWith(marker, StringComparison.Ordinal) || source.Contains("\n" + marker, StringComparison.Ordinal);
        if (Has(OptimizerSpecMarker)) return "optimizer";
        if (Has(NetworkSpecMarker)) return "network";
        return null;
    }

    public OptimizerWindow OpenOptimizer(string? path, JsonObject? spec)
    {
        if (path is not null && optimizerWindows.FirstOrDefault(window => !window.IsClosed && window.Edits(path)) is { } existing)
        {
            existing.Activate();
            return existing;
        }
        var window = new OptimizerWindow(this, path, spec);
        optimizerWindows.Add(window);
        RegisterStudioWindow(window);
        window.Activate();
        return window;
    }

    private void NewOptimization() => OpenOptimizer(null, null);

    /// Opens the tool for the definition script in the current editor tab.
    private void OpenInStudio()
    {
        if (DebugState != DebugStateKind.Idle || SelectedTab is not { } editor) return;
        var tool = StudioToolOf(editor.Text);
        if (tool is null)
        {
            StudioAlert("Not a tool definition script",
                        "Open in Studio works with scripts written by Optimizer Studio (…_problem.py) or Network Lab (…_net.py). "
                        + "Use New Optimization… or New Network… to start one.");
            return;
        }
        if (editor.Path is not { } path)
        {
            StudioAlert("Save the script first",
                        "The tool writes its run and validation scripts next to the definition script, so it needs a saved file.");
            return;
        }
        if (editor.IsDirty) Save(editor, path);
        OpenTool(tool, path, null);
    }

    private void OpenTool(string tool, string? path, JsonObject? spec)
    {
        if (tool == "optimizer")
        {
            OpenOptimizer(path, spec);
            return;
        }
        var opened = false;
        OpenNetworkTool(path, spec, ref opened);
        if (!opened) AppendOutput("Network Lab is not available in the Windows version yet. The generated scripts run in the console.\n", true);
    }

    /// `studio_open` from `pycalcura_studio.studio.open_*`; false for an unknown tool.
    private bool StudioOpenRequested(JsonObject frame)
    {
        var tool = frame.Str("tool") ?? "";
        if (tool is not ("optimizer" or "network"))
        {
            StudioLog($"Unknown tool requested: {(tool.Length == 0 ? "none" : tool)}", true);
            return true;
        }
        string? path = null;
        if (frame.Str("path") is { Length: > 0 } text)
        {
            path = System.IO.Path.IsPathRooted(text) ? text : System.IO.Path.Combine(ActiveDirectory, text);
        }
        if (tool == "network")
        {
            var opened = false;
            OpenNetworkTool(path, frame.Obj("spec"), ref opened);
            return opened;
        }
        OpenOptimizer(path, frame.Obj("spec"));
        return true;
    }

    private async void StudioAlert(string title, string text)
    {
        if (smoke) return;
        var dialog = new ContentDialog
        {
            Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, CloseButtonText = "OK",
        };
        await ShowDialog(dialog);
    }
}
