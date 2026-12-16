using System.Text;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace PyCalcuraStudio;

/// Editor tabs, the file browser of the active folder, .m import and data import.
public sealed partial class MainWindow
{
    /// Workspace archive extensions; `.mplworkspace` files were saved by earlier versions.
    public static readonly string[] WorkspaceExtensions = ["pkworkspace", "mplworkspace"];
    public static readonly HashSet<string> DataExtensions = ["csv", "txt", "dat", "tsv", "tab", "asc", "xlsx", "xlsm", "xltx", "xltm"];
    private static readonly FileDialogs.Filter PythonFilter = new("Python scripts", "py");

    private static string Extension(string path) => System.IO.Path.GetExtension(path).TrimStart('.').ToLowerInvariant();

    // MARK: Editor tabs

    public EditorTab? SelectedTab => Editors.SelectedItem is TabViewItem item ? tabs.FirstOrDefault(tab => tab.Item == item) : null;

    private void NewFile()
    {
        var title = nextTab == 1 ? "Untitled.py" : $"Untitled {nextTab}.py";
        nextTab += 1;
        AddEditor(new EditorTab(null, title, ""));
    }

    private void AddEditor(EditorTab editor)
    {
        editor.OnLabelChange = UpdateControls;
        editor.OnBreakpointsChange = BreakpointsChangedWhileRunning;
        editor.OnHover = name => DescribeVariable(name, editor);
        editor.Control.Visibility = Visibility.Collapsed;
        tabs.Add(editor);
        EditorHost.Children.Add(editor.Control);
        Editors.TabItems.Add(editor.Item);
        Editors.SelectedItem = editor.Item;
        ShowSelectedEditor();
        UpdateControls();
    }

    private void ShowSelectedEditor()
    {
        var selected = SelectedTab;
        foreach (var tab in tabs) tab.Control.Visibility = tab == selected ? Visibility.Visible : Visibility.Collapsed;
        selected?.Focus();
    }

