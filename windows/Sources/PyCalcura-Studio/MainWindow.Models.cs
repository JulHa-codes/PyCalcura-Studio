namespace PyCalcuraStudio;

/// Block diagram editor windows (MODELING.md, desktop editor; the model part of IDEWindowController).
public sealed partial class MainWindow
{
    private readonly List<ModelWindow> modelWindows = [];
    /// Number of `model_open` events handled (smoke test).
    private int modelOpenEvents;

    public IReadOnlyList<ModelWindow> ModelWindows => modelWindows;

    /// Opens a model file in an editor window (an already open window of that file is brought to the front), or a new
    /// empty model when `path` is null.
    public ModelWindow? OpenModel(string? path)
    {
        if (path is not null)
        {
            var full = System.IO.Path.GetFullPath(path);
            if (modelWindows.FirstOrDefault(window => string.Equals(window.FilePath, full, StringComparison.OrdinalIgnoreCase)) is { } open)
            {
                open.Activate();
                return open;
            }
        }
        try
        {
            var window = ModelWindow.Open(path, Request, file => OpenModel(file), ModelWindowClosed);
            modelWindows.Add(window);
            window.Activate();
            return window;
        }
        catch (Exception error)
        {
            ShowError(error, $"Could not open {System.IO.Path.GetFileName(path)}");
            return null;
        }
    }

    private void ModelWindowClosed(ModelWindow window) => modelWindows.Remove(window);

    private void NewModel() => OpenModel(null);

    private void ChooseModel()
    {
        var filters = new[] { new FileDialogs.Filter("Block diagram models", ModelWindow.FileExtensions) };
        foreach (var file in FileDialogs.OpenFiles(Handle, ActiveDirectory, filters, multiple: true)) OpenModel(file);
    }

    /// `open_model(...)` from the console: refreshes the window showing that file (or, for an unsaved model, that
    /// name), or opens a new one.
    private void ModelOpenRequested(ModelOpenRequest request)
    {
        modelOpenEvents += 1;
        var full = request.Path is null ? null : System.IO.Path.GetFullPath(request.Path);
        var existing = full is not null
            ? modelWindows.FirstOrDefault(window => string.Equals(window.FilePath, full, StringComparison.OrdinalIgnoreCase))
            : modelWindows.FirstOrDefault(window => window.FilePath is null && window.Model.Name == request.Name);
        try
        {
            if (existing is not null)
            {
                existing.Reload(request.Xml, request.Name, full);
                existing.Activate();
                return;
            }
            var window = ModelWindow.FromXml(request.Xml, request.Name, full, Request, file => OpenModel(file), ModelWindowClosed);
            modelWindows.Add(window);
            window.Activate();
        }
        catch (Exception error)
        {
            AppendOutput($"open_model: {error.Message}\n", true);
        }
    }

    /// Asks every model window with unsaved changes whether to save; false when one was cancelled.
    private async Task<bool> ConfirmDiscardModels()
    {
        foreach (var window in modelWindows.ToList())
        {
            if (!await window.ConfirmDiscard()) return false;
        }
        return true;
    }

    private void CloseModelWindows()
    {
        foreach (var window in modelWindows.ToList()) window.CloseNow();
        modelWindows.Clear();
    }
}
