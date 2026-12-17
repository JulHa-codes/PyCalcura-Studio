using System.Text.Json.Nodes;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace PyCalcuraStudio;

/// The main window: navigator (files, history) · editor tabs and console · variables inspector, with the menu,
/// toolbar and status bar. The counterpart of IDEWindowController on macOS; the window is split into partial
/// classes for the session, files, debugger, menu and smoke test.
public sealed partial class MainWindow : Window
{
    public enum DebugStateKind { Idle, Running, Paused }

    private readonly bool smoke;
    private readonly string? smokeScript;
    /// `--smoke-model PATH`: the model to run the block diagram smoke test with.
    private readonly string? smokeModel;
    /// `--smoke-tool NAME [--smoke-file PATH]`: a smoke test of a studio tool (see MainWindow.Hooks.cs).
    private readonly string? smokeTool;
    private readonly string? smokeToolFile;
    public string ActiveDirectory { get; private set; }
    private List<string> paths = [];
    private int workerGeneration;
    private WorkerClient worker;
    public bool WorkerReady { get; private set; }
    private bool workerStarting = true;
    public bool Busy { get; private set; }
    public DebugStateKind DebugState { get; private set; } = DebugStateKind.Idle;
    /// A console command is running in the paused frame.
    private bool debugConsoleBusy;
    private DebugLocation? debugLocation;
    private EditorTab? debugEntry;
    private EditorTab? debugEditor;
    /// A tkinter app window runs in the session (`app_running` … `app_closed`).
    public bool AppRunning { get; private set; }
    private string appTitle = "";

    private readonly List<EditorTab> tabs = [];
    private int nextTab = 1;
    private readonly ConsoleView console = new();
    private string continuation = "";
    private int? historyCursor;
    private string savedInput = "";
    private List<WorkspaceVariable> variables = [];
    private readonly List<string> history;
    private readonly Dictionary<string, VariableWindow> detailWindows = [];
    private readonly Dictionary<int, PlotWindow> figures = [];
    private readonly HashSet<int> pendingFigureCloses = [];
    private HelpWindow? helpWindow;
    private LicensesWindow? licensesWindow;
    private ImportWindow? importWindow;
    private bool consoleSucceeded;
    private bool closing;

    public nint Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    /// Whether this window is the active one; editors are only focused then, because focusing the native editor window activates this one.
    private bool mainWindowActive = true;

    public MainWindow(string directory, bool smoke, string? smokeScript, string? smokeModel = null,
                      string? smokeTool = null, string? smokeToolFile = null)
    {
        this.smoke = smoke;
        this.smokeScript = smokeScript;
        this.smokeModel = smokeModel;
        this.smokeTool = smokeTool;
        this.smokeToolFile = smokeToolFile;
        ActiveDirectory = directory;
        history = smoke ? [] : [.. Settings.Shared.CommandHistory];
        InitializeComponent();
        Activated += (_, args) => mainWindowActive = args.WindowActivationState != WindowActivationState.Deactivated;
        Title = "PyCalcura Studio";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        Theme.Dark = Root.ActualTheme == ElementTheme.Dark;
        Root.ActualThemeChanged += (_, _) => ThemeChanged();
        worker = MakeWorker();
        ConsoleHost.Children.Add(console.Control);
        BuildMenu();
        InitGui();
        InitStudio();
        PlaceWindow();
        AppWindow.Closing += WindowClosing;
        NavigatorSplitter.Moved += SaveLayout;
        InspectorSplitter.Moved += SaveLayout;
        UpdateDirectoryLabel();
        ReloadBrowser();
        ReloadHistory();
        NewFile();
        UpdateControls();
    }

    public void Start()
    {
        worker.Start();
        if (smoke)
        {
            _ = Task.Delay(TimeSpan.FromSeconds(smokeTool is not null ? 300 : smokeModel is null ? 60 : 120)).ContinueWith(
                _ => DispatcherQueue.TryEnqueue(() => FinishSmoke($"Timed out ({smokeStep})")));
        }
    }

    public void Stop() => worker.Shutdown();

    // MARK: Window placement and layout

