using Microsoft.UI.Xaml;

namespace PyCalcuraStudio;

/// Start of the Windows app (the counterpart of main.swift): command line, working folder, main window, updater.
///
/// `--smoke-test` runs the scripted window check (MainWindow.Smoke.cs) and exits with 0 or 1;
/// `--smoke-model PATH` runs the block diagram editor check with a copy of that model (MainWindow.ModelSmoke.cs);
/// `--smoke-tool NAME [--smoke-file PATH]` runs the check of a studio tool (gui, optimizer, network; MainWindow.Hooks.cs);
/// `--smoke-script PATH` opens a script first; `--smoke-result PATH` also writes the result line to a file.
public partial class App : Application
{
    private MainWindow? window;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, args) =>
        {
            // Smoke runs must end with a result instead of a hanging error dialog.
            var arguments = Environment.GetCommandLineArgs();
            if (arguments.Contains("--smoke-test") || arguments.Contains("--smoke-model") || arguments.Contains("--smoke-tool"))
            {
                Console.Error.WriteLine($"PYCALCURA_STUDIO_SMOKE_FAILED {args.Message}");
                SmokeExit.Now(1);
            }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var arguments = Environment.GetCommandLineArgs();
        var smokeModel = Value("--smoke-model");
        var smokeTool = Raw("--smoke-tool");
        var smoke = arguments.Contains("--smoke-test") || smokeModel is not null || smokeTool is not null;
        var interactive = !arguments.Any(argument => argument.StartsWith("--smoke", StringComparison.Ordinal));
        string? Raw(string option)
        {
            var index = Array.IndexOf(arguments, option);
            return index >= 0 && index + 1 < arguments.Length ? arguments[index + 1] : null;
        }
        string? Value(string option) => Raw(option) is { } value ? Path.GetFullPath(value) : null;
        if (!interactive) Settings.Shared.ReadOnly = true;
        window = new MainWindow(WorkingFolder(interactive), smoke, Value("--smoke-script"), smokeModel,
                                smokeTool, Value("--smoke-file"));
        window.Activate();
        window.Start();
        // Update checks only in interactive runs of a build that carries a feed and key (see Updater.cs).
        if (interactive) Updater.Shared.Start(window);
    }

    /// Interactive runs continue in the last folder; started from the Start menu (current folder = install folder
    /// or a system folder) the documents folder is used. Smoke runs use the current folder.
    private static string WorkingFolder(bool interactive)
    {
        var current = Environment.CurrentDirectory;
        if (!interactive) return current;
        if (Settings.Shared.RestoreFolder() is { } restored) return restored;
        static string Normalize(string path) => Path.GetFullPath(path).TrimEnd('\\');
        var unsuitable = new[]
        {
            AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            Path.GetPathRoot(current) ?? current,
        };
        if (unsuitable.Any(folder => folder.Length > 0
                && string.Equals(Normalize(folder), Normalize(current), StringComparison.OrdinalIgnoreCase)))
        {
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
            return Directory.Exists(documents) ? documents : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }
        return current;
    }
}
