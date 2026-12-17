using System.Text.Json.Nodes;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace PyCalcuraStudio;

/// Optimizer Studio (STUDIO.md; the counterpart of OptimizerWindowController.swift): fits model parameters to data
/// (`fit`) or minimizes an objective (`minimize`). The window edits the spec in steps (Data → Model → Parameters → Run →
/// Validation), checks it with `optim_check`, writes the scripts with `optim_generate`, runs `<name>_run.py`, follows
/// the job events and shows the optimizer report.
public sealed class OptimizerWindow : Window, IStudioToolWindow
{
    private enum ActivityKind { Idle, Loading, Saving, Running, Reporting, Profiling }

    private readonly IStudioHost host;
    public OptimizerDocument Problem { get; }
    public OptimizerLibrary Library { get; private set; } = OptimizerLibrary.Empty;
    public OptimizerCheck? Check { get; private set; }
    public JsonObject? Report { get; private set; }
    /// The last `job_finished` status of a run of this problem (finished, stopped, failed).
    public string? LastJobStatus { get; private set; }
    /// Figure ids from the last figure request.
    public List<int> LastFigures { get; private set; } = [];
    public JsonObject? LastProfile { get; private set; }
    /// Suppresses dialogs (smoke tests).
    public bool Testing { get; set; }
    private ActivityKind activity = ActivityKind.Idle;
    private string profiling = "";
    private readonly StudioObservation observation;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer checkTimer;
    private int checkGeneration;
    private bool checkPending;
    private bool checking;
    private bool libraryPending = true;
    private string? parsePending;
    private bool reportPending;
    private bool externalRun;
    /// A job with this tag that is not an optimizer run (e.g. a profile started elsewhere).
    private bool ignoringJob;
    private string? runStatus;
    /// Generated files by role (problem, run, validate, data) from the last save.
    private Dictionary<string, string> generated = [];
    private bool closeConfirmed;
    private bool closed;
    private static int windowCount;

    private readonly Grid root = new();
    private readonly StepSidebar steps = new([
        new("data", "Data", StudioGlyphs.Table),
        new("model", "Model", StudioGlyphs.Function),
        new("parameters", "Parameters", StudioGlyphs.Sliders),
        new("run", "Run", StudioGlyphs.Play),
        new("validation", "Validation", StudioGlyphs.Seal),
    ], "Optimizer Studio");
    public OptimizerDataPane DataPane { get; } = new();
    public OptimizerModelPane ModelPane { get; } = new();
    public OptimizerParametersPane ParametersPane { get; } = new();
    public OptimizerRunPane RunPane { get; } = new();
    public OptimizerValidationPane ValidationPane { get; } = new();
    private readonly Grid container = new();
    private OptimizerPane? shownPane;
    private readonly Button checkButton;
    private readonly Button saveButton;
    private readonly Button scriptButton;
    private readonly Button runButton;
    private readonly Button stopButton;
    private readonly Button validateButton;
    private readonly TextBox nameField = StudioUI.Field("name", 130);
    private readonly StudioSegmented modeControl = new("Fit to data", "Minimize objective");
    private readonly FontIcon statusIcon = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock statusLabel = StudioUI.Label("", 11.5);
    private readonly TextBlock savedLabel = StudioUI.Label("", 11, foreground: StudioUI.Muted);

    public OptimizerWindow(IStudioHost host, string? path, JsonObject? spec)
    {
        this.host = host;
        path = path is null ? null : System.IO.Path.GetFullPath(path);
        var directory = path is not null ? System.IO.Path.GetDirectoryName(path) ?? host.StudioDirectory : host.StudioDirectory;
        OptimizerSpec initial;
        if (spec is not null)
        {
            initial = new OptimizerSpec(spec);
            if (!spec.ContainsKey("name") && path is not null) initial.Name = OptimizerDocument.NameOf(path);
        }
        else if (path is not null)
        {
            initial = OptimizerSpec.NewProblem(OptimizerDocument.NameOf(path));
        }
        else
        {
            initial = OptimizerSpec.NewProblem(OptimizerDocument.UniqueName("fit", directory));
        }
        Problem = new OptimizerDocument(initial, spec is not null ? path : null, directory);
        checkButton = StudioUI.Button("Check", StudioGlyphs.Check, () => CheckNow(), tip: "Check the problem and evaluate the start values");
        saveButton = StudioUI.Button("Save", StudioGlyphs.Save, () => _ = Save(),
                                     tip: "Write the definition, run and validation scripts (Ctrl+S)");
        scriptButton = StudioUI.Button("", StudioGlyphs.Document, ShowScript, tip: "Show the definition script in the editor");
        runButton = StudioUI.Button("Run", StudioGlyphs.Play, Run, prominent: true, tip: "Save and run the optimization (Ctrl+R)");
        stopButton = StudioUI.Button("Stop", StudioGlyphs.Stop, Stop, tip: "Stop the run and keep the best point so far (Ctrl+.)");
        validateButton = StudioUI.Button("Validate", StudioGlyphs.Seal, () =>
        {
            FetchReport(select: true);
            ShowPane("validation");
        }, tip: "Show the validation of the last result in the session");
        WindowSupport.Prepare(this, "Optimizer Studio", 1120, 760, 860, 560, cascade: windowCount++);
        checkTimer = DispatcherQueue.CreateTimer();
        checkTimer.IsRepeating = false;
        checkTimer.Tick += (_, _) => CheckNow();
        Build();
        Wire();
        if (spec is null && path is not null)
        {
            Problem.Path = path;
            parsePending = path;
            activity = ActivityKind.Loading;
        }
        observation = host.StudioObserve(StudioChanged);
        AppWindow.Closing += WindowClosing;
        Closed += (_, _) => Cleanup();
        StartPendingWork();
        RefreshAll();
        ScheduleCheck(0.05);
    }

