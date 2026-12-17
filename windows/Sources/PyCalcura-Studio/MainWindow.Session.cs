using System.Text.Json.Nodes;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace PyCalcuraStudio;

/// Python session: worker lifecycle, console, history, snapshots, variables and figures.
public sealed partial class MainWindow
{
    private WorkerClient MakeWorker()
    {
        var generation = workerGeneration;
        return new WorkerClient(
            DispatcherQueue, ActiveDirectory,
            onOutput: (output, isError) => { if (workerGeneration == generation) AppendOutput(output, isError); },
            onState: state => { if (workerGeneration == generation) WorkerChanged(state); },
            onDebugPause: location => { if (workerGeneration == generation) DebugPaused(location); },
            onModelOpen: request => { if (workerGeneration == generation) ModelOpenRequested(request); },
            onAppEvent: (name, message) => { if (workerGeneration == generation) AppEvent(name, message); },
            onStudioEvent: (name, message) => { if (workerGeneration == generation) StudioEvent(name, message); });
    }

    private void WorkerChanged(WorkerState state)
    {
        switch (state.Kind)
        {
            case WorkerStateKind.Starting:
                WorkerReady = false;
                workerStarting = true;
                SetStatus("Starting Python…");
                break;
            case WorkerStateKind.Ready:
                WorkerReady = true;
                workerStarting = false;
                SetStatus("Python ready");
                if (smoke && !smokeStarted && smokeTool is not null) StartToolSmoke();
                else if (smoke && !smokeStarted && smokeModel is not null) StartModelSmoke(smokeModel);
                else if (smoke && !smokeStarted) StartSmoke();
                else _ = RefreshAfterStart();
                break;
            case WorkerStateKind.Stopped:
                WorkerReady = false;
                workerStarting = false;
                Busy = false;
                ClearDebugging();
                continuation = "";
                PromptLabel.Text = ">>>";
                SetStatus($"Python stopped · {state.Message}");
                AppendOutput($"Python stopped: {state.Message}\n", true);
                ClearSessionViews();
                if (smokeExpectingCrash)
                {
                    smokeExpectingCrash = false;
                    smokeRestarting = true;
                    RestartSession();
                }
                else if (smoke) FinishSmoke(state.Message);
                break;
        }
        UpdateControls();
    }

    private async Task RefreshAfterStart()
    {
        var reply = await Request("snapshot");
        if (reply.Ok) Apply(reply.Result);
        if (smoke) VerifySmokeRestart(reply);
    }

    private async void RestartWorker()
    {
        if (Busy && !await Confirm("Restart Python?", "This stops the running script and clears the current workspace.", "Restart"))
        {
            return;
        }
        RestartSession();
    }

    private void RestartSession()
    {
        workerGeneration += 1;
        worker.Shutdown();
        ClearSessionViews();
        continuation = "";
        PromptLabel.Text = ">>>";
        Busy = false;
        ClearDebugging();
        WorkerReady = false;
        workerStarting = true;
        worker = MakeWorker();
        worker.Start();
        UpdateControls();
    }

    /// Runs a request that occupies the session (scripts, console, cd, paths, save, load).
    public async Task<Reply> RunRequest(string method, JsonObject parameters)
    {
        if (!WorkerReady || Busy) return new Reply(null, new WorkerError("Python is busy."));
        Busy = true;
        UpdateControls();
        SetStatus("Python running…");
        var reply = await Request(method, parameters);
        Busy = false;
        if (method == "debug_start") ClearDebugging();
        UpdateControls();
        if (WorkerReady) SetStatus("Python ready");
        if (reply.Ok)
        {
            var snapshot = reply.Result;
            if (method == "console" && !consoleSucceeded && snapshot.Bool("incomplete") != true) consoleSucceeded = true;
            Apply(snapshot);
            if (snapshot.Bool("stopped") == true) AppendOutput("Debugger stopped.\n");
            var skipped = snapshot.Strings("skipped");
            if (skipped.Count > 0) AppendOutput($"Variables saved. Skipped: {string.Join(", ", skipped)}\n", true);
        }
        else if (WorkerReady)
        {
            AppendOutput(reply.Message + "\n", true);
            var outcome = await Request("snapshot");
            if (outcome.Ok) Apply(outcome.Result);
        }
        return reply;
    }

    private async void RefreshSnapshot()
    {
        var reply = await Request("snapshot");
        if (reply.Ok) Apply(reply.Result);
    }