    private void Editors_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ShowSelectedEditor();
        UpdateControls();
    }

    private void Editors_AddTabButtonClick(TabView sender, object args) => NewFile();

    private void Editors_TabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        Editors.SelectedItem = args.Tab;
        CloseTab();
    }

    private void NewFile_Click(object sender, RoutedEventArgs e) => NewFile();

    private void ChooseScript()
    {
        foreach (var path in FileDialogs.OpenFiles(Handle, ActiveDirectory, [PythonFilter], multiple: true)) OpenScript(path);
    }

    private void ChooseScript_Click(object sender, RoutedEventArgs e) => ChooseScript();

    public bool OpenScript(string path, bool reportError = true)
    {
        path = System.IO.Path.GetFullPath(path);
        if (OpenEditor(path) is { } existing)
        {
            Editors.SelectedItem = existing.Item;
            return true;
        }
        try
        {
            var script = ReadText(path);
            AddEditor(new EditorTab(path, System.IO.Path.GetFileName(path), script));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            if (!smoke && reportError) ShowError(error, $"Could not open {System.IO.Path.GetFileName(path)}");
            return false;
        }
    }

    /// Reads a UTF-8 text file; invalid UTF-8 is an error like on macOS.
    private static string ReadText(string path) =>
        File.ReadAllText(path, new UTF8Encoding(false, throwOnInvalidBytes: true));

    /// The tab that edits `path` (same file, also through links or a different spelling), if any.
    public EditorTab? OpenEditor(string path, EditorTab? excluded = null)
    {
        var destination = Canonical(path);
        return tabs.FirstOrDefault(editor => editor != excluded && editor.Path is { } current
                                             && string.Equals(Canonical(current), destination, StringComparison.OrdinalIgnoreCase));
    }

    private static string Canonical(string path)
    {
        try
        {
            var info = new FileInfo(System.IO.Path.GetFullPath(path));
            return info.ResolveLinkTarget(true)?.FullName ?? info.FullName;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return path;
        }
    }

    private void SaveScript()
    {
        if (DebugState != DebugStateKind.Idle || SelectedTab is not { } editor) return;
        if (editor.Path is { } path) Save(editor, path);
        else ChooseScriptDestination(editor);
    }

    private void SaveScriptAs()
    {
        if (DebugState == DebugStateKind.Idle && SelectedTab is { } editor) ChooseScriptDestination(editor);
    }

    private void SaveScript_Click(object sender, RoutedEventArgs e) => SaveScript();

    private void ChooseScriptDestination(EditorTab editor)
    {
        var folder = editor.Path is { } path ? System.IO.Path.GetDirectoryName(path) : ActiveDirectory;
        var name = editor.Path is { } current ? System.IO.Path.GetFileName(current) : editor.Name;
        if (FileDialogs.SaveFile(Handle, folder, name, [PythonFilter]) is { } destination) Save(editor, destination);
    }

    public void Save(EditorTab editor, string path)
    {
        try
        {
            SaveEditor(editor, path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or EditorDestinationConflict)
        {
            ShowError(error, $"Could not save {System.IO.Path.GetFileName(path)}");
        }
    }

    private void SaveEditor(EditorTab editor, string path)
    {
        if (OpenEditor(path, editor) is not null) throw new EditorDestinationConflict(System.IO.Path.GetFileName(path));
        editor.Save(path);
        ReloadBrowser();
    }

    private sealed class EditorDestinationConflict(string filename) : Exception(
        $"{filename} is already open in another tab. Choose a different file or close that tab first.");

    private async void CloseTab()
    {
        if (DebugState != DebugStateKind.Idle || SelectedTab is not { } editor) return;
        if (editor.IsDirty && !smoke
            && !await Confirm($"Discard changes to {editor.DisplayName}?", "", "Discard Changes")) return;
        RemoveTab(editor);
    }

    private void RemoveTab(EditorTab editor)
    {
        editor.CloseHover();
        Editors.TabItems.Remove(editor.Item);
        EditorHost.Children.Remove(editor.Control);
        tabs.Remove(editor);
        if (tabs.Count == 0) NewFile();
        ShowSelectedEditor();
        UpdateControls();
    }

    // MARK: .m import

    private void ChooseMScript()
    {
        if (!WorkerReady || Busy) return;
        if (FileDialogs.OpenFile(Handle, ActiveDirectory, [new FileDialogs.Filter(".m scripts", "m")]) is { } path)
        {
            _ = ImportMScriptReporting(path);
        }
    }

    private async Task ImportMScriptReporting(string path)
    {
        var (_, error) = await ImportMScript(path);
        if (error is not null) ShowMScriptImportError(error, path);
    }

    /// Translates an .m script into a new, unsaved Python tab.
    private async Task<(EditorTab? Editor, Exception? Error)> ImportMScript(string path)
    {
        try
        {
            if (!WorkerReady || Busy) throw new WorkerError("Wait for Python to be ready before importing.");
            if (Extension(path) != "m") throw new WorkerError("Select an .m script.");
            var source = ReadText(path);
            Busy = true;
            UpdateControls();
            SetStatus("Translating .m script…");
            var reply = await Request("translate_m_script", Params(("source", source), ("filename", path)));
            Busy = false;
            UpdateControls();
            if (WorkerReady) SetStatus("Python ready");
            if (!reply.Ok) return (null, reply.Error);
            if (reply.Result.Str("source") is not { } python) return (null, new WorkerError("The worker did not return translated Python."));
            var editor = new EditorTab(null, System.IO.Path.GetFileNameWithoutExtension(path) + ".py", python, isDirty: true);
            AddEditor(editor);
            return (editor, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException or WorkerError)
        {
            return (null, error);
        }
    }

    /// Shows the importer's diagnostic without the file path; missing functions get their own title.
    private void ShowMScriptImportError(Exception error, string path)
    {
        var name = System.IO.Path.GetFileName(path);
        if ((error as WorkerError)?.Diagnostic is not { } diagnostic || diagnostic.Str("message") is not { } message)
        {
            ShowError(error, $"Could not import {name}");
            return;
        }
        if (diagnostic["functions"] is not null)
        {
            ShowError(message, $"{name} uses functions that cannot be imported");
        }
        else
        {
            var line = diagnostic.Int("line") ?? 1;
            var column = diagnostic.Int("column") ?? 1;
            ShowError($"Line {line}, column {column}: {message}", $"Could not import {name}");
        }
    }

    // MARK: Data import

    private void ChooseImportFile()
    {
        if (!WorkerReady || Busy) return;
        var filter = new FileDialogs.Filter("Delimited text and Excel workbooks", [.. DataExtensions.Order()]);
        if (FileDialogs.OpenFile(Handle, ActiveDirectory, [filter], "Choose a delimited text file or an Excel workbook to import")
            is { } path)
        {
            OpenImportTool(path);
        }
    }

    private void ChooseImportFile_Click(object sender, RoutedEventArgs e) => ChooseImportFile();

    private void OpenImportTool(string path)
    {
        importWindow?.Close();
        importWindow = new ImportWindow(path, Request,
            onImport: source => _ = SendConsole(source.Trim('\r', '\n')),
            onFunction: (name, source) =>
            {
                AddEditor(new EditorTab(null, $"{name}.py", source));
                AppendOutput($"Generated {name}.py. Save it in the active folder or on the search path to call {name}(filename).\n");
                Activate();
            },
            onScript: source =>
            {
                if (SelectedTab is { IsEditable: true } editor)
                {
                    var text = editor.Text;
                    editor.Append((text.Length == 0 || text.EndsWith('\n') ? "" : "\n") + source);
                }
                else
                {
                    AddEditor(new EditorTab(null, "import_script.py", source));
                }
                Activate();
            },
            onClose: () => importWindow = null);
        importWindow.Activate();
    }

    // MARK: Active folder and file browser

    private sealed record FileEntry(string Path, bool Directory);

    private void UpdateDirectoryLabel()
    {
        var name = System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(ActiveDirectory));
        DirectoryLabel.Text = name.Length == 0 ? ActiveDirectory : name;
        ToolTipService.SetToolTip(DirectoryLabel, ActiveDirectory);
        if (!smoke) Settings.Shared.Remember(ActiveDirectory);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        FolderLabel.Text = ActiveDirectory.StartsWith(home, StringComparison.OrdinalIgnoreCase)
            ? "~" + ActiveDirectory[home.Length..] : ActiveDirectory;
        ToolTipService.SetToolTip(FolderLabel, ActiveDirectory);
    }

    public void ReloadBrowser()
    {
        Browser.RootNodes.Clear();
        foreach (var entry in Children(ActiveDirectory)) Browser.RootNodes.Add(Node(entry));
    }

    private TreeViewNode Node(FileEntry entry)
    {
        var extension = Extension(entry.Path);
        var isData = DataExtensions.Contains(extension);
        var isModel = !entry.Directory && IsModelFile(entry.Path);
        var glyph = entry.Directory ? "\uE8B7" : extension == "py" ? "\uE943" : isModel ? "\uE8FD" : isData ? "\uE80A" : "\uE8A5";
        var tint = entry.Directory ? Theme.Accent : isModel ? new Theme.Pair(0x2B6FD6, 0x6EA8FF) : isData ? Theme.Amber : Theme.Muted;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Tag = entry };
        row.Children.Add(new FontIcon { Glyph = glyph, FontSize = 13, Foreground = tint.Brush });
        row.Children.Add(new TextBlock
        {
            Text = System.IO.Path.GetFileName(entry.Path), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        ToolTipService.SetToolTip(row, entry.Path);
        return new TreeViewNode { Content = row, HasUnrealizedChildren = entry.Directory };
    }

    private static FileEntry? EntryOf(TreeViewNode? node) => (node?.Content as FrameworkElement)?.Tag as FileEntry;

    private void Browser_Expanding(TreeView sender, TreeViewExpandingEventArgs args)
    {
        if (!args.Node.HasUnrealizedChildren || EntryOf(args.Node) is not { } entry) return;
        args.Node.HasUnrealizedChildren = false;
        foreach (var child in Children(entry.Path)) args.Node.Children.Add(Node(child));
    }

    /// Folders and the files the app opens: scripts, .m scripts, workspaces, data files and models.
    private static List<FileEntry> Children(string folder)
    {
        var result = new List<FileEntry>();
        try
        {
            var directory = new DirectoryInfo(folder);
            foreach (var item in directory.EnumerateFileSystemInfos())
            {
                if ((item.Attributes & (FileAttributes.Hidden | FileAttributes.System)) != 0 || item.Name.StartsWith('.')) continue;
                var isLink = item.LinkTarget is not null;
                var isDirectory = (item.Attributes & FileAttributes.Directory) != 0 && !isLink;
                if (isDirectory)
                {
                    result.Add(new FileEntry(item.FullName, true));
                    continue;
                }
                if ((item.Attributes & FileAttributes.Directory) != 0) continue;
                var extension = Extension(item.Name);
                if (extension is "py" or "m" || WorkspaceExtensions.Contains(extension) || DataExtensions.Contains(extension)
                    || IsModelFile(item.FullName))
                {
                    result.Add(new FileEntry(item.FullName, false));
                }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return [.. result.OrderBy(entry => !entry.Directory)
                         .ThenBy(entry => System.IO.Path.GetFileName(entry.Path), NaturalComparer.Instance)];
    }

    /// `.pkmodel` files, and `.xml` files whose root element is `<model`.
    public static bool IsModelFile(string path)
    {
        switch (Extension(path))
        {
            case "pkmodel" or "mplmodel": return true; // .mplmodel: files saved by earlier versions
            case "xml":
                try
                {
                    using var stream = File.OpenRead(path);
                    var buffer = new byte[1024];
                    var count = stream.Read(buffer);
                    var head = Encoding.UTF8.GetString(buffer, 0, count);
                    var start = head.IndexOf("<model", StringComparison.Ordinal);
                    if (start < 0) return false;
                    // Only the XML declaration and comments may precede the root element.
                    var prefix = Regex.Replace(head[..start], @"<\?xml[^>]*\?>|<!--[\s\S]*?-->", "");
                    return prefix.Trim().Length == 0;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            default: return false;
        }
    }

    private void Browser_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => OpenBrowserSelection();

    private void Browser_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        OpenBrowserSelection();
        e.Handled = true;
    }

    private void OpenBrowserSelection()
    {
        if (EntryOf(Browser.SelectedNode) is not { } entry) return;
        var extension = Extension(entry.Path);
        if (entry.Directory) ChangeDirectory(entry.Path);
        else if (extension == "py") OpenScript(entry.Path);
        else if (extension == "m") _ = ImportMScriptReporting(entry.Path);
        else if (WorkspaceExtensions.Contains(extension)) _ = RunRequest("load", Params(("path", entry.Path)));
        else if (IsModelFile(entry.Path))
        {
            ShowError("The block diagram editor is not available in the Windows version yet. "
                      + "Models can be simulated from the console with the model commands.", $"Could not open {System.IO.Path.GetFileName(entry.Path)}");
        }
        else if (DataExtensions.Contains(extension) && WorkerReady && !Busy) OpenImportTool(entry.Path);
    }

    private void ChooseDirectory()
    {
        if (FileDialogs.ChooseFolder(Handle, ActiveDirectory) is { } folder) ChangeDirectory(folder);
    }

    private void ChooseDirectory_Click(object sender, RoutedEventArgs e) => ChooseDirectory();

    private void GoToParent_Click(object sender, RoutedEventArgs e)
    {
        if (Directory.GetParent(System.IO.Path.TrimEndingDirectorySeparator(ActiveDirectory)) is { } parent) ChangeDirectory(parent.FullName);
    }

    private void ChangeDirectory(string folder)
    {
        if (WorkerReady)
        {
            _ = RunRequest("cd", Params(("path", folder)));
        }
        else if (workerStarting)
        {
            if (SamePath(folder, ActiveDirectory)) return;
            ActiveDirectory = System.IO.Path.GetFullPath(folder);
            UpdateDirectoryLabel();
            ReloadBrowser();
            RestartSession();
        }
        else if (!Busy)
        {
            ActiveDirectory = System.IO.Path.GetFullPath(folder);
            UpdateDirectoryLabel();
            ReloadBrowser();
        }
    }
}

/// Orders names like Explorer: "file2" before "file10".
public sealed partial class NaturalComparer : IComparer<string>
{
    public static readonly NaturalComparer Instance = new();

    public int Compare(string? x, string? y) => StrCmpLogicalW(x ?? "", y ?? "");

    [System.Runtime.InteropServices.LibraryImport("shlwapi.dll", StringMarshalling = System.Runtime.InteropServices.StringMarshalling.Utf16)]
    private static partial int StrCmpLogicalW(string first, string second);
}
