using System.Text.Json.Nodes;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;

namespace PyCalcuraStudio;

/// Network Lab (the counterpart of NetworkDesignerWindowController.swift): chooses data, draws a neural network from a
/// layer library, trains it with live progress and shows a detailed validation (STUDIO.md). Save writes
/// `<name>_net.py`, `_train.py`, `_validate.py` (and `_data.npz`) through `nn_generate`; Train runs the saved training
/// script.
public sealed class NetworkWindow : Window, IStudioToolWindow, INetworkPaneHost, INetworkCanvasHost
{
    private readonly IStudioHost host;
    /// The definition script (`<name>_net.py`), null until the first save.
    public string? Path { get; private set; }
    public NetworkDocument Network { get; }
    public NetworkCheck? Check { get; private set; }
    /// The last training report (`nn_report`).
    public JsonObject? Report { get; private set; }
    /// Files written by the last Save.
    public List<string> SavedFiles { get; private set; } = [];
    /// A Train started here is running (from Run until the report request).
    public bool TrainingRun { get; private set; }
    /// Names of the job events received (smoke test).
    public List<string> JobEvents { get; } = [];
    /// Directory for new files instead of the session's working directory (smoke test).
    public string? DirectoryOverride { get; set; }
    /// Suppresses dialogs (smoke tests).
    public bool Testing { get; set; }
    private int? activeJob;
    private string savedSnapshot = "";
    private readonly StudioObservation observation;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer checkTimer;
    private int checkGeneration;
    private bool pendingCheck = true;
    private string? pendingLoad;
    private bool libraryRequested;
    private bool closeConfirmed;
    private bool closed;
    private readonly List<(string Name, string Snapshot)> undoStack = [];
    private readonly List<(string Name, string Snapshot)> redoStack = [];
    private static int windowCount;