    // MARK: Console

    public void AppendOutput(string text, bool isError = false) => console.Append(text, isError);

    private void ClearConsole()
    {
        console.Clear();
    }

    private void ClearConsole_Click(object sender, RoutedEventArgs e) => ClearConsole();

    private void SendInput_Click(object sender, RoutedEventArgs e) => _ = SendConsole(Input.Text);

    public async Task SendConsole(string source)
    {
        if (!ConsoleReady || (source.Length == 0 && continuation.Length == 0)) return;
        AppendOutput($"{PromptLabel.Text} {source}\n");
        Input.Text = "";
        historyCursor = null;
        savedInput = "";
        continuation += continuation.Length == 0 ? source : "\n" + source;
        Reply reply;
        if (DebugState != DebugStateKind.Paused && !AppRunning)
        {
            reply = await RunRequest("console", Params(("source", source)));
        }
        else
        {
            // The script's own request is still open, so this one bypasses `Busy`.
            debugConsoleBusy = true;
            UpdateControls();
            reply = await Request("console", Params(("source", source)));
            debugConsoleBusy = false;
            if (reply.Ok) Apply(reply.Result);
            else if (WorkerReady)
            {
                AppendOutput(reply.Message + "\n", true);
                RefreshSnapshot();
            }
            UpdateControls();
        }
        // A pasted complete history entry is passed as one console request.
        if (reply.Ok && reply.Result.Bool("incomplete") == true)
        {
            PromptLabel.Text = "...";
        }
        else
        {
            PromptLabel.Text = ">>>";
            RecordHistory(continuation);
            continuation = "";
        }
    }

