using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace PyCalcuraStudio;

/// Menu bar with keyboard shortcuts. The Windows keys follow the platform: Ctrl instead of ⌘, F5/F9/F10/F11
/// for running and debugging, F1 for the function reference.
public sealed partial class MainWindow
{
    private readonly Dictionary<string, MenuFlyoutItem> menuItems = [];

    private void BuildMenu()
    {
        MenuBarItem Submenu(string title)
        {
            var item = new MenuBarItem { Title = title };
            Menu.Items.Add(item);
            return item;
        }
        MenuFlyoutItem Item(MenuBarItem menu, string key, string title, Action action, VirtualKey shortcut = VirtualKey.None,
                            VirtualKeyModifiers modifiers = VirtualKeyModifiers.None)
        {
            var item = new MenuFlyoutItem { Text = title };
            item.Click += (_, _) => action();
            if (shortcut != VirtualKey.None)
            {
                var accelerator = new KeyboardAccelerator { Key = shortcut, Modifiers = modifiers };
                // The editor and the console field must not swallow the application's shortcuts.
                accelerator.Invoked += (_, args) =>
                {
                    if (!item.IsEnabled) return;
                    args.Handled = true;
                    action();
                };
                item.KeyboardAccelerators.Add(accelerator);
            }
            menu.Items.Add(item);
            menuItems[key] = item;
            return item;
        }
        void Separator(MenuBarItem menu) => menu.Items.Add(new MenuFlyoutSeparator());
        const VirtualKeyModifiers ctrl = VirtualKeyModifiers.Control;
        const VirtualKeyModifiers ctrlShift = VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift;

        var files = Submenu("File");
        Item(files, "new", "New Python Script", NewFile, VirtualKey.N, ctrl);
        Item(files, "open", "Open Python Script…", ChooseScript, VirtualKey.O, ctrl);
        Item(files, "newModel", "New Model", NewModel, VirtualKey.M, ctrlShift);
        Item(files, "openModel", "Open Model…", ChooseModel);
        Item(files, "importM", "Import .m Script…", ChooseMScript);
        Item(files, "import", "Import File…", ChooseImportFile, VirtualKey.I, ctrlShift);
        GuiFileMenu(files, Item);
        StudioFileMenu(files, Item);
        Separator(files);
        Item(files, "save", "Save Script", SaveScript, VirtualKey.S, ctrl);
        Item(files, "saveAs", "Save Script As…", SaveScriptAs, VirtualKey.S, ctrlShift);
        Item(files, "close", "Close Tab", CloseTab, VirtualKey.W, ctrl);
        Separator(files);
        Item(files, "folder", "Choose Active Folder…", ChooseDirectory);
        Separator(files);
        Item(files, "exit", "Exit", ExitRequested);

        var view = Submenu("View");
        Item(view, "files", "Files", () => SelectNavigatorPage(0), VirtualKey.E, ctrlShift);
        Item(view, "history", "History", () => SelectNavigatorPage(1), VirtualKey.H, ctrlShift);
        Separator(view);
        Item(view, "navigator", "Toggle Navigator", ToggleNavigator, VirtualKey.Number1, ctrlShift);
        Item(view, "inspector", "Toggle Variables Inspector", ToggleInspector, VirtualKey.Number2, ctrlShift);

        var session = Submenu("Session");
        Item(session, "run", "Run Script", RunScript, VirtualKey.R, ctrl);
        Item(session, "cell", "Run Cell", RunSection, VirtualKey.Enter, ctrl);
        Item(session, "restart", "Restart Python", RestartWorker);
        Item(session, "clearConsole", "Clear Console Output", ClearConsole);
        Separator(session);
        Item(session, "paths", "Search Paths…", EditSearchPaths);
        Item(session, "saveVariables", "Save Variables…", SaveWorkspace);
        Item(session, "loadVariables", "Load Variables…", LoadWorkspace);
        Item(session, "clearVariables", "Clear Variables", ClearWorkspace);

        var debug = Submenu("Debug");
        Item(debug, "debug", "Debug Script", () => _ = StartDebugging(true), VirtualKey.R, ctrlShift);
        Item(debug, "breakpoint", "Toggle Breakpoint", ToggleBreakpoint, VirtualKey.F9);
        Separator(debug);
        Item(debug, "runOrContinue", "Run / Continue", RunOrContinue, VirtualKey.F5);
        Item(debug, "stepOver", "Step Over", () => ResumeDebugging("step_over"), VirtualKey.F10);
        Item(debug, "stepIn", "Step In", () => ResumeDebugging("step_in"), VirtualKey.F11);
        Item(debug, "stop", "Stop Debugging", DebugStop, VirtualKey.F5, VirtualKeyModifiers.Shift);

        GuiMenus(Submenu, Item);
        StudioMenus(Submenu, Item);

        var help = Submenu("Help");
        Item(help, "reference", "Function Reference", ShowHelp, VirtualKey.F1);
        Separator(help);
        if (Updater.Shared.IsAvailable) Item(help, "updates", "Check for Updates…", () => Updater.Shared.CheckNow(this));
        Item(help, "licenses", "Third-Party Licenses…", ShowLicenses);
        Item(help, "about", "About PyCalcura Studio", ShowAbout);
    }

    private async void ExitRequested()
    {
        if (await ConfirmDiscardAll()) CloseApplication();
    }

    /// Enables the menu items like the menu validation on macOS.
    private void UpdateMenuState()
    {
        if (menuItems.Count == 0) return;
        void Enable(string key, bool value)
        {
            if (menuItems.TryGetValue(key, out var item)) item.IsEnabled = value;
        }
        var idleSession = WorkerReady && !Busy;
        var canRun = idleSession && SelectedTab is not null;
        Enable("run", canRun);
        Enable("debug", canRun);
        Enable("cell", canRun);
        Enable("import", idleSession);
        Enable("importM", idleSession);
        Enable("breakpoint", (DebugState != DebugStateKind.Running || AppRunning) && SelectedTab is not null);
        Enable("stepIn", CanResume);
        Enable("stepOver", CanResume);
        Enable("stop", CanResume || CanStopApp);
        Enable("runOrContinue", CanResume || canRun);
        Enable("save", DebugState == DebugStateKind.Idle && SelectedTab is not null);
        Enable("saveAs", DebugState == DebugStateKind.Idle && SelectedTab is not null);
        Enable("close", DebugState == DebugStateKind.Idle && SelectedTab is not null);
        foreach (var key in new[] { "paths", "saveVariables", "loadVariables", "clearVariables", "reference" }) Enable(key, idleSession);
    }
}