    private readonly Grid root = new();
    private readonly StepSidebar steps = new([
        new("data", "Data", StudioGlyphs.Table, "Inputs and targets"),
        new("architecture", "Architecture", StudioGlyphs.Network, "Layers"),
        new("training", "Training", StudioGlyphs.Sliders, "Optimizer"),
        new("progress", "Progress", StudioGlyphs.Chart, "Not trained"),
        new("validation", "Validation", StudioGlyphs.Seal, "No results"),
    ], "Network Lab");
    public NetworkArchitecturePane Architecture { get; } = new();
    public NetworkDataPane DataPane { get; }
    public NetworkTrainingPane TrainingPane { get; }
    public NetworkProgressPane ProgressPane { get; }
    public NetworkValidationPane ValidationPane { get; }
    private readonly Dictionary<string, FrameworkElement> panes = [];
    private readonly Grid container = new();
    private readonly Button checkButton;
    private readonly Button saveButton;
    private readonly Button trainButton;
    private readonly Button stopButton;
    private readonly Button validateButton;
    private readonly Button arrangeButton;
    private readonly TextBox nameField = StudioUI.Field("name", 140);
    private readonly ComboBox taskBox = new() { MinWidth = 140, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private bool settingTask;
    private readonly FontIcon statusIcon = new() { FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock statusLabel = StudioUI.Label("", 11.5);
    private readonly TextBlock sessionLabel = StudioUI.Label("", 11, foreground: StudioUI.Muted);

    public NetworkWindow(IStudioHost host, string? path, JsonObject? spec)
    {
        this.host = host;
        Path = path is null ? null : System.IO.Path.GetFullPath(path);
        var initial = (JsonObject?)spec?.DeepClone() ?? [];
        if (initial.Str("name") is null)
        {
            initial["name"] = Path is not null ? NameOf(Path) : UniqueName(Path is null ? host.StudioDirectory : System.IO.Path.GetDirectoryName(Path)!);
        }
        Network = new NetworkDocument(initial);
        if (spec is null && Path is not null)
        {
            try
            {
                pendingLoad = File.ReadAllText(Path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                pendingLoad = "";
            }
        }
        DataPane = new NetworkDataPane(this);
        TrainingPane = new NetworkTrainingPane(this);
        ProgressPane = new NetworkProgressPane(this);
        ValidationPane = new NetworkValidationPane(this);
        checkButton = StudioUI.Button("Check", StudioGlyphs.Check, RunCheck, tip: "Check the network and the data now");
        saveButton = StudioUI.Button("Save", StudioGlyphs.Save, () => _ = Save(), tip: "Write the definition, training and validation scripts (Ctrl+S)");
        trainButton = StudioUI.Button("Train", StudioGlyphs.Play, Train, prominent: true, tip: "Save and run the training script (Ctrl+R)");
        stopButton = StudioUI.Button("Stop", StudioGlyphs.Stop, StopTraining, tip: "Stop training (Ctrl+.)");
        validateButton = StudioUI.Button("Validate", StudioGlyphs.Seal, () => RequestReport([], true), tip: "Validate the trained network");
        arrangeButton = StudioUI.Button("Arrange", NetworkGlyphs.Arrange, Arrange, tip: "Arrange the layers automatically");
        WindowSupport.Prepare(this, "Network Lab", 1240, 800, 900, 560, cascade: windowCount++);
        checkTimer = DispatcherQueue.CreateTimer();
        checkTimer.IsRepeating = false;
        checkTimer.Tick += (_, _) => RunCheck();
        Build();
        savedSnapshot = Path is null ? "" : Network.Snapshot();
        observation = host.StudioObserve(HostChanged);
        AppWindow.Closing += WindowClosing;
        Closed += (_, _) => Cleanup();
        RefreshAll();
        ShowStep("architecture");
        if (pendingLoad is not null) SetStatus($"Loading {(Path is null ? "the network" : System.IO.Path.GetFileName(Path))}…");
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (closed) return;
            Architecture.Canvas.UpdateSize();
            Architecture.Canvas.Redraw();
            SessionReady();
        });
    }

    /// Spec name: routes `job_*` events whose `tag` equals it to this window.
    public string StudioTag => Network.Name;

    /// Whether this window edits the definition script at `path`.
    public bool Edits(string path) => Path is { } current && MainWindow.SamePath(current, path);

    public bool IsClosed => closed;

    /// "moons_net.py" → "moons".
    public static string NameOf(string path)
    {
        var stem = System.IO.Path.GetFileNameWithoutExtension(path);
        return stem.EndsWith("_net", StringComparison.Ordinal) ? stem[..^4] : stem;
    }

    /// "net1", "net2", … – the first name without a definition script in `directory`.
    public static string UniqueName(string directory)
    {
        var index = 1;
        while (File.Exists(System.IO.Path.Combine(directory, $"net{index}_net.py"))) index += 1;
        return $"net{index}";
    }

    private string Directory => DirectoryOverride ?? (Path is not null ? System.IO.Path.GetDirectoryName(Path) : null) ?? host.StudioDirectory;

    public IReadOnlyList<WorkspaceVariable> WorkspaceVariables => host.StudioVariables;

    public bool IsDirty => Network.Snapshot() != savedSnapshot;

    // MARK: Layout

    private void Build()
    {
        root.Background = Theme.Resource("StudioCanvasBrush");
        ToolTipService.SetToolTip(nameField, "Network name: a Python identifier, used as the file prefix");
        AutomationProperties.SetName(nameField, "Network name");
        nameField.LostFocus += (_, _) => NameChanged();
        nameField.KeyDown += (_, args) =>
        {
            if (args.Key != VirtualKey.Enter) return;
            NameChanged();
            args.Handled = true;
        };
        foreach (var title in new[] { "Regression", "Classification", "Sequence" }) taskBox.Items.Add(title);
        ToolTipService.SetToolTip(taskBox, "Task of the network");
        AutomationProperties.SetName(taskBox, "Task");
        taskBox.SelectionChanged += (_, _) =>
        {
            if (settingTask || taskBox.SelectedIndex < 0) return;
            _ = SetTask(NetworkDocument.Tasks[taskBox.SelectedIndex], confirm: !Testing);
        };
        var toolbar = new StudioToolbarRow([checkButton, saveButton, StudioToolbarRow.Separator(), trainButton, stopButton, validateButton,
                                            StudioToolbarRow.Separator(), arrangeButton],
                                           [StudioUI.Label("Name", 11.5, foreground: StudioUI.Muted), nameField,
                                            StudioUI.Label("Task", 11.5, foreground: StudioUI.Muted), taskBox]);
        statusIcon.FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        var statusBar = new StudioToolbarRow([statusIcon, statusLabel], [sessionLabel]) { Padding = new Thickness(12, 3, 12, 3), MinHeight = 28, Height = 28 };

        var archCard = new Border { Style = (Style)Application.Current.Resources["StudioCardStyle"], Child = Architecture, Padding = new Thickness(0) };
        var archInset = new Grid { Padding = new Thickness(12) };
        archInset.Children.Add(archCard);
        panes["data"] = DataPane;
        panes["architecture"] = archInset;
        panes["training"] = TrainingPane;
        panes["progress"] = ProgressPane;
        panes["validation"] = ValidationPane;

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
            Architecture.Canvas.Redraw();
        };

        var canvas = Architecture.Canvas;
        canvas.Host = this;
        Architecture.Scroll.ViewChanged += (_, args) =>
        {
            if (!args.IsIntermediate) canvas.UpdateSize();
        };
        Architecture.Library.OnInsert = InsertBelowSelection;
        Architecture.Inspector.OnRename = RenameNode;
        Architecture.Inspector.OnProp = SetProp;
        Architecture.Inspector.OnDeleteEdge = edge =>
        {
            canvas.Select([], edge);
            canvas.DeleteSelection();
        };
        ValidationPane.OnFigure = name => RequestReport([name], false);
        steps.OnSelect = (_, step) => ShowStep(step.Id);
        AddShortcuts();
    }

