using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace PyCalcuraStudio;

/// Extension points of the main window for the GUI Builder (`MainWindow.Gui.cs`) and the studio tools Optimizer
/// Studio and Network Lab (`MainWindow.Studio.cs`). They are optional partial methods: a build without one of those
/// files still compiles, the calls then vanish.
public sealed partial class MainWindow
{
    /// Adds a menu item: menu, key for `UpdateMenuState`, title, action, shortcut, modifiers.
    public delegate MenuFlyoutItem MenuItemFactory(MenuBarItem menu, string key, string title, Action action,
                                                   VirtualKey shortcut = VirtualKey.None,
                                                   VirtualKeyModifiers modifiers = VirtualKeyModifiers.None);

    // Called once from the constructor, after the menu is built.
    partial void InitGui();
    partial void InitStudio();

    // Items in the File menu after "Import File…".
    partial void GuiFileMenu(MenuBarItem files, MenuItemFactory item);
    partial void StudioFileMenu(MenuBarItem files, MenuItemFactory item);

    // Whole menus before Help.
    partial void GuiMenus(Func<string, MenuBarItem> submenu, MenuItemFactory item);
    partial void StudioMenus(Func<string, MenuBarItem> submenu, MenuItemFactory item);

    // Called from UpdateControls whenever the session, debugger or tab state changes.
    partial void UpdateGuiControls();
    partial void UpdateStudioControls();

    // Worker events job_started, job_progress, job_finished and studio_open; set handled when taken care of.
    partial void HandleStudioEvent(string name, JsonObject message, ref bool handled);

    // After a snapshot was applied or the session views were cleared (workspace variables, working folder).
    partial void StudioVariablesChanged();

    // Quitting: adds a question per tool window with unsaved changes (each returns true to discard).
    partial void StudioDiscardChecks(List<Func<Task<bool>>> checks);

    // `--smoke-tool NAME`: the tool's smoke test sets started when NAME is its own.
    partial void StartGuiSmoke(string tool, string? file, ref bool started);
    partial void StartStudioSmoke(string tool, string? file, ref bool started);

    private void StartToolSmoke()
    {
        smokeStarted = true;
        var started = false;
        StartGuiSmoke(smokeTool!, smokeToolFile, ref started);
        if (!started) StartStudioSmoke(smokeTool!, smokeToolFile, ref started);
        if (!started) FinishSmoke($"Unknown smoke tool {smokeTool}");
    }
}
