using System.Text.Json.Nodes;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace PyCalcuraStudio;

/// IDE side of Network Lab (the network parts of IDEWindowController+Studio.swift): the toolbar button, File ▸ New
/// Network…, Open in Studio and `studio_open` for `# >>> pycalcura-studio-net-spec` scripts, and the `--smoke-tool
/// network` check. It fills the partial methods declared in MainWindow.Studio.cs.
public sealed partial class MainWindow
{
    private readonly List<NetworkWindow> networkWindows = [];
    private AppBarButton? networkButton;

    partial void InitNetworkLab()
    {
        networkButton = AddStudioToolbarButton("Network", StudioGlyphs.Network,
                                               "Design and train a neural network in Network Lab (Ctrl+Alt+N)", NewNetwork);
    }

    partial void NetworkFileMenu(MenuBarItem files, MenuItemFactory item)
    {
        item(files, "newNetwork", "New Network…", NewNetwork, VirtualKey.N, VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu);
    }

    partial void UpdateNetworkControls()
    {
        var idle = DebugState == DebugStateKind.Idle;
        if (menuItems.TryGetValue("newNetwork", out var newItem)) newItem.IsEnabled = idle;
        if (networkButton is not null) networkButton.IsEnabled = idle;
    }

    partial void OpenNetworkTool(string? path, JsonObject? spec, ref bool opened)
    {
        OpenNetwork(path, spec);
        opened = true;
    }

    partial void StartNetworkSmoke(string tool, string? file, ref bool started)
    {
        if (tool != "network") return;
        started = true;
        new StudioSmokeTest(StudioSmokeHost()).RunNetwork();
    }

    /// Opens Network Lab for a definition script and/or a spec; a window that already edits `path` comes to the front.
    public NetworkWindow OpenNetwork(string? path, JsonObject? spec)
    {
        networkWindows.RemoveAll(window => window.IsClosed);
        if (path is not null && networkWindows.FirstOrDefault(window => window.Edits(path)) is { } existing)
        {
            existing.Activate();
            return existing;
        }
        var window = new NetworkWindow(this, path, spec) { Testing = smoke };
        networkWindows.Add(window);
        RegisterStudioWindow(window);
        window.Activate();
        return window;
    }

    private void NewNetwork() => OpenNetwork(null, null);
}