    /// Spec name: routes `job_*` events whose `tag` equals it to this window.
    public string StudioTag => Problem.Spec.Name;

    /// The definition script (`<name>_problem.py`), null until the first save.
    public string? Path => Problem.Path;

    /// Whether this window edits the definition script at `path`.
    public bool Edits(string path) => Problem.Path is { } current && MainWindow.SamePath(current, path);

    public bool IsClosed => closed;
    public bool IsLoaded => activity != ActivityKind.Loading;
    public bool IsIdle => activity == ActivityKind.Idle;

    private void SetActivity(ActivityKind kind, string profile = "")
    {
        activity = kind;
        profiling = profile;
        UpdateControls();
    }

    // MARK: Layout

    private void Build()
    {
        root.Background = Theme.Resource("StudioCanvasBrush");
        modeControl.OnChange = _ => ModeChanged();
        AutomationProperties.SetName(modeControl, "Problem type");
        ToolTipService.SetToolTip(nameField, "Problem name: an identifier, also the prefix of the files");
        AutomationProperties.SetName(nameField, "Problem name");
        nameField.LostFocus += (_, _) => NameEditingEnded();
        nameField.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            NameEditingEnded();
            args.Handled = true;
        };
        var nameLabel = StudioUI.Label("Name", 11.5, foreground: StudioUI.Muted);
        var toolbar = new StudioToolbarRow([checkButton, saveButton, scriptButton, StudioToolbarRow.Separator(), runButton, stopButton, validateButton],
                                           [nameLabel, nameField, modeControl]);
        statusIcon.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        var statusBar = new StudioToolbarRow([statusIcon, statusLabel], [savedLabel]) { Padding = new Thickness(12, 3, 12, 3), MinHeight = 26, Height = 26 };
        statusBar.Tapped += (_, _) => StatusClicked();
        ToolTipService.SetToolTip(statusBar, "Click to go to the step with the first problem");

        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var body = new Grid();
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1) });
        body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        body.Children.Add(steps);
        var sideLine = StudioUI.Line(vertical: true);
        sideLine.VerticalAlignment = VerticalAlignment.Stretch;
        sideLine.Height = double.NaN;
        Grid.SetColumn(sideLine, 1);
        body.Children.Add(sideLine);
        Grid.SetColumn(container, 2);
        body.Children.Add(container);
        UIElement[] rows = [toolbar, StudioUI.Line(), body, StudioUI.Line(), statusBar];
        for (var index = 0; index < rows.Length; index++)
        {
            Grid.SetRow((FrameworkElement)rows[index], index);
            root.Children.Add(rows[index]);
        }
        Content = root;
        Theme.Dark = root.ActualTheme == ElementTheme.Dark;
        root.ActualThemeChanged += (_, _) =>
        {
            Theme.Dark = root.ActualTheme == ElementTheme.Dark;
            RefreshAll();
        };
        // Any text field that ends editing starts a new undo step.
        root.LosingFocus += (_, _) => Problem.BreakCoalescing();
        AddShortcuts();
        ShowPane("data");
    }

    private void AddShortcuts()
    {
        void Add(VirtualKey key, VirtualKeyModifiers modifiers, Action action, bool textAware = false)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) =>
            {
                // Undo and redo stay with text fields and the code editor while they have the focus.
                if (textAware && TextHasFocus()) return;
                args.Handled = true;
                action();
            };
            root.KeyboardAccelerators.Add(accelerator);
        }
        const VirtualKeyModifiers ctrl = VirtualKeyModifiers.Control;
        Add(VirtualKey.S, ctrl, () => _ = Save());
        Add(VirtualKey.R, ctrl, Run);
        Add(VirtualKey.F5, VirtualKeyModifiers.None, Run);
        Add((VirtualKey)190, ctrl, Stop);
        Add(VirtualKey.F5, VirtualKeyModifiers.Shift, Stop);
        Add(VirtualKey.W, ctrl, Close);
        Add(VirtualKey.Z, ctrl, Undo, textAware: true);
        Add(VirtualKey.Y, ctrl, Redo, textAware: true);
        Add(VirtualKey.Z, ctrl | VirtualKeyModifiers.Shift, Redo, textAware: true);
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }

    private bool TextHasFocus()
    {
        if (root.XamlRoot is null) return false;
        for (var element = FocusManager.GetFocusedElement(root.XamlRoot) as DependencyObject; element is not null;
             element = VisualTreeHelper.GetParent(element))
        {
            if (element is TextBox or RichEditBox or PasswordBox || element == ModelPane.Code.Control) return true;
        }
        return false;
    }

    public void Undo()
    {
        if (Problem.CanUndo) Problem.Undo();
        else WindowSupport.Beep();
    }

    public void Redo()
    {
        if (Problem.CanRedo) Problem.Redo();
        else WindowSupport.Beep();
    }

    private void Wire()
    {
        OptimizerEdit edit = (action, key, change) => Problem.Edit(action, key, change);
        foreach (var pane in Panes.Values) pane.OnEdit = edit;
        ModelPane.OnEvaluate = () => CheckNow();
        RunPane.OnRun = Run;
        RunPane.OnStop = Stop;
        ValidationPane.OnFigures = OpenFigures;
        ValidationPane.OnProfile = Profile;
        ValidationPane.OnRefresh = () => FetchReport(select: false);
        ValidationPane.SolverLabel = id => Library.Solver(id)?.Label ?? id;
        steps.OnSelect = (_, step) => ShowPane(step.Id);
        Problem.OnChange = DocumentChanged;
    }

    private Dictionary<string, OptimizerPane> Panes => new()
    {
        ["data"] = DataPane, ["model"] = ModelPane, ["parameters"] = ParametersPane, ["run"] = RunPane, ["validation"] = ValidationPane,
    };

    /// Shows the pane of a step (data, model, parameters, run, validation).
    public void ShowPane(string id)
    {
        if (!Panes.TryGetValue(id, out var pane)) return;
        if (steps.SelectedStep?.Id != id) steps.Select(id);
        if (shownPane == pane) return;
        container.Children.Clear();
        container.Children.Add(pane);
        shownPane = pane;
        RefreshAll();
    }

    public string? SelectedStep => steps.SelectedStep?.Id;

    // MARK: State

    private OptimizerPaneState State => new(Problem.Spec, Library, Check, host.StudioVariables, host.StudioSession);

    private void RefreshAll()
    {
        if (closed) return;
        var state = State;
        foreach (var pane in Panes.Values) pane.Update(state);
        if (nameField.FocusState == FocusState.Unfocused && nameField.Text != state.Spec.Name)
        {
            nameField.Text = state.Spec.Name;
            nameField.Foreground = Theme.Text.Brush;
        }
        modeControl.Selected = state.Spec.IsFit ? 0 : 1;
        Title = $"Optimizer Studio — {state.Spec.Name}{(Problem.IsDirty ? " •" : "")}";
        RefreshSteps();
        RefreshStatus();
        UpdateControls();
    }

    private void RefreshSteps()
    {
        var spec = Problem.Spec;
        foreach (var id in new[] { "data", "model", "parameters" })
        {
            var status = StepSidebar.Status.None;
            if (Check is { } check)
            {
                var list = check.DiagnosticsFor(id, spec.Mode);
                status = list.Any(item => item.Severity == OptimizerDiagnostic.Level.Error) ? StepSidebar.Status.Error
                    : list.Count == 0 ? StepSidebar.Status.Ok : StepSidebar.Status.Warning;
            }
            steps.SetStatus(status, id);
        }
        static string Plural(int count, string word) => $"{count} {word}{(count == 1 ? "" : "s")}";
        var dataSubtitle = spec.IsFit
            ? $"{Plural(spec.Inputs.Count, "input")} · {Plural(spec.Outputs.Count, "output")}"
            : spec.DataNames.Count == 0 ? "No data" : Plural(spec.DataNames.Count, "constant");
        steps.SetSubtitle(dataSubtitle, "data");
        var text = spec.Function.Form == "code" ? "Code" : spec.Function.Expression;
        steps.SetSubtitle(text.Length == 0 ? (spec.IsFit ? "No model yet" : "No objective yet") : text, "model");
        var solver = Library.Solver(spec.Solver)?.Label ?? spec.Solver;
        steps.SetSubtitle($"{spec.Parameters.Count} param. · {solver}", "parameters");
        steps.SetStatus(activity == ActivityKind.Running ? StepSidebar.Status.Running : runStatus switch
        {
            "converged" or "finished" => StepSidebar.Status.Ok,
            "stopped" or "max_iter" => StepSidebar.Status.Warning,
            "failed" => StepSidebar.Status.Error,
            _ => StepSidebar.Status.None,
        }, "run");
        steps.SetSubtitle(RunPane.LastStep > 0 ? $"{RunPane.LastStep} evaluations" : null, "run");
        if (Report is { } report)
        {
            var info = report.Obj("diagnostics") ?? [];
            var warnings = (info.Arr("warnings")?.Count ?? 0) > 0 || info.Bool("identifiable") == false;
            steps.SetStatus(report.Str("status") == "failed" ? StepSidebar.Status.Error
                            : warnings ? StepSidebar.Status.Warning : StepSidebar.Status.Ok, "validation");
            var train = report.Obj("metrics")?.Obj("train");
            steps.SetSubtitle(train?["r2"] is not null ? $"R² {StudioFormatting.Number(train["r2"], 4)}"
                              : $"f = {StudioFormatting.Number(report["fun"], 4)}", "validation");
        }
        else
        {
            steps.SetStatus(StepSidebar.Status.None, "validation");
            steps.SetSubtitle(null, "validation");
        }
    }

    private void RefreshStatus()
    {
        void Show(string text, string glyph, Theme.Pair color)
        {
            statusLabel.Text = text;
            ToolTipService.SetToolTip(statusLabel, text);
            statusIcon.Glyph = glyph;
            statusIcon.Foreground = color.Brush;
            AutomationProperties.SetName(statusLabel, text);
        }
        switch (activity)
        {
            case ActivityKind.Loading:
                Show($"Reading {(Problem.Path is { } file ? System.IO.Path.GetFileName(file) : "the script")}…", StudioGlyphs.Document, Theme.Muted);
                break;
            case ActivityKind.Saving:
                Show("Writing the scripts…", StudioGlyphs.Save, Theme.Accent);
                break;
            case ActivityKind.Running:
                Show($"Running {System.IO.Path.GetFileName(Problem.RunPath)}…", StudioGlyphs.Play, Theme.Accent);
                break;
            case ActivityKind.Reporting:
                Show("Preparing the validation…", StudioGlyphs.Seal, Theme.Accent);
                break;
            case ActivityKind.Profiling:
                Show($"Profiling {profiling}…", StudioGlyphs.Chart, Theme.Accent);
                break;
            default:
                if (!host.StudioSession.Ready) Show("Waiting for Python…", StudioGlyphs.Clock, Theme.Muted);
                else if (Check is { HasErrors: true } failed)
                {
                    var count = failed.Errors.Count;
                    Show($"{count} problem{(count == 1 ? "" : "s")}: {failed.Errors[0].Message}", StudioGlyphs.Error, Theme.Danger);
                }
                else if (Check is { } warned && warned.Warnings.Count > 0) Show(warned.Warnings[0].Message, StudioGlyphs.Warning, Theme.Amber);
                else if (checking || Check is null) Show("Checking…", StudioGlyphs.Ellipsis, Theme.Muted);
                else Show("Ready to run", StudioGlyphs.Success, Theme.Success);
                break;
        }
        savedLabel.Text = Problem.Path is { } path
            ? (Problem.IsDirty ? "Edited · " : "Saved · ") + System.IO.Path.GetFileName(path)
            : $"Not saved · {System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(Problem.Directory))}";
    }

    private bool CanRun
    {
        get
        {
            var session = host.StudioSession;
            return session.CanRun && !session.JobRunning && activity == ActivityKind.Idle && !(Check?.HasErrors ?? false);
        }
    }

    private bool CanStop
    {
        get
        {
            var session = host.StudioSession;
            if (activity == ActivityKind.Running) return true;
            if (activity == ActivityKind.Profiling) return session.JobRunning;
            return session.JobRunning && session.JobTag == StudioTag;
        }
    }

    private void UpdateControls()
    {
        if (closed) return;
        var session = host.StudioSession;
        var quiet = session.Quiet;
        checkButton.IsEnabled = quiet && activity == ActivityKind.Idle;
        saveButton.IsEnabled = quiet && activity == ActivityKind.Idle;
        scriptButton.IsEnabled = Problem.Path is { } path && File.Exists(path);
        runButton.IsEnabled = CanRun;
        stopButton.IsEnabled = CanStop;
        validateButton.IsEnabled = session.CanRun && activity == ActivityKind.Idle
                                   && host.StudioVariables.Any(variable => variable.Name == Problem.ResultName);
        RunPane.SetControls(CanRun, CanStop);
        modeControl.IsEnabled = activity is ActivityKind.Idle or ActivityKind.Reporting;
    }

    // MARK: Changes

    private void DocumentChanged(OptimizerSpec previous)
    {
        RefreshAll();
        ScheduleCheck();
    }

    private void StudioChanged(StudioChange change)
    {
        if (closed) return;
        switch (change)
        {
            case StudioChange.Variables:
                RefreshAll();
                ScheduleCheck();
                break;
            case StudioChange.Session(var state):
                if (state.Ready) StartPendingWork();
                if (checkPending && state.Quiet) CheckNow();
                if (reportPending && state.CanRun && activity == ActivityKind.Idle)
                {
                    reportPending = false;
                    FetchReport(select: false, quiet: true);
                }
                RefreshAll();
                break;
            case StudioChange.Directory(var directory):
                if (Problem.Path is null)
                {
                    Problem.Directory = directory;
                    RefreshStatus();
                }
                break;
        }
    }

    /// Loads the solver library and parses the definition script once Python is ready.
    private async void StartPendingWork()
    {
        if (!host.StudioSession.Ready) return;
        if (parsePending is { } path && !host.StudioSession.Busy)
        {
            parsePending = null;
            Load(path);
        }
        if (!libraryPending) return;
        libraryPending = false;
        var reply = await host.StudioRequest("optim_library");
        if (closed) return;
        if (reply.Ok)
        {
            Library = new OptimizerLibrary(reply.Result);
            RefreshAll();
        }
        else
        {
            libraryPending = true;
            host.StudioLog($"Optimizer Studio: the solver library is unavailable: {reply.Message}", true);
        }
    }

    private async void Load(string path)
    {
        string source;
        try
        {
            source = File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            SetActivity(ActivityKind.Idle);
            host.StudioLog($"Could not read {System.IO.Path.GetFileName(path)}: {error.Message}", true);
            return;
        }
        var reply = await host.StudioRequest("optim_parse", MainWindow.Params(("source", source)));
        if (closed) return;
        var file = System.IO.Path.GetFileName(path);
        if (reply.Ok)
        {
            var parsed = reply.Result.Obj("spec") ?? [];
            var spec = new OptimizerSpec(parsed);
            if (!parsed.ContainsKey("name")) spec.Name = OptimizerDocument.NameOf(path);
            Problem.Directory = System.IO.Path.GetDirectoryName(path) ?? Problem.Directory;
            Problem.Load(spec, saved: true);
            foreach (var warning in reply.Result.Strings("warnings")) host.StudioLog($"{file}: {warning}", true);
        }
        else
        {
            host.StudioLog($"Could not open {file} in Optimizer Studio: {reply.Message}", true);
            Alert("Could not read the problem", reply.Message);
        }
        SetActivity(ActivityKind.Idle);
        RefreshAll();
        CheckNow();
    }

    // MARK: Check

    private void ScheduleCheck(double delay = 0.4)
    {
        checkTimer.Stop();
        checkTimer.Interval = TimeSpan.FromSeconds(delay);
        checkTimer.Start();
    }

    /// Runs `optim_check` now (or as soon as Python is free).
    public async void CheckNow()
    {
        checkTimer.Stop();
        if (closed || activity == ActivityKind.Loading) return;
        if (!host.StudioSession.Quiet)
        {
            checkPending = true;
            return;
        }
        checkPending = false;
        checkGeneration += 1;
        var generation = checkGeneration;
        var spec = Problem.Spec.Clone();
        checking = true;
        RefreshStatus();
        var reply = await host.StudioRequest("optim_check", MainWindow.Params(("spec", spec.ToJson()), ("directory", Problem.Directory)));
        if (closed || generation != checkGeneration) return;
        checking = false;
        // A failed request is not a problem of the spec: keep Run possible and say why there is no check.
        Check = reply.Ok
            ? new OptimizerCheck(reply.Result, spec)
            : new OptimizerCheck(new JsonObject
            {
                ["diagnostics"] = new JsonArray(new JsonObject
                {
                    ["path"] = "", ["severity"] = "warning", ["message"] = $"The problem could not be checked: {reply.Message}",
                }),
            }, spec);
        RefreshAll();
    }

    // MARK: Save

    /// Writes all files with `optim_generate` and shows the definition script in an editor tab.
    public async Task<bool> Save(bool reveal = false)
    {
        if (activity is not (ActivityKind.Idle or ActivityKind.Running)) return false;
        if (!host.StudioSession.Quiet)
        {
            host.StudioLog("Python is busy; save again when it is ready.", true);
            return false;
        }
        if (!OptimizerSpec.IsIdentifier(Problem.Spec.Name))
        {
            Alert("Invalid name", "The problem name must be an identifier (letters, digits and _).");
            return false;
        }
        var target = Problem.ProblemPath;
        if (File.Exists(target) && !Edits(target) && !Testing)
        {
            var dialog = new ContentDialog
            {
                Title = $"Replace {System.IO.Path.GetFileName(target)}?",
                Content = $"A problem named {Problem.Spec.Name} already exists in this folder. Saving replaces its scripts "
                          + "(code in its user region is kept).",
                PrimaryButtonText = "Replace", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
            };
            if (await WindowSupport.ShowDialog(dialog, root) != ContentDialogResult.Primary) return false;
        }
        return await Generate(reveal);
    }

    private async Task<bool> Generate(bool reveal)
    {
        var spec = Problem.Spec.Clone();
        var parameters = MainWindow.Params(("spec", spec.ToJson()), ("directory", Problem.Directory));
        try
        {
            if (File.Exists(Problem.ProblemPath)) parameters["sources"] = new JsonObject { ["problem"] = File.ReadAllText(Problem.ProblemPath) };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Without the old source the user region starts empty.
        }
        var previous = activity;
        SetActivity(ActivityKind.Saving);
        var reply = await host.StudioRequest("optim_generate", parameters);
        SetActivity(previous == ActivityKind.Running ? ActivityKind.Running : ActivityKind.Idle);
        if (closed) return false;
        if (!reply.Ok)
        {
            host.StudioLog($"Could not save {spec.Name}: {reply.Message}", true);
            Alert("Could not save the scripts", reply.Message);
            RefreshAll();
            return false;
        }
        var files = new Dictionary<string, string>();
        string? problemSource = null;
        var names = new List<string>();
        foreach (var file in reply.Result.Objects("files"))
        {
            if (file.Str("path") is not { } path) continue;
            var full = System.IO.Path.GetFullPath(System.IO.Path.Combine(Problem.Directory, path));
            names.Add(System.IO.Path.GetFileName(full));
            var role = file.Str("role") ?? System.IO.Path.GetFileName(full);
            files[role] = full;
            if (role is "problem" or "definition" || full.EndsWith("_problem.py", StringComparison.OrdinalIgnoreCase))
            {
                files["problem"] = full;
                problemSource = file.Str("source");
            }
        }
        if (reply.Result.Str("data") is { } data) files["data"] = System.IO.Path.GetFullPath(System.IO.Path.Combine(Problem.Directory, data));
        generated = files;
        var problem = files.GetValueOrDefault("problem") ?? Problem.ProblemPath;
        if (Problem.Spec.SameAs(spec)) Problem.MarkSaved();
        Problem.Path = problem;
        host.StudioShowScript(problem, problemSource, reveal);
        host.StudioLog("Optimizer Studio saved " + string.Join(", ", names), false);
        foreach (var warning in reply.Result.Strings("warnings")) host.StudioLog(warning, true);
        RefreshAll();
        return true;
    }

    // MARK: Run

    /// Saves, then runs `<name>_run.py`; the window follows the job and shows the report afterwards.
    public async void Run()
    {
        if (!CanRun)
        {
            if (Check is { HasErrors: true } check)
            {
                ShowPane(check.Errors[0].Step(Problem.Spec.Mode) ?? "data");
                WindowSupport.Beep();
            }
            return;
        }
        if (!await Save() || closed) return;
        var path = generated.GetValueOrDefault("run") ?? Problem.RunPath;
        SetActivity(ActivityKind.Running);
        externalRun = false;
        runStatus = null;
        LastJobStatus = null;
        ShowPane("run");
        RunPane.SetStatus("Starting…", System.IO.Path.GetFileName(path), Theme.Accent, pulsing: true);
        if (!host.StudioRunScript(path, RunReturned))
        {
            SetActivity(ActivityKind.Idle);
            RunPane.SetStatus("Could not start", "Python is busy", Theme.Danger);
        }
        RefreshAll();
    }

    private void RunReturned(Reply reply)
    {
        if (closed) return;
        SetActivity(ActivityKind.Idle);
        if (reply.Error is null)
        {
            FetchReport(select: true);
            return;
        }
        runStatus ??= "failed";
        RunPane.SetStatus("Failed", reply.Message, Theme.Danger);
        RefreshAll();
    }

    /// Asks the running job to stop (the best point so far is kept).
    public void Stop()
    {
        if (!CanStop) return;
        _ = host.StudioStop();
        RunPane.SetStatus("Stopping…", "", Theme.Amber, pulsing: true);
    }

    // MARK: Report, profiles, figures

    /// Fills the validation from `optim_report` of `<name>_result`.
    public async void FetchReport(bool select, bool quiet = false)
    {
        if (activity != ActivityKind.Idle) return;
        SetActivity(ActivityKind.Reporting);
        var name = Problem.ResultName;
        var reply = await host.StudioRequest("optim_report", MainWindow.Params(("result", name)));
        if (closed) return;
        SetActivity(ActivityKind.Idle);
        if (reply.Ok)
        {
            Report = reply.Result;
            ValidationPane.Show(reply.Result);
            RunPane.ShowHistory([.. reply.Result.Objects("history")]);
            if (reply.Result.Str("status") is { } status) runStatus = status;
            if (select) ShowPane("validation");
        }
        else
        {
            if (!quiet) host.StudioLog($"No validation for {name}: {reply.Message}", true);
            if (Report is null) ValidationPane.Show(null, $"No result to validate yet ({reply.Message}).");
        }
        RefreshAll();
    }

    /// Runs `optim_profile` for a free parameter (a job; progress arrives as job events).
    public async void Profile(string parameter)
    {
        if (!host.StudioSession.CanRun || activity != ActivityKind.Idle) return;
        SetActivity(ActivityKind.Profiling, parameter);
        ValidationPane.ProfileStarted(parameter);
        RefreshStatus();
        var reply = await host.StudioRequest("optim_profile",
                                             MainWindow.Params(("result", Problem.ResultName), ("parameter", parameter), ("points", 21)));
        if (closed) return;
        SetActivity(ActivityKind.Idle);
        if (reply.Ok) LastProfile = reply.Result;
        else host.StudioLog($"Profile of {parameter} failed: {reply.Message}", true);
        ValidationPane.ShowProfile(reply, parameter);
        RefreshAll();
    }

    /// Creates figures with `optim_report` and shows them in plot windows.
    public async void OpenFigures(List<string> names)
    {
        if (!host.StudioSession.CanRun || activity != ActivityKind.Idle) return;
        SetActivity(ActivityKind.Reporting);
        var figures = new JsonArray([.. names.Select(name => (JsonNode?)name)]);
        var reply = await host.StudioRequest("optim_report", MainWindow.Params(("result", Problem.ResultName), ("figures", figures)));
        if (closed) return;
        SetActivity(ActivityKind.Idle);
        if (reply.Ok)
        {
            LastFigures = [.. (reply.Result.Arr("figures") ?? []).Select(Json.AsInt).OfType<int>()];
            Report = reply.Result;
            ValidationPane.Show(reply.Result);
            // The figures exist in the session's plot store; a snapshot opens their plot windows.
            host.StudioRefresh();
        }
        else
        {
            host.StudioLog($"Could not create the figures: {reply.Message}", true);
        }
        RefreshAll();
    }

    // MARK: Job events

    public void StudioJobEvent(string name, JsonObject frame)
    {
        if (closed) return;
        if (activity == ActivityKind.Profiling)
        {
            if (name == "job_progress")
            {
                ValidationPane.ProfileProgress(frame.Int("step") ?? 0, frame.Int("total"), frame.Obj("metrics") ?? []);
            }
            UpdateControls();
            return;
        }
        if (name == "job_started") ignoringJob = (frame.Str("kind") ?? "optimizer") != "optimizer" && activity != ActivityKind.Running;
        if (ignoringJob)
        {
            if (name == "job_finished") ignoringJob = false;
            UpdateControls();
            return;
        }
        switch (name)
        {
            case "job_started":
                externalRun = activity != ActivityKind.Running;
                runStatus = null;
                LastJobStatus = null;
                var starts = new Dictionary<string, double>();
                foreach (var parameter in Problem.Spec.Parameters) starts[parameter.Name] = parameter.Initial;
                RunPane.Reset(starts, frame.Str("title") ?? $"Optimizing {StudioTag}");
                if (externalRun) ShowPane("run");
                break;
            case "job_progress":
                RunPane.Progress(frame.Int("step") ?? 0, StudioFormatting.Double(frame["elapsed"]) ?? 0, frame.Obj("metrics") ?? []);
                if (RunPane.LastStep % 25 == 0) steps.SetSubtitle($"{RunPane.LastStep} evaluations", "run");
                return;
            case "job_finished":
                var status = frame.Str("status") ?? "failed";
                LastJobStatus = status;
                var summary = frame.Obj("summary") ?? [];
                RunPane.Finish(status, summary, StudioFormatting.Double(frame["elapsed"]));
                runStatus = summary.Str("status") ?? (status == "finished" ? "converged" : status);
                if (externalRun) reportPending = true;
                break;
            default:
                return;
        }
        RefreshAll();
    }

    // MARK: Actions

    private void ShowScript()
    {
        if (Problem.Path is { } path) host.StudioShowScript(path, null, true);
    }

    private void StatusClicked()
    {
        if (Check?.Diagnostics.FirstOrDefault() is { } first && first.Step(Problem.Spec.Mode) is { } step) ShowPane(step);
    }

    private void ModeChanged()
    {
        var mode = modeControl.Selected == 1 ? "minimize" : "fit";
        if (mode == Problem.Spec.Mode) return;
        var library = Library;
        Problem.Edit(mode == "fit" ? "Fit to Data" : "Minimize Objective", spec =>
        {
            spec.Mode = mode;
            if (library.Solver(spec.Solver) is { } solver && solver.Incompatibility(spec) is null) return;
            if (library.Solver(spec.Solver) is null && library.Solvers.Count == 0) return;
            string[] preferred = mode == "fit" ? ["least_squares"]
                : spec.HasNonlinear || spec.HasLinear ? ["slsqp", "trust_constr"] : ["nelder_mead", "lbfgsb", "slsqp"];
            var choice = preferred.FirstOrDefault(id => library.Solver(id) is { } item && item.Incompatibility(spec) is null)
                         ?? library.Solvers.FirstOrDefault(item => item.Incompatibility(spec) is null)?.Id;
            if (choice is null) return;
            spec.Solver = choice;
            spec.Options = [];
        });
    }

    private void NameEditingEnded()
    {
        var name = nameField.Text.Trim();
        if (name == Problem.Spec.Name) return;
        if (!OptimizerSpec.IsIdentifier(name))
        {
            nameField.Foreground = Theme.Danger.Brush;
            ToolTipService.SetToolTip(nameField, "Use letters, digits and _ (not starting with a digit)");
            WindowSupport.Beep();
            return;
        }
        nameField.Foreground = Theme.Text.Brush;
        if (Problem.Spec.ParameterNames.Contains(name) || Problem.Spec.Inputs.Contains(name))
        {
            nameField.Foreground = Theme.Danger.Brush;
            ToolTipService.SetToolTip(nameField, $"{name} is already a parameter or data variable");
            return;
        }
        ToolTipService.SetToolTip(nameField, "Problem name: an identifier, also the prefix of the files");
        Problem.Edit("Rename Problem", spec => spec.Name = name);
    }

    // MARK: Window

    private async void WindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closeConfirmed || !Problem.IsDirty || Testing) return;
        args.Cancel = true;
        var dialog = new ContentDialog
        {
            Title = $"Save the changes to {Problem.Spec.Name}?", Content = "Saving writes the definition, run and validation scripts.",
            PrimaryButtonText = "Save", SecondaryButtonText = "Don’t Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
        };
        switch (await WindowSupport.ShowDialog(dialog, root))
        {
            case ContentDialogResult.Primary:
                if (await Save()) CloseNow();
                break;
            case ContentDialogResult.Secondary:
                Problem.MarkSaved();
                CloseNow();
                break;
        }
    }

    /// Asks before discarding unsaved changes (used when quitting).
    public async Task<bool> ConfirmDiscard()
    {
        if (!Problem.IsDirty || Testing) return true;
        Activate();
        var dialog = new ContentDialog
        {
            Title = $"Discard changes to {Problem.Spec.Name}?", Content = "The Optimizer Studio problem has unsaved changes.",
            PrimaryButtonText = "Discard Changes", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        var discard = await WindowSupport.ShowDialog(dialog, root) == ContentDialogResult.Primary;
        if (discard) Problem.MarkSaved();
        return discard;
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
        checkTimer.Stop();
        observation.Dispose();
        host.StudioClosed(this);
    }

    private async void Alert(string title, string text)
    {
        if (Testing || closed) return;
        var dialog = new ContentDialog
        {
            Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            CloseButtonText = "OK",
        };
        await WindowSupport.ShowDialog(dialog, root);
    }

    // MARK: - Test hooks (StudioSmokeTest)

    /// Writes new files to `directory` and suppresses dialogs.
    public void TestUse(string directory)
    {
        Testing = true;
        if (Problem.Path is null) Problem.Directory = directory;
        RefreshStatus();
    }

    /// Changes the spec through the problem (undoable, like a pane edit).
    public void TestEdit(string action, Action<OptimizerSpec> change) => Problem.Edit(action, change);

    /// Whether the last check describes the current spec.
    public bool CheckIsCurrent => Check?.Checked.SameAs(Problem.Spec) == true && !checking;

    /// Confirms "Add as Parameters" for the unknown names of the model.
    public List<string> TestAddUnknownParameters()
    {
        var names = ModelPane.UnknownParameterCandidates.ToList();
        ModelPane.AddUnknownParameters();
        return names;
    }

    /// The run pane's evaluation count and status text.
    public (int Step, string Status) RunProgress => (RunPane.LastStep, RunPane.StatusText);

    /// Renders the window content with the pane of `step` (in the current app theme) to a PNG file.
    public async Task<bool> TestRender(string step, string path)
    {
        try
        {
            ShowPane(step);
            await Task.Delay(400);
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.RenderTargetBitmap();
            await bitmap.RenderAsync(root);
            var pixels = await bitmap.GetPixelsAsync();
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
            var scale = WindowSupport.Scale(this);
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied,
                                 (uint)bitmap.PixelWidth, (uint)bitmap.PixelHeight, 96 * scale, 96 * scale,
                                 System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.ToArray(pixels));
            await encoder.FlushAsync();
            var bytes = new byte[stream.Size];
            using (var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
            {
                await reader.LoadAsync((uint)stream.Size);
                reader.ReadBytes(bytes);
            }
            await File.WriteAllBytesAsync(path, bytes);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
