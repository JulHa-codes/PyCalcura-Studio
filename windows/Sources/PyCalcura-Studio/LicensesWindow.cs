using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace PyCalcuraStudio;

/// License notices shown in the About dialog and the third-party license window.
public static class LegalNotices
{
    public const string Summary =
        "PyCalcura Studio is licensed under the BSD 3-Clause License. It bundles CPython 3.13 (PSF License 2.0) with "
        + "OpenSSL (Apache License 2.0), bzip2, liblzma, libffi, mpdecimal, SQLite, expat, zlib and Tcl/Tk, as well as "
        + "NumPy, SciPy, SymPy, mpmath, Matplotlib, Pillow and their dependencies under BSD, MIT, PSF, Apache 2.0 and "
        + "similar licenses. NumPy and SciPy include OpenBLAS (BSD 3-Clause) with the GCC runtime libraries libgfortran "
        + "and libgcc (GPL-3.0 with GCC Runtime Library Exception) and the Microsoft Visual C++ runtime. Portions of this "
        + "software are copyright © The FreeType Project (freetype.org). This software is based in part on the work "
        + "of the Independent JPEG Group.";

    public const string Application =
        "The Windows app contains the .NET runtime (MIT License), the Windows App SDK and the Windows SDK projection "
        + "(Microsoft Software License Terms), WebView2 (BSD-style license of Microsoft), C#/WinRT (MIT License) and the "
        + "WinUIEdit editor control with Scintilla and Lexilla (HPND-style licenses).";

    /// Only builds with an update feed contain a working updater.
    public const string UpdaterNotice =
        "Update checks use NetSparkle (MIT License) with Chaos.NaCl (MIT License) for Ed25519 signatures.";

    public const string Pointer = "Full license texts: Help → Third-Party Licenses…";

    public static IEnumerable<string> Paragraphs()
    {
        yield return Summary;
        yield return Application;
        if (Updater.Shared.IsAvailable) yield return UpdaterNotice;
        yield return Pointer;
    }
}

/// Shows PyCalcura Studio's license, the third-party notices and every license text next to the app in `Third-Party`.
public sealed class LicensesWindow : Window
{
    private readonly TextBox text = new()
    {
        IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
        FontFamily = new FontFamily("Cascadia Mono, Consolas"), FontSize = 12, Text = "Loading license texts…",
    };
    private readonly TextBox find = new() { PlaceholderText = "Find", Width = 240 };

    public LicensesWindow(Action onClose)
    {
        WindowSupport.Prepare(this, "Third-Party Licenses", 720, 600, 420, 260);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(text, "License texts");
        ScrollViewer.SetVerticalScrollBarVisibility(text, ScrollBarVisibility.Auto);
        var root = new Grid { RowSpacing = 8, Padding = new Thickness(0, 10, 0, 0) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        find.HorizontalAlignment = HorizontalAlignment.Right;
        find.Margin = new Thickness(12, 0, 12, 0);
        find.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            FindNext();
            e.Handled = true;
        };
        root.Children.Add(find);
        Grid.SetRow(text, 1);
        root.Children.Add(text);
        Content = root;
        Closed += (_, _) => onClose();
        var folder = AppContext.BaseDirectory;
        _ = Task.Run(() => Collect(folder)).ContinueWith(task =>
        {
            if (task.IsCompletedSuccessfully) DispatcherQueue.TryEnqueue(() => text.Text = task.Result);
        }, TaskScheduler.Default);
    }

    private void FindNext()
    {
        if (find.Text.Length == 0) return;
        var start = text.SelectionStart + Math.Max(text.SelectionLength, 0);
        var index = text.Text.IndexOf(find.Text, start, StringComparison.CurrentCultureIgnoreCase);
        if (index < 0) index = text.Text.IndexOf(find.Text, StringComparison.CurrentCultureIgnoreCase);
        if (index < 0) return;
        text.Focus(FocusState.Programmatic);
        text.Select(index, find.Text.Length);
    }

    /// LICENSE, THIRD-PARTY-NOTICES.md, then the files below Third-Party.
    private static string Collect(string folder)
    {
        var result = new StringBuilder();
        void Section(string title, string body) =>
            result.Append(title).Append("\r\n").Append(new string('=', Math.Min(title.Length, 80))).Append("\r\n")
                  .Append(body.Trim().ReplaceLineEndings("\r\n")).Append("\r\n\r\n\r\n");
        foreach (var name in new[] { "LICENSE", "THIRD-PARTY-NOTICES.md" })
        {
            var path = Path.Combine(folder, name);
            if (File.Exists(path)) Section(name == "LICENSE" ? "PyCalcura Studio (BSD 3-Clause License)" : "Third-party notices",
                                           File.ReadAllText(path));
        }
        var root = Path.Combine(folder, "Third-Party");
        var files = Directory.Exists(root)
            ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(NaturalComparer.Instance).ToList()
            : [];
        foreach (var file in files)
        {
            Section(Path.GetRelativePath(root, file).Replace('\\', '/'), File.ReadAllText(file, Encoding.UTF8));
        }
        if (files.Count == 0)
        {
            Section("Third-Party", "The license files are added to the app folder by the release build. "
                                   + "See THIRD-PARTY-NOTICES.md in the source tree.");
        }
        return result.ToString();
    }
}
