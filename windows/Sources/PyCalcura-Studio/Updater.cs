using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NetSparkleUpdater;
using NetSparkleUpdater.Configurations;
using NetSparkleUpdater.Enums;
using NetSparkleUpdater.Interfaces;
using NetSparkleUpdater.SignatureVerifiers;

namespace PyCalcuraStudio;

/// Update checks of the downloadable edition with NetSparkle (the counterpart of the Sparkle updater on macOS).
///
/// The release build writes the appcast URL and the Ed25519 public key into the assembly metadata
/// (see AppInfo). Without both, or in smoke runs, there is no update menu item. NetSparkle only downloads,
/// verifies and starts the installer; the dialogs are our own. The first automatic check asks the user first.
public sealed class Updater
{
    public static Updater Shared { get; } = new();

    private static readonly TimeSpan Interval = TimeSpan.FromDays(1);
    private SparkleUpdater? sparkle;
    private MainWindow? window;
    private bool checking;

    /// Whether this build carries an https feed and a key.
    public bool IsAvailable =>
        AppInfo.UpdateFeed is { } feed && Uri.TryCreate(feed, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
        && AppInfo.UpdateKey is { Length: > 0 };

    private sealed class Accessor : IAssemblyAccessor
    {
        public string AssemblyCompany => "PyCalcura Studio contributors";
        public string AssemblyCopyright => "Copyright (c) 2026, Julian Hackh and the PyCalcura Studio contributors";
        public string AssemblyDescription => "PyCalcura Studio";
        public string AssemblyTitle => "PyCalcura Studio";
        public string AssemblyProduct => "PyCalcura Studio";
        public string AssemblyVersion => AppInfo.Version;
    }

    public void Start(MainWindow owner)
    {
        if (sparkle is not null || !IsAvailable) return;
        window = owner;
        sparkle = new SparkleUpdater(AppInfo.UpdateFeed!, new Ed25519Checker(SecurityMode.Strict, AppInfo.UpdateKey!, null, false, 0))
        {
            UIFactory = null,
            Configuration = new JSONConfiguration(new Accessor(), Path.Combine(Settings.Folder, "updates.json")),
            UserInteractionMode = UserInteractionMode.NotSilent,
            RelaunchAfterUpdate = false,
            // Inno Setup: no wizard pages, close the running app, restart it afterwards.
            CustomInstallerArguments = "/SILENT /SUPPRESSMSGBOXES /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
        };
        sparkle.CloseApplication += () => owner.DispatcherQueue.TryEnqueue(() => Environment.Exit(0));
        owner.DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ScheduledCheck);
    }

    /// Asks once whether to check automatically, then checks at most once a day at start.
    private async void ScheduledCheck()
    {
        if (window is null) return;
        await Task.Delay(TimeSpan.FromSeconds(5));
        var settings = Settings.Shared;
        if (settings.AutomaticUpdateChecks is null)
        {
            var dialog = new ContentDialog
            {
                Title = "Check for updates automatically?",
                Content = new TextBlock
                {
                    Text = "PyCalcura Studio can check once a day whether a new version is available. "
                           + "You can always check manually in the Help menu.",
                    TextWrapping = TextWrapping.Wrap,
                },
                PrimaryButtonText = "Check Automatically", CloseButtonText = "Don't Check",
                DefaultButton = ContentDialogButton.Primary, XamlRoot = window.Content.XamlRoot,
            };
            settings.AutomaticUpdateChecks = await ShowDialog(dialog) == ContentDialogResult.Primary;
            settings.Save();
        }
        if (settings.AutomaticUpdateChecks != true) return;
        if (settings.LastUpdateCheck is { } last && DateTime.UtcNow - last < Interval) return;
        await Check(userInitiated: false);
    }

    /// "Check for Updates…" in the Help menu.
    public void CheckNow(MainWindow owner)
    {
        if (sparkle is null) Start(owner);
        _ = Check(userInitiated: true);
    }