    private void PlaceWindow()
    {
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        presenter?.SetBorderAndTitleBar(true, true);
        if (presenter is not null)
        {
            presenter.PreferredMinimumWidth = 830;
            presenter.PreferredMinimumHeight = 500;
        }
        var saved = smoke ? null : Settings.Shared.MainWindow;
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        if (saved is { Width: > 400, Height: > 300 }
            && saved.X + 100 < area.X + area.Width && saved.Y + 50 < area.Y + area.Height
            && saved.X + saved.Width > area.X + 100 && saved.Y > area.Y - 20)
        {
            AppWindow.MoveAndResize(new RectInt32(saved.X, saved.Y, saved.Width, saved.Height));
            if (saved.Maximized) presenter?.Maximize();
        }
        else
        {
            var scale = DpiScale();
            var width = Math.Min((int)(1300 * scale), area.Width);
            var height = Math.Min((int)(825 * scale), area.Height);
            AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2,
                                                  width, height));
        }
    }

    private double DpiScale() => GetDpiForWindow(Handle) / 96.0;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);

    private void SaveLayout()
    {
        if (smoke) return;
        var presenter = AppWindow.Presenter as OverlappedPresenter;
        var maximized = presenter?.State == OverlappedPresenterState.Maximized;
        var placement = Settings.Shared.MainWindow ?? new Settings.WindowPlacement();
        if (!maximized && presenter?.State != OverlappedPresenterState.Minimized)
        {
            placement.X = AppWindow.Position.X;
            placement.Y = AppWindow.Position.Y;
            placement.Width = AppWindow.Size.Width;
            placement.Height = AppWindow.Size.Height;
        }
        placement.Maximized = maximized;
        Settings.Shared.MainWindow = placement;
        Settings.Shared.Save();
    }

    private double navigatorWidth = 220;
    private double inspectorWidth = 290;

    private void ToggleNavigator()
    {
        var visible = NavigatorCard.Visibility == Visibility.Visible;
        if (visible) navigatorWidth = NavigatorColumn.ActualWidth;
        NavigatorCard.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        NavigatorSplitter.Visibility = NavigatorCard.Visibility;
        NavigatorColumn.Width = new GridLength(visible ? 0 : Math.Max(170, navigatorWidth));
        NavigatorSplitColumn.Width = new GridLength(visible ? 0 : 6);
        NavigatorButton.IsChecked = !visible;
    }

    private void ToggleInspector()
    {
        var visible = InspectorCard.Visibility == Visibility.Visible;
        if (visible) inspectorWidth = InspectorColumn.ActualWidth;
        InspectorCard.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        InspectorSplitter.Visibility = InspectorCard.Visibility;
        InspectorColumn.Width = new GridLength(visible ? 0 : Math.Max(220, inspectorWidth));
        InspectorSplitColumn.Width = new GridLength(visible ? 0 : 6);
        InspectorButton.IsChecked = !visible;
    }

    private void SelectNavigatorPage(int index)
    {
        if (NavigatorCard.Visibility != Visibility.Visible) ToggleNavigator();
        NavigatorSwitch.SelectedItem = index == 0 ? FilesTab : HistoryTab;
    }

    private void NavigatorSwitch_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        var files = sender.SelectedItem == FilesTab;
        FilesPage.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = files ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ToggleNavigator_Click(object sender, RoutedEventArgs e) => ToggleNavigator();
    private void ToggleInspector_Click(object sender, RoutedEventArgs e) => ToggleInspector();

    private void ThemeChanged()
    {
        Theme.Dark = Root.ActualTheme == ElementTheme.Dark;
        foreach (var tab in tabs) tab.ApplyColors();
        console.ApplyColors();
        UpdateStatusDot();
        ReloadWorkspace();
    }

    // MARK: Closing

    private bool discardConfirmed;

    private async void WindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (closing) return;
        args.Cancel = true;
        if (!await ConfirmDiscardAll()) return;
        CloseApplication();
    }

    public async Task<bool> ConfirmDiscardAll()
    {
        if (discardConfirmed || smoke) return true;
        if (!await ConfirmDiscardModels()) return false;
        var toolChecks = new List<Func<Task<bool>>>();
        StudioDiscardChecks(toolChecks);
        foreach (var check in toolChecks) if (!await check()) return false;
        if (!tabs.Any(tab => tab.IsDirty)) return true;
        discardConfirmed = await Confirm("Close with unsaved scripts?",
                                         "Changes in unsaved editor tabs will be discarded.", "Discard Changes");
        return discardConfirmed;
    }

    public void CloseApplication()
    {
        if (closing) return;
        closing = true;
        SaveLayout();
        worker.Shutdown();
        foreach (var window in figures.Values.ToList()) window.CloseWithoutRequest();
        foreach (var window in detailWindows.Values.ToList()) window.Close();
        helpWindow?.Close();
        licensesWindow?.Close();
        importWindow?.Close();
        CloseModelWindows();
        Close();
        Application.Current.Exit();
    }

    // MARK: Status

    /// Reflects the session state in the status dot.
    private void UpdateStatusDot()
    {
        Theme.Pair color;
        if (!WorkerReady) color = workerStarting ? Theme.Amber : Theme.Danger;
        else if (DebugState == DebugStateKind.Paused) color = Theme.Amber;
        else if (Busy || DebugState == DebugStateKind.Running) color = Theme.Accent;
        else color = Theme.Success;
        StatusDot.Fill = color.Brush;
        StatusDot.Opacity = (!WorkerReady && workerStarting) || Busy ? 0.6 : 1;
    }

    public void SetStatus(string text) => Status.Text = text;

    public void UpdateControls()
    {
        Input.IsEnabled = WorkerReady;
        SendButton.IsEnabled = ConsoleReady;
        DebugBar.Visibility = DebugState == DebugStateKind.Idle && !AppRunning ? Visibility.Collapsed : Visibility.Visible;
        foreach (var button in new[] { StepInButton, StepOverButton, ContinueDebugButton }) button.IsEnabled = CanResume;
        StopDebugButton.IsEnabled = CanResume || CanStopApp;
        if (AppRunning && DebugState != DebugStateKind.Paused)
        {
            DebugLocationLabel.Text = $"App running{(appTitle.Length == 0 ? "" : " · " + appTitle)} · console and variables stay usable";
        }
        foreach (var tab in tabs)
        {
            tab.IsEditable = DebugState == DebugStateKind.Idle && !AppRunning;
            tab.AllowsBreakpointChanges = DebugState != DebugStateKind.Running || AppRunning;
            tab.Item.IsClosable = DebugState == DebugStateKind.Idle;
        }
        Editors.IsAddTabButtonVisible = true;
        var canRun = WorkerReady && !Busy && SelectedTab is not null;
        RunButton.IsEnabled = canRun;
        RunCellButton.IsEnabled = canRun;
        DebugButton.IsEnabled = canRun;
        BreakpointButton.IsEnabled = (DebugState != DebugStateKind.Running || AppRunning) && SelectedTab is not null;
        SaveButton.IsEnabled = DebugState == DebugStateKind.Idle && SelectedTab is not null;
        ImportButton.IsEnabled = WorkerReady && !Busy;
        PathsButton.IsEnabled = WorkerReady && !Busy;
        HelpButton.IsEnabled = WorkerReady && !Busy;
        UpdateGuiControls();
        UpdateStudioControls();
        UpdateMenuState();
        UpdateStatusDot();
    }

    private bool CanStopApp => WorkerReady && AppRunning && DebugState != DebugStateKind.Paused;
    private bool CanResume => WorkerReady && DebugState == DebugStateKind.Paused && !debugConsoleBusy;

    /// The console takes commands when Python is idle, paused in the debugger or showing an app window.
    private bool ConsoleReady =>
        WorkerReady && (!Busy || ((DebugState == DebugStateKind.Paused || AppRunning) && !debugConsoleBusy));

    // MARK: Dialogs

    /// A two-button question; true for the primary button.
    public async Task<bool> Confirm(string title, string text, string primary, string cancel = "Cancel")
    {
        var dialog = new ContentDialog
        {
            Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primary, CloseButtonText = cancel, DefaultButton = ContentDialogButton.Close,
        };
        return await ShowDialog(dialog) == ContentDialogResult.Primary;
    }

    public Task<ContentDialogResult> ShowDialog(ContentDialog dialog) => WindowSupport.ShowDialog(dialog, Root);

    public void ShowError(Exception error, string message) => ShowError(error.Message, message);

    public async void ShowError(string details, string message)
    {
        if (smoke) return;
        var dialog = new ContentDialog
        {
            Title = message,
            Content = new ScrollViewer
            {
                MaxHeight = 360,
                Content = new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            },
            CloseButtonText = "OK",
        };
        await ShowDialog(dialog);
    }

    /// A text prompt; null when cancelled.
    public async Task<string?> Prompt(string title, string text, string value, string primary, bool multiline = false)
    {
        var field = new TextBox
        {
            Text = value, AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.NoWrap : TextWrapping.NoWrap,
            FontFamily = new FontFamily("Cascadia Mono, Consolas"), Height = multiline ? 170 : double.NaN,
            IsSpellCheckEnabled = false,
        };
        if (multiline) ScrollViewer.SetHorizontalScrollBarVisibility(field, ScrollBarVisibility.Auto);
        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };
        if (text.Length > 0) panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(field);
        var dialog = new ContentDialog
        {
            Title = title, Content = panel, PrimaryButtonText = primary, CloseButtonText = "Cancel",
            DefaultButton = multiline ? ContentDialogButton.None : ContentDialogButton.Primary,
        };
        dialog.Opened += (_, _) => field.Focus(FocusState.Programmatic);
        return await ShowDialog(dialog) == ContentDialogResult.Primary ? field.Text : null;
    }

    // MARK: Requests

    /// Requests of this session; replies from an earlier session (before a restart) are dropped.
    public IdeRequest Request => async (method, parameters) =>
    {
        var generation = workerGeneration;
        Reply reply;
        try
        {
            reply = new Reply(await worker.Request(method, parameters), null);
        }
        catch (Exception error)
        {
            reply = new Reply(null, error);
        }
        if (generation != workerGeneration) await new TaskCompletionSource().Task;
        return reply;
    };

    public static JsonObject Params(params (string Key, object? Value)[] entries) => Json.Object(entries);
}