    private void AddShortcuts()
    {
        void Add(VirtualKey key, VirtualKeyModifiers modifiers, Action action, bool textAware = false, bool canvasOnly = false)
        {
            var accelerator = new KeyboardAccelerator { Key = key, Modifiers = modifiers };
            accelerator.Invoked += (_, args) =>
            {
                // Undo, redo and clipboard keys stay with text fields while they have the focus.
                if (textAware && TextHasFocus()) return;
                if (canvasOnly && !CanvasHasFocus()) return;
                args.Handled = true;
                action();
            };
            root.KeyboardAccelerators.Add(accelerator);
        }
        const VirtualKeyModifiers ctrl = VirtualKeyModifiers.Control;
        var canvas = Architecture.Canvas;
        Add(VirtualKey.S, ctrl, () => _ = Save());
        Add(VirtualKey.R, ctrl, Train);
        Add(VirtualKey.F5, VirtualKeyModifiers.None, Train);
        Add((VirtualKey)190, ctrl, StopTraining);
        Add(VirtualKey.F5, VirtualKeyModifiers.Shift, StopTraining);
        Add(VirtualKey.W, ctrl, Close);
        Add(VirtualKey.Z, ctrl, Undo, textAware: true);
        Add(VirtualKey.Y, ctrl, Redo, textAware: true);
        Add(VirtualKey.Z, ctrl | VirtualKeyModifiers.Shift, Redo, textAware: true);
        Add(VirtualKey.D, ctrl, () => canvas.DuplicateSelection(), textAware: true);
        Add(VirtualKey.C, ctrl, canvas.Copy, canvasOnly: true);
        Add(VirtualKey.X, ctrl, canvas.Cut, canvasOnly: true);
        Add(VirtualKey.V, ctrl, () => _ = canvas.PasteFragment(), canvasOnly: true);
        Add(VirtualKey.A, ctrl, canvas.SelectAll, canvasOnly: true);
        Add((VirtualKey)187, ctrl, Architecture.ZoomIn);
        Add(VirtualKey.Add, ctrl, Architecture.ZoomIn);
        Add((VirtualKey)189, ctrl, Architecture.ZoomOut);
        Add(VirtualKey.Subtract, ctrl, Architecture.ZoomOut);
        Add(VirtualKey.Number0, ctrl, Architecture.ZoomToFit);
        Add(VirtualKey.NumberPad0, ctrl, Architecture.ZoomToFit);
        root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }

    private DependencyObject? FocusedElement => root.XamlRoot is null ? null : FocusManager.GetFocusedElement(root.XamlRoot) as DependencyObject;

    private bool TextHasFocus()
    {
        for (var element = FocusedElement; element is not null; element = VisualTreeHelper.GetParent(element))
        {
            if (element is TextBox or RichEditBox or PasswordBox) return true;
        }
        return false;
    }

    private bool CanvasHasFocus() => ReferenceEquals(FocusedElement, Architecture.Canvas);