    private async Task Check(bool userInitiated)
    {
        if (sparkle is null || window is null || checking) return;
        checking = true;
        try
        {
            var result = await sparkle.CheckForUpdatesQuietly(userInitiated);
            Settings.Shared.LastUpdateCheck = DateTime.UtcNow;
            Settings.Shared.Save();
            var update = result.Updates?.OrderByDescending(item => item).FirstOrDefault();
            if (result.Status == UpdateStatus.UpdateAvailable && update is not null)
            {
                await Offer(update);
            }
            else if (userInitiated)
            {
                await Message(result.Status == UpdateStatus.CouldNotDetermine ? "Update check failed" : "You're up to date",
                    result.Status == UpdateStatus.CouldNotDetermine
                        ? "The update feed could not be read or its signature is invalid. Please try again later."
                        : $"PyCalcura Studio {AppInfo.Version} is the newest version available.");
            }
        }
        catch (Exception error) when (userInitiated)
        {
            await Message("Update check failed", error.Message);
        }
        catch (Exception)
        {
            // Automatic checks stay quiet.
        }
        finally
        {
            checking = false;
        }
    }

    private async Task Offer(AppCastItem update)
    {
        var text = $"PyCalcura Studio {update.ShortVersion ?? update.Version} is available (you have {AppInfo.Version}).";
        var panel = new StackPanel { Spacing = 10, MaxWidth = 460 };
        panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap });
        if (Uri.TryCreate(update.ReleaseNotesLink, UriKind.Absolute, out var notes) && notes.Scheme == Uri.UriSchemeHttps)
        {
            panel.Children.Add(new HyperlinkButton { Content = "Release notes", NavigateUri = notes, Padding = new Thickness(0) });
        }
        panel.Children.Add(new TextBlock
        {
            Text = "The installer is downloaded, its signature is checked, and PyCalcura Studio restarts after the update. "
                   + "Unsaved editor contents are lost.",
            TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = Theme.Resource("StudioMutedBrush"),
        });
        var dialog = new ContentDialog
        {
            Title = "A new version is available", Content = panel,
            PrimaryButtonText = "Install Update", SecondaryButtonText = "Skip This Version", CloseButtonText = "Later",
            DefaultButton = ContentDialogButton.Primary, XamlRoot = window!.Content.XamlRoot,
        };
        switch (await ShowDialog(dialog))
        {
            case ContentDialogResult.Primary:
                await Install(update);
                break;
            case ContentDialogResult.Secondary:
                sparkle!.Configuration.SetVersionToSkip(update.Version ?? "");
                break;
        }
    }

    private async Task Install(AppCastItem update)
    {
        var finished = new TaskCompletionSource<string?>();
        void Done(AppCastItem item, string path) => finished.TrySetResult(path);
        void Failed(AppCastItem item, string? path, Exception error) => finished.TrySetException(error);
        void Corrupt(AppCastItem item, string path) => finished.TrySetException(new InvalidDataException("The download's signature is invalid."));
        var progress = new ProgressBar { Minimum = 0, Maximum = 100, Width = 360 };
        var dialog = new ContentDialog
        {
            Title = "Downloading update…", Content = progress, CloseButtonText = "Cancel", XamlRoot = window!.Content.XamlRoot,
        };
        void Progress(object sender, AppCastItem item, NetSparkleUpdater.Events.ItemDownloadProgressEventArgs args) =>
            window.DispatcherQueue.TryEnqueue(() => progress.Value = args.ProgressPercentage);
        sparkle!.DownloadFinished += Done;
        sparkle.DownloadHadError += Failed;
        sparkle.DownloadedFileIsCorrupt += Corrupt;
        sparkle.DownloadedFileThrewWhileCheckingSignature += Corrupt;
        sparkle.DownloadMadeProgress += Progress;
        try
        {
            var shown = ShowDialog(dialog);
            await sparkle.InitAndBeginDownload(update);
            var completed = await Task.WhenAny(finished.Task, shown);
            if (completed == shown)
            {
                sparkle.CancelFileDownload();
                return;
            }
            dialog.Hide();
            var path = await finished.Task;
            if (path is null) return;
            if (!await window.ConfirmDiscardAll()) return;
            window.Stop();
            await sparkle.InstallUpdate(update, path);
        }
        catch (Exception error)
        {
            dialog.Hide();
            await Message("Update failed", error.Message);
        }
        finally
        {
            sparkle.DownloadFinished -= Done;
            sparkle.DownloadHadError -= Failed;
            sparkle.DownloadedFileIsCorrupt -= Corrupt;
            sparkle.DownloadedFileThrewWhileCheckingSignature -= Corrupt;
            sparkle.DownloadMadeProgress -= Progress;
        }
    }

    private Task Message(string title, string text) => ShowDialog(new ContentDialog
    {
        Title = title, Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
        CloseButtonText = "OK", XamlRoot = window!.Content.XamlRoot,
    });

    private Task<ContentDialogResult> ShowDialog(ContentDialog dialog) => window!.ShowDialog(dialog);
}