    private void Input_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter:
                _ = SendConsole(Input.Text);
                e.Handled = true;
                break;
            case VirtualKey.Up when history.Count > 0:
                if (historyCursor is null) savedInput = Input.Text;
                historyCursor = Math.Min((historyCursor ?? -1) + 1, history.Count - 1);
                SetInput(history[historyCursor.Value]);
                e.Handled = true;
                break;
            case VirtualKey.Down when historyCursor is { } cursor:
                if (cursor == 0)
                {
                    historyCursor = null;
                    SetInput(savedInput);
                }
                else
                {
                    historyCursor = cursor - 1;
                    SetInput(history[cursor - 1]);
                }
                e.Handled = true;
                break;
        }
    }

    private void SetInput(string text)
    {
        Input.Text = text;
        Input.SelectionStart = text.Length;
    }

    // MARK: History

    private void RecordHistory(string command)
    {
        if (command.Trim().Length == 0) return;
        history.Insert(0, command);
        if (history.Count > 300) history.RemoveRange(300, history.Count - 300);
        ReloadHistory();
        if (!smoke)
        {
            Settings.Shared.CommandHistory = [.. history];
            Settings.Shared.Save();
        }
    }

    private void ReloadHistory()
    {
        HistoryList.Items.Clear();
        foreach (var command in history)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
            row.Children.Add(new TextBlock
            {
                Text = "›", FontWeight = Microsoft.UI.Text.FontWeights.Bold, Foreground = Theme.Resource("StudioAccentBrush"),
                FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
            });
            row.Children.Add(new TextBlock
            {
                Text = command.Replace("\n", " ↵ "), FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            ToolTipService.SetToolTip(row, command);
            HistoryList.Items.Add(row);
        }
    }

    private void HistoryList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) =>
        _ = ReplayHistoryEntry(HistoryList.SelectedIndex);

    private void HistoryList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        _ = ReplayHistoryEntry(HistoryList.SelectedIndex);
        e.Handled = true;
    }

    private async Task ReplayHistoryEntry(int row)
    {
        if (row < 0 || row >= history.Count) return;
        if (continuation.Length > 0)
        {
            AppendOutput("Finish the pending console command before replaying history.\n", true);
            return;
        }
        await SendConsole(history[row]);
    }

    // MARK: Snapshots

    private void Apply(JsonObject snapshot)
    {
        if (snapshot.Str("cwd") is { } cwd && !SamePath(cwd, ActiveDirectory))
        {
            ActiveDirectory = cwd;
            UpdateDirectoryLabel();
            ReloadBrowser();
        }
        if (snapshot.Arr("paths") is not null) paths = snapshot.Strings("paths");
        if (snapshot.Arr("variables") is not null)
        {
            var values = snapshot.Objects("variables").Select(WorkspaceVariable.From).OfType<WorkspaceVariable>().ToList();
            if (values.Count != variables.Count || values.Zip(variables).Any(pair => !pair.First.Matches(pair.Second)))
            {
                variables = values;
                ReloadWorkspace();
            }
            VariableCount.Text = variables.Count == 0 ? "" : variables.Count.ToString();
            foreach (var (name, window) in detailWindows.ToList())
            {
                if (values.FirstOrDefault(value => value.Name == name) is { } value) window.Refresh(value);
                else window.Close();
            }
        }
        if (snapshot.Arr("figures") is not null)
        {
            var entries = snapshot.Objects("figures").ToList();
            var surviving = entries.Select(entry => entry.Int("id")).OfType<int>().ToHashSet();
            foreach (var (id, window) in figures.ToList())
            {
                if (surviving.Contains(id)) continue;
                figures.Remove(id);
                window.CloseWithoutRequest();
            }
            foreach (var entry in entries)
            {
                if (entry.Int("id") is not { } id || entry.Int("revision") is not { } revision
                    || pendingFigureCloses.Contains(id)) continue;
                var window = figures.TryGetValue(id, out var existing) ? existing : AddFigure(id);
                window.SetRevision(revision);
            }
        }
        StudioVariablesChanged();
    }

    public static bool SamePath(string first, string second) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(first)),
                      Path.TrimEndingDirectorySeparator(Path.GetFullPath(second)), StringComparison.OrdinalIgnoreCase);

    private void ClearSessionViews()
    {
        variables = [];
        paths = [];
        ReloadWorkspace();
        VariableCount.Text = "";
        foreach (var window in detailWindows.Values.ToList()) window.Close();
        detailWindows.Clear();
        var open = figures.Values.ToList();
        figures.Clear();
        pendingFigureCloses.Clear();
        foreach (var window in open) window.CloseWithoutRequest();
        StudioVariablesChanged();
    }

    // MARK: Figures

    private PlotWindow AddFigure(int id)
    {
        var window = new PlotWindow(id, Request,
            onClose: async () =>
            {
                figures.Remove(id);
                pendingFigureCloses.Add(id);
                var reply = await Request("close_figure", Params(("figure", id)));
                pendingFigureCloses.Remove(id);
                if (reply.Ok) Apply(reply.Result);
                else if (WorkerReady) AppendOutput(reply.Message + "\n", true);
            },
            onFirstDraw: title =>
            {
                if (!smoke) return;
                smokePlots[id] = title;
                CheckSmokeProgress();
            },
            onCommand: command => _ = SendConsole(command));
        figures[id] = window;
        window.Activate();
        return window;
    }

    // MARK: Variables

    private void ReloadWorkspace()
    {
        Workspace.Items.Clear();
        foreach (var variable in variables) Workspace.Items.Add(VariableCell(variable));
    }

    /// Variable row: name and type badge, then size and a value preview.
    private static FrameworkElement VariableCell(WorkspaceVariable variable)
    {
        var mono = new FontFamily("Cascadia Mono, Consolas");
        var top = new Grid { ColumnSpacing = 6 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(new TextBlock
        {
            Text = variable.Name, FontFamily = mono, FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var tint = Theme.TypeTint(variable.Type);
        var badge = new Border
        {
            CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1, 6, 1),
            Background = new SolidColorBrush(Theme.Rgb(Theme.Dark ? tint.Dark : tint.Light, 36)),
            Child = new TextBlock
            {
                Text = variable.Type.Length == 0 ? "?" : variable.Type, FontSize = 11,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = tint.Brush,
            },
        };
        Grid.SetColumn(badge, 1);
        top.Children.Add(badge);
        var preview = variable.Preview.Replace("\n", " ");
        var detail = new TextBlock
        {
            Text = variable.SizeLabel + (preview.Length == 0 ? "" : "  ·  " + preview), FontFamily = mono, FontSize = 11,
            Foreground = Theme.Resource("StudioMutedBrush"), TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var cell = new StackPanel { Spacing = 2, Padding = new Thickness(0, 4, 0, 4) };
        cell.Children.Add(top);
        cell.Children.Add(detail);
        ToolTipService.SetToolTip(cell, $"{variable.Name} · {variable.Type} · {variable.SizeLabel}\n{variable.Preview}");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(cell, $"{variable.Name}, {variable.Type}, {variable.SizeLabel}");
        return cell;
    }

    private void Workspace_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => OpenWorkspaceSelection();

    private void Workspace_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        OpenWorkspaceSelection();
        e.Handled = true;
    }

    private void OpenWorkspaceSelection()
    {
        var row = Workspace.SelectedIndex;
        if (row >= 0 && row < variables.Count) OpenWorkspace(variables[row]);
    }

    private void OpenWorkspace(WorkspaceVariable variable)
    {
        if (detailWindows.TryGetValue(variable.Name, out var existing))
        {
            existing.Activate();
            return;
        }
        var window = new VariableWindow(variable, Request, onSnapshot: Apply,
            onClose: () => detailWindows.Remove(variable.Name),
            onFirstViewport: () =>
            {
                if (!smoke) return;
                smokeWorkspaceVisible = true;
                CheckSmokeProgress();
            });
        detailWindows[variable.Name] = window;
        window.Activate();
    }

    // MARK: Search paths and workspace files

    private void EditSearchPaths_Click(object sender, RoutedEventArgs e) => EditSearchPaths();

    private async void EditSearchPaths()
    {
        if (!WorkerReady || Busy) return;
        var text = await Prompt("Search Paths",
            "Enter one directory per line, from highest to lowest priority. Built-in functions and the active folder "
            + "take priority. Subfolders can be added explicitly.", string.Join("\r\n", paths), "Apply", multiline: true);
        if (text is null) return;
        var directories = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        await RunRequest("paths", Params(("paths", directories)));
    }

    private static readonly FileDialogs.Filter WorkspaceFilter = new("Workspace files", "pkworkspace", "mplworkspace");

    private async void SaveWorkspace()
    {
        if (!WorkerReady || Busy) return;
        var path = FileDialogs.SaveFile(Handle, ActiveDirectory, "Workspace.pkworkspace",
                                        [new FileDialogs.Filter("Workspace files", "pkworkspace")]);
        if (path is null) return;
        var reply = await RunRequest("save", Params(("path", path)));
        if (reply.Ok) ReloadBrowser();
    }

    private async void LoadWorkspace()
    {
        if (!WorkerReady || Busy) return;
        var path = FileDialogs.OpenFile(Handle, ActiveDirectory, [WorkspaceFilter]);
        if (path is not null) await RunRequest("load", Params(("path", path)));
    }

    private void ClearWorkspace()
    {
        if (continuation.Length == 0) _ = SendConsole("clear()");
    }

    // MARK: Help and licenses

    private void ShowHelp()
    {
        if (helpWindow is not null)
        {
            helpWindow.Activate();
            return;
        }
        helpWindow = new HelpWindow(Request, () => helpWindow = null);
        helpWindow.Activate();
        helpWindow.Search();
    }

    private void ShowHelp_Click(object sender, RoutedEventArgs e) => ShowHelp();

    private void ShowLicenses()
    {
        if (licensesWindow is not null)
        {
            licensesWindow.Activate();
            return;
        }
        licensesWindow = new LicensesWindow(() => licensesWindow = null);
        licensesWindow.Activate();
    }

    private async void ShowAbout()
    {
        var version = AppInfo.DisplayVersion;
        var panel = new StackPanel { Spacing = 10, MaxWidth = 460 };
        panel.Children.Add(new TextBlock { Text = $"Version {version}", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        panel.Children.Add(new TextBlock
        {
            Text = "Copyright (c) 2026, Julian Hackh and the PyCalcura Studio contributors.", TextWrapping = TextWrapping.Wrap,
        });
        foreach (var paragraph in LegalNotices.Paragraphs())
        {
            panel.Children.Add(new TextBlock
            {
                Text = paragraph, TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Theme.Resource("StudioMutedBrush"),
            });
        }
        var dialog = new ContentDialog
        {
            Title = "PyCalcura Studio", Content = new ScrollViewer { Content = panel, MaxHeight = 420 },
            PrimaryButtonText = "Third-Party Licenses…", CloseButtonText = "OK",
        };
        if (await ShowDialog(dialog) == ContentDialogResult.Primary) ShowLicenses();
    }

    // MARK: Studio events (job_started, job_progress, job_finished, studio_open)

    private void StudioEvent(string name, JsonObject message)
    {
        var handled = false;
        HandleStudioEvent(name, message, ref handled);
        if (handled || name != "studio_open") return;
        var tool = message.Str("tool") == "network" ? "Network Lab" : "Optimizer Studio";
        AppendOutput($"{tool} is not available in the Windows version yet. The generated scripts run in the console.\n", true);
    }
}