    /// Shows the pane of a step.
    public void ShowStep(string id)
    {
        if (!panes.TryGetValue(id, out var pane)) return;
        if (steps.SelectedStep?.Id != id) steps.Select(id);
        if (container.Children.Count != 1 || container.Children[0] != pane)
        {
            container.Children.Clear();
            container.Children.Add(pane);
        }
        if (id == "architecture")
        {
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (closed) return;
                Architecture.Canvas.UpdateSize();
                Architecture.Canvas.Redraw();
                Architecture.Canvas.Focus(FocusState.Programmatic);
            });
        }
        if (id == "data") DataPane.Update(WorkspaceVariables);
    }

    public string? SelectedStep => steps.SelectedStep?.Id;

    private void UpdateTitle()
    {
        Title = $"Network Lab — {Network.Name}{(IsDirty ? " •" : "")}";
        if (nameField.FocusState == FocusState.Unfocused && nameField.Text != Network.Name)
        {
            nameField.Text = Network.Name;
            nameField.Foreground = Theme.Text.Brush;
        }
        var index = Array.IndexOf(NetworkDocument.Tasks, Network.Task);
        if (taskBox.SelectedIndex != Math.Max(index, 0))
        {
            settingTask = true;
            taskBox.SelectedIndex = Math.Max(index, 0);
            settingTask = false;
        }
    }

    /// Status bar text; `error` shows it in red with a warning icon.
    public string StatusText => statusLabel.Text;

    private void SetStatus(string text, bool error = false)
    {
        statusLabel.Text = text;
        statusLabel.Foreground = error ? Theme.Danger.Brush : Theme.Text.Brush;
        statusIcon.Glyph = error ? StudioGlyphs.Warning : "";
        statusIcon.Foreground = error ? Theme.Danger.Brush : Theme.Accent.Brush;
        ToolTipService.SetToolTip(statusLabel, text);
    }

    /// Re-reads every pane from the document (load, undo, task change).
    private void RefreshAll()
    {
        if (closed) return;
        UpdateTitle();
        Architecture.Library.Catalog = Network.Catalog;
        Architecture.Canvas.PruneSelection();
        Architecture.Canvas.UpdateSize();
        Architecture.Canvas.Redraw();
        DataPane.Refresh();
        TrainingPane.Refresh();
        ProgressPane.RefreshLabels();
        RefreshInspector(rebuild: true);
        UpdateControls();
    }

    private void RefreshInspector(bool rebuild)
    {
        var canvas = Architecture.Canvas;
        var node = canvas.Selection.Count == 1 ? Network.Node(canvas.Selection.First()) : null;
        Architecture.Inspector.Show(node, canvas.SelectedEdge, Network, Check, rebuild);
    }

    public void UpdateControls()
    {
        if (closed) return;
        var state = host.StudioSession;
        var idle = state.Ready && !state.Busy && !state.Debugging;
        var ourJob = state.JobRunning && state.JobTag == StudioTag;
        checkButton.IsEnabled = idle;
        saveButton.IsEnabled = idle && !TrainingRun;
        trainButton.IsEnabled = CanTrain;
        stopButton.IsEnabled = ourJob || (TrainingRun && state.JobRunning);
        validateButton.IsEnabled = idle && WorkspaceVariables.Any(variable => variable.Name == $"{Network.Name}_net");
        nameField.IsEnabled = !TrainingRun;
        taskBox.IsEnabled = !TrainingRun;
        Architecture.Canvas.IsEditable = true;
        sessionLabel.Text = !state.Ready ? "Python starting…" : ourJob ? $"Training {Network.Name}…"
            : state.JobRunning ? $"Running {state.JobTitle ?? "a job"}…" : state.Busy ? "Python busy" : "Python ready";
        UpdateSteps();
    }

    /// Train is possible: the session is free and the last check found no problems.
    public bool CanTrain => !closed && host.StudioSession.CanRun && !TrainingRun && Check is { HasErrors: false };

    private void UpdateSteps()
    {
        var inputs = Network.Inputs;
        var targets = Network.Targets;
        if (Check is { } check)
        {
            steps.SetStatus(check.DiagnosticsFor("data").Count > 0 ? StepSidebar.Status.Error
                            : inputs.Count == 0 || targets.Count == 0 ? StepSidebar.Status.Warning : StepSidebar.Status.Ok, "data");
            var graphErrors = check.DiagnosticsFor("architecture").Count > 0 || check.Nodes.Values.Any(node => node.Error is not null);
            steps.SetStatus(graphErrors ? StepSidebar.Status.Error : StepSidebar.Status.Ok, "architecture");
            steps.SetStatus(check.DiagnosticsFor("training").Count == 0 ? StepSidebar.Status.Ok : StepSidebar.Status.Error, "training");
            steps.SetSubtitle($"{Network.Nodes.Count} layers · {NetworkNodeInfo.ParamsText(check.TotalParams)} params", "architecture");
        }
        else
        {
            steps.SetStatus(inputs.Count == 0 || targets.Count == 0 ? StepSidebar.Status.Warning : StepSidebar.Status.None, "data");
        }
        steps.SetSubtitle(inputs.Count == 0 ? "Inputs and targets" : $"{string.Join(", ", inputs)} → {string.Join(", ", targets)}", "data");
        var training = Network.Training;
        steps.SetSubtitle($"{training.Str("optimizer") ?? "adam"} · {training.Int("epochs") ?? 200} epochs", "training");
        steps.SetStatus(ProgressPane.Status switch
        {
            NetworkProgressPane.TrainingStatus.Running => StepSidebar.Status.Running,
            NetworkProgressPane.TrainingStatus.Finished or NetworkProgressPane.TrainingStatus.EarlyStopped => StepSidebar.Status.Ok,
            NetworkProgressPane.TrainingStatus.Stopped => StepSidebar.Status.Warning,
            NetworkProgressPane.TrainingStatus.Failed => StepSidebar.Status.Error,
            _ => StepSidebar.Status.None,
        }, "progress");
        steps.SetSubtitle(NetworkProgressPane.Text(ProgressPane.Status), "progress");
        steps.SetStatus(Report is null ? StepSidebar.Status.None : StepSidebar.Status.Ok, "validation");
        var metrics = Report.Obj("metrics");
        if ((metrics.Obj("test") ?? metrics.Obj("validation")) is { } values)
        {
            steps.SetSubtitle(Network.Task == "classification" ? "accuracy " + StudioFormatting.Percent(values["accuracy"])
                              : "R² " + StudioFormatting.Number(values["r2"], 3), "validation");
        }
        else
        {
            steps.SetSubtitle("No results", "validation");
        }
    }

    // MARK: Host and session

    private void HostChanged(StudioChange change)
    {
        if (closed) return;
        switch (change)
        {
            case StudioChange.Variables(var variables):
                DataPane.Update(variables);
                DataPane.UpdateSummary();
                UpdateControls();
                ScheduleCheck();
                break;
            case StudioChange.Session:
                UpdateControls();
                SessionReady();
                break;
        }
    }

    /// Runs requests that wait for a free session: parse of the opened script, the library, a pending check.
    private async void SessionReady()
    {
        if (closed) return;
        var state = host.StudioSession;
        if (!state.Ready || state.Busy) return;
        if (pendingLoad is { } source)
        {
            pendingLoad = null;
            Load(source);
            return;
        }
        if (!libraryRequested)
        {
            libraryRequested = true;
            var reply = await host.StudioRequest("nn_library");
            if (closed) return;
            if (reply.Ok && NetworkLayerCatalog.From(reply.Result) is { } catalog)
            {
                var wasClean = !IsDirty;
                Network.Catalog = catalog;
                Network.NormalizeProps();
                if (wasClean) savedSnapshot = Network.Snapshot();
                RefreshAll();
            }
            else if (!reply.Ok)
            {
                libraryRequested = false;
                SetStatus($"Layer library: {reply.Message}", true);
            }
        }
        if (pendingCheck) RunCheck();
    }

    private async void Load(string source)
    {
        var reply = await host.StudioRequest("nn_parse", MainWindow.Params(("source", source)));
        if (closed) return;
        if (reply.Ok)
        {
            if (reply.Result.Obj("spec") is { } spec)
            {
                Network.Replace(spec);
                savedSnapshot = Network.Snapshot();
                undoStack.Clear();
                redoStack.Clear();
                RefreshAll();
                Architecture.ZoomToFit();
                var warnings = reply.Result.Strings("warnings");
                SetStatus(warnings.Count == 0 ? $"Opened {(Path is null ? Network.Name : System.IO.Path.GetFileName(Path))}." : string.Join(" ", warnings),
                          warnings.Count > 0);
            }
            else
            {
                SetStatus("The script holds no network specification.", true);
            }
        }
        else
        {
            SetStatus($"Could not read the network: {reply.Message}", true);
        }
        pendingCheck = true;
        SessionReady();
    }

    // MARK: Editing (INetworkPaneHost, INetworkCanvasHost)

    public void Edit(string actionName, Action<NetworkDocument> body)
    {
        var before = Network.Snapshot();
        body(Network);
        Register(before, actionName);
    }

    private void Register(string before, string actionName)
    {
        if (before == Network.Snapshot()) return;
        undoStack.Add((actionName, before));
        if (undoStack.Count > 200) undoStack.RemoveAt(0);
        redoStack.Clear();
        DocumentChanged();
    }

    public bool CanUndo => undoStack.Count > 0;
    public bool CanRedo => redoStack.Count > 0;
    public string? UndoActionName => undoStack.Count > 0 ? undoStack[^1].Name : null;

    public void Undo()
    {
        if (undoStack.Count == 0)
        {
            WindowSupport.Beep();
            return;
        }
        var (name, snapshot) = undoStack[^1];
        undoStack.RemoveAt(undoStack.Count - 1);
        redoStack.Add((name, Network.Snapshot()));
        Network.Restore(snapshot);
        RefreshAll();
        ScheduleCheck();
    }

    public void Redo()
    {
        if (redoStack.Count == 0)
        {
            WindowSupport.Beep();
            return;
        }
        var (name, snapshot) = redoStack[^1];
        redoStack.RemoveAt(redoStack.Count - 1);
        undoStack.Add((name, Network.Snapshot()));
        Network.Restore(snapshot);
        RefreshAll();
        ScheduleCheck();
    }

    /// After an edit: redraw, refresh the inspector without rebuilding the form, check again.
    private void DocumentChanged()
    {
        UpdateTitle();
        Architecture.Canvas.UpdateSize();
        Architecture.Canvas.Redraw();
        RefreshInspector(rebuild: false);
        UpdateControls();
        ScheduleCheck();
    }

    public string CanvasSnapshot() => Network.Snapshot();

    public void CanvasDidChange(string actionName, string before) => Register(before, actionName);

    public void CanvasSelectionChanged() => RefreshInspector(rebuild: true);

    public string? CanvasInsert(string type, Point point)
    {
        var spec = Network.Catalog.Spec(type);
        var split = Architecture.Canvas.EdgeAt(point);
        string? id = null;
        Edit($"Add {spec?.Label ?? type}", network =>
        {
            var added = network.AddNode(type, point);
            id = added;
            // Dropped on a connection: insert the layer into it.
            if (split is { } edge && (spec?.HasInput ?? true) && (spec?.HasOutput ?? true))
            {
                network.RemoveEdge(edge);
                network.Edges.Add(new NetworkEdge(edge.From, added, 0));
                network.Edges.Add(new NetworkEdge(added, edge.To, edge.Port));
                network.RenumberPorts(edge.To);
            }
        });
        if (id is not null) Architecture.Canvas.Select([id]);
        return id;
    }

    /// Double click in the library: inserts below the selected layer and connects it in between.
    public void InsertBelowSelection(string type)
    {
        var canvas = Architecture.Canvas;
        var spec = Network.Catalog.Spec(type);
        if (canvas.Selection.Count != 1 || Network.Node(canvas.Selection.First()) is not { } anchor
            || Network.Catalog.Ports(anchor.Type).Outputs == 0 || !(spec?.HasInput ?? true))
        {
            var (visible, _) = Architecture.Viewport;
            var offset = Network.Nodes.Count % 6 * 20.0;
            var center = visible.Width > 0 ? new Point(visible.X + visible.Width / 2 + offset, visible.Y + visible.Height / 2 + offset)
                : new Point(400 + offset, 300 + offset);
            CanvasInsert(type, center);
            canvas.Focus(FocusState.Programmatic);
            return;
        }
        var gap = NetworkNode.NodeSize.Height + 46;
        var anchorId = anchor.Id;
        string? id = null;
        Edit($"Insert {spec?.Label ?? type}", network =>
        {
            var downstream = network.Lineage(anchorId).Where(other => other != anchorId && network.Reaches(anchorId, other)).ToHashSet();
            foreach (var node in network.Nodes.Where(node => downstream.Contains(node.Id))) node.Y += gap;
            var frame = anchor.Frame;
            var center = new Point(frame.X + frame.Width / 2, frame.Bottom + 46 + NetworkNode.NodeSize.Height / 2);
            var added = network.AddNode(type, center);
            id = added;
            var outgoing = network.Outgoing(anchorId);
            if (spec?.HasOutput ?? true)
            {
                foreach (var edge in outgoing)
                {
                    network.Edges.RemoveAll(item => item == edge);
                    network.Edges.Add(new NetworkEdge(added, edge.To, edge.Port));
                }
            }
            network.Connect(anchorId, added);
        });
        if (id is not null) canvas.Select([id]);
        canvas.Focus(FocusState.Programmatic);
    }

    public void CanvasOpen(string id)
    {
        ShowStep("architecture");
        Architecture.Canvas.Select([id]);
        Architecture.Inspector.FocusName();
    }

    public void CanvasMessage(string text, bool isError) => SetStatus(text, isError);

    public (Rect Visible, double Zoom) CanvasViewport => Architecture.Viewport;

    public void CanvasScrollTo(double x, double y) => Architecture.ScrollTo(x, y);

    private string? RenameNode(string id, string name)
    {
        if (Network.Node(id) is not { } node || name == node.Name) return null;
        if (!NetworkDocument.IsIdentifierName(name))
        {
            var problem = $"{(name.Length == 0 ? "An empty name" : $"“{name}”")} is not a valid Python name";
            SetStatus(problem, true);
            return problem;
        }
        if (Network.IsNameTaken(name, id))
        {
            var problem = $"Another layer is already named {name}";
            SetStatus(problem, true);
            return problem;
        }
        Edit("Rename Layer", network =>
        {
            if (network.Node(id) is { } target) target.Name = name;
        });
        return null;
    }

    private void SetProp(string id, string name, JsonNode? value)
    {
        var label = Network.Node(id) is { } node ? Network.Catalog.Spec(node.Type)?.Prop(name).Str("label") ?? name : name;
        Edit($"Change {label}", network =>
        {
            if (network.Node(id) is { } target) target.Props[name] = value?.DeepClone();
        });
    }

    // MARK: Toolbar actions

    public void Arrange()
    {
        Edit("Arrange", network => network.Arrange());
        Architecture.Canvas.UpdateSize();
        Architecture.ZoomToFit();
    }

    private void NameChanged()
    {
        var name = nameField.Text.Trim();
        if (name == Network.Name) return;
        if (!NetworkDocument.IsIdentifierName(name))
        {
            SetStatus("The network name must be a Python identifier (letters, digits, _).", true);
            nameField.Text = Network.Name;
            return;
        }
        Edit("Rename Network", network => network.Name = name);
        SetStatus($"Renamed to {name}; Save writes {name}_net.py.");
    }

    /// Changes the task. A default network is replaced by the default of the new task; switching to sequence suggests the
    /// recurrent default (asks first when the network was edited).
    public async Task SetTask(string task, bool confirm)
    {
        var old = Network.Task;
        if (task == old) return;
        var replaceSilently = Network.IsDefaultGraph(old);
        var hasSequenceInput = Network.Nodes.Any(node => node.Type == "SequenceInput");
        void Apply(bool replace)
        {
            Edit("Change Task", network =>
            {
                network.Task = task;
                if (replace) network.InstallDefaultGraph();
                else network.MatchHead(task);
                if (task == "sequence" && network.Data.Str("layout") == "table") network.SetValue("windows", "data.layout");
                if (task != "classification" && Json.AsString(network.Value("data.split.method")) == "stratified")
                {
                    network.SetValue((JsonNode?)null, "data.split.method");
                }
            });
            RefreshAll();
            if (replace) Architecture.ZoomToFit();
        }
        if (replaceSilently || task != "sequence" || hasSequenceInput || !confirm)
        {
            Apply(replaceSilently);
            return;
        }
        var dialog = new ContentDialog
        {
            Title = "Use a recurrent network for the sequence task?",
            Content = new TextBlock
            {
                Text = "Sequence tasks usually start from Sequence input → LSTM → Regression output. Replace the current network (you can "
                       + "undo this), or keep it and only change the task?",
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = "Replace Network", SecondaryButtonText = "Keep Network", DefaultButton = ContentDialogButton.Primary,
        };
        var result = await WindowSupport.ShowDialog(dialog, root);
        if (closed) return;
        Apply(result == ContentDialogResult.Primary);
    }

    // MARK: Check

    public void ScheduleCheck(double seconds = 0.4)
    {
        pendingCheck = true;
        checkTimer.Stop();
        checkTimer.Interval = TimeSpan.FromSeconds(seconds);
        checkTimer.Start();
    }

    public async void RunCheck()
    {
        checkTimer.Stop();
        if (closed) return;
        var state = host.StudioSession;
        if (!state.Ready || state.Busy)
        {
            pendingCheck = true;
            return;
        }
        pendingCheck = false;
        checkGeneration += 1;
        var generation = checkGeneration;
        var reply = await host.StudioRequest("nn_check", MainWindow.Params(("spec", Network.SpecJson), ("directory", Directory)));
        if (closed || generation != checkGeneration) return;
        if (reply.Ok)
        {
            Apply(new NetworkCheck(reply.Result));
            return;
        }
        var now = host.StudioSession;
        if (now.Busy || now.JobRunning) pendingCheck = true;
        else SetStatus($"Check failed: {reply.Message}", true);
    }

    /// Whether a check is scheduled or waiting for the session.
    public bool CheckPending => pendingCheck;

    private void Apply(NetworkCheck check)
    {
        Check = check;
        var canvas = Architecture.Canvas;
        var flagged = new Dictionary<string, string>();
        foreach (var item in check.Diagnostics)
        {
            if (item.Node is not { } node || check.Nodes.GetValueOrDefault(node)?.Error is not null || flagged.ContainsKey(node)) continue;
            flagged[node] = item.Message;
        }
        canvas.Flagged = flagged;
        canvas.Info = check.Nodes;
        RefreshInspector(rebuild: false);
        DataPane.UpdateSummary();
        TrainingPane.UpdateCost();
        UpdateControls();
        if (check.Diagnostics.Count == 0)
        {
            SetStatus($"Network checked: {Network.Nodes.Count} layers, {check.TotalParams} parameters.");
        }
        else
        {
            var first = check.Diagnostics[0];
            var name = first.Node is { } id ? Network.Node(id)?.Name : null;
            SetStatus((name is null ? "" : $"{name}: ") + first.Message
                      + (check.Diagnostics.Count > 1 ? $" (+{check.Diagnostics.Count - 1} more)" : ""), true);
        }
    }

    // MARK: Save, train, stop, report

    /// Writes all files through `nn_generate` and shows the definition script in an editor tab.
    public async Task<bool> Save()
    {
        var state = host.StudioSession;
        if (!state.Ready || state.Busy)
        {
            SetStatus("Python is busy; save again when it is ready.", true);
            return false;
        }
        SetStatus("Saving…");
        var snapshot = Network.Snapshot();
        var reply = await host.StudioRequest("nn_generate", MainWindow.Params(("spec", Network.SpecJson), ("directory", Directory)));
        if (closed) return false;
        if (!reply.Ok)
        {
            SetStatus($"Save failed: {reply.Message}", true);
            return false;
        }
        var files = reply.Result.Objects("files").ToList();
        SavedFiles = [.. files.Select(file => file.Str("path")).OfType<string>()];
        if (reply.Result.Str("data") is { } data) SavedFiles.Add(data);
        var definition = files.FirstOrDefault(file => file.Str("role") == "net")
                         ?? files.FirstOrDefault(file => file.Str("path")?.EndsWith("_net.py", StringComparison.Ordinal) == true);
        if (definition?.Str("path") is { } text)
        {
            Path = System.IO.Path.GetFullPath(text);
            host.StudioShowScript(Path, definition.Str("source"), false);
        }
        savedSnapshot = snapshot;
        UpdateTitle();
        var warnings = reply.Result.Strings("warnings");
        var names = string.Join(", ", SavedFiles.Select(System.IO.Path.GetFileName));
        host.StudioLog($"Saved {names}", false);
        SetStatus(warnings.Count == 0 ? $"Saved {names}." : string.Join(" ", warnings), warnings.Count > 0);
        return true;
    }

    /// Saves, then runs `<name>_train.py`; afterwards requests the report and shows the validation.
    public async void Train()
    {
        if (!CanTrain)
        {
            if (Check is { HasErrors: true })
            {
                SetStatus("Fix the problems the check reported before training.", true);
            }
            else if (Check is null)
            {
                RunCheck();
                SetStatus("Checking the network first; press Train again when the check is done.", true);
            }
            else
            {
                SetStatus("Python is busy; train again when it is ready.", true);
            }
            WindowSupport.Beep();
            return;
        }
        TrainingRun = true;
        UpdateControls();
        var ok = await Save();
        if (closed) return;
        var name = $"{Network.Name}_train.py";
        var script = SavedFiles.FirstOrDefault(file => System.IO.Path.GetFileName(file) == name)
                     ?? (Path is not null ? System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, name) : null);
        if (!ok || script is null)
        {
            TrainingRun = false;
            UpdateControls();
            return;
        }
        Report = null;
        ValidationPane.Show(null);
        ProgressPane.Reset(Network.Training.Int("epochs") ?? 0);
        ShowStep("progress");
        if (!host.StudioRunScript(script, TrainingReturned))
        {
            TrainingRun = false;
            SetStatus($"Could not start {name}.", true);
        }
        else
        {
            SetStatus($"Training {Network.Name}…");
        }
        UpdateControls();
    }

    private void TrainingReturned(Reply reply)
    {
        if (closed) return;
        TrainingRun = false;
        activeJob = null;
        if (reply.Error is not null)
        {
            if (ProgressPane.Status is NetworkProgressPane.TrainingStatus.Running or NetworkProgressPane.TrainingStatus.Idle) ProgressPane.Failed(reply.Message);
            SetStatus($"Training failed: {reply.Message}", true);
            UpdateControls();
            return;
        }
        UpdateControls();
        RequestReport([], true);
    }

    public void StopTraining()
    {
        if (!host.StudioSession.JobRunning)
        {
            WindowSupport.Beep();
            return;
        }
        SetStatus("Stopping…");
        _ = host.StudioStop();
    }

    /// `nn_report` for `<name>_net`; with `figures` it also creates PyCalcura Studio figures.
    public async void RequestReport(List<string> figures, bool select)
    {
        var net = $"{Network.Name}_net";
        var reply = await host.StudioRequest("nn_report", MainWindow.Params(("net", net), ("figures", figures)));
        if (closed) return;
        if (!reply.Ok)
        {
            SetStatus($"Validation failed: {reply.Message}", true);
            return;
        }
        Report = reply.Result;
        ValidationPane.Show(Report);
        if (Report.Obj("history") is { } history) ProgressPane.Load(history);
        if (select) ShowStep("validation");
        if (figures.Count > 0)
        {
            SetStatus($"Created figure {string.Join(", ", figures)}.");
            host.StudioRefresh();
        }
        UpdateControls();
    }

    // MARK: Job events

    public void StudioJobEvent(string name, JsonObject frame)
    {
        if (closed) return;
        var job = frame.Int("job");
        switch (name)
        {
            case "job_started":
                if (frame.Str("kind") != "training") return;
                activeJob = job;
                JobEvents.Add(name);
                ProgressPane.JobStarted(frame);
                if (TrainingRun && SelectedStep != "progress") ShowStep("progress");
                break;
            case "job_progress":
                if (activeJob is null || (job is not null && job != activeJob)) return;
                if (JobEvents.Count == 0 || JobEvents[^1] != name) JobEvents.Add(name);
                ProgressPane.JobProgress(frame);
                break;
            case "job_finished":
                if (activeJob is null || (job is not null && job != activeJob)) return;
                JobEvents.Add(name);
                ProgressPane.JobFinished(frame);
                if (!TrainingRun) activeJob = null;
                if (ProgressPane.Status == NetworkProgressPane.TrainingStatus.Failed && frame.Obj("summary").Str("message") is { } message)
                {
                    SetStatus(message, true);
                }
                break;
            default:
                return;
        }
        UpdateControls();
    }

    // MARK: Window

    private async void WindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closeConfirmed || !IsDirty || Testing) return;
        args.Cancel = true;
        var dialog = new ContentDialog
        {
            Title = $"Save the network {Network.Name} before closing?", Content = "Your changes are lost if you close without saving.",
            PrimaryButtonText = "Save", SecondaryButtonText = "Don’t Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
        };
        switch (await WindowSupport.ShowDialog(dialog, root))
        {
            case ContentDialogResult.Primary:
                if (await Save()) CloseNow();
                break;
            case ContentDialogResult.Secondary:
                savedSnapshot = Network.Snapshot();
                CloseNow();
                break;
        }
    }

    /// Asks before discarding unsaved changes (used when quitting).
    public async Task<bool> ConfirmDiscard()
    {
        if (!IsDirty || Testing) return true;
        Activate();
        var dialog = new ContentDialog
        {
            Title = $"Discard changes to {Network.Name}?", Content = "The Network Lab network has unsaved changes.",
            PrimaryButtonText = "Discard Changes", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Close,
        };
        var discard = await WindowSupport.ShowDialog(dialog, root) == ContentDialogResult.Primary;
        if (discard) savedSnapshot = Network.Snapshot();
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

    // MARK: - Test hooks (StudioSmokeTest.Network)

    /// Sets the task (without asking) and the input and target variables.
    public async Task TestSetData(List<string> inputs, List<string> targets, string task)
    {
        await SetTask(task, confirm: false);
        Edit("Change Data", network =>
        {
            network.SetValue(inputs, "data.inputs");
            network.SetValue(targets, "data.targets");
        });
        RefreshAll();
    }

    /// Drops a layer from the library at `point` through the canvas drop path.
    public string? TestDropLayer(string type, Point point) => Architecture.Canvas.AcceptDrop(type, point);

    public void TestClearGraph()
    {
        Architecture.Canvas.SelectAll();
        Architecture.Canvas.DeleteSelection();
    }

    public void TestSetProp(string id, string name, JsonNode? value) => SetProp(id, name, value);

    public void TestSetTraining(Dictionary<string, object?> values)
    {
        Edit("Change Training Options", network =>
        {
            foreach (var (path, value) in values) network.SetValue(value, $"training.{path}");
        });
        TrainingPane.Refresh();
    }

    /// Selects a step (for screenshots).
    public void TestShowStep(string id) => ShowStep(id);

    /// Renders the window content with the pane of `step` (in the current app theme) to a PNG file.
    public async Task<bool> TestRender(string step, string path)
    {
        try
        {
            ShowStep(step);
            await Task.Delay(500);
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
