using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace PyCalcuraStudio;

/// Function reference: a search field and the matching entries (signature, description, example) from `help`.
public sealed class HelpWindow : Window
{
    private readonly IdeRequest request;
    private readonly TextBox field = new() { PlaceholderText = "Search functions" };
    private readonly RichTextBlock content = new() { IsTextSelectionEnabled = true, TextWrapping = TextWrapping.Wrap };
    private readonly ScrollViewer scroll;
    private readonly DispatcherTimer debounce = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private int generation;

    public HelpWindow(IdeRequest request, Action onClose)
    {
        this.request = request;
        WindowSupport.Prepare(this, "Function Reference", 660, 530, 365, 230);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(field, "Search functions");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(content, "Function reference results");
        scroll = new ScrollViewer { Content = content, Padding = new Thickness(16, 4, 16, 16) };
        var root = new Grid { RowSpacing = 8, Padding = new Thickness(0, 12, 0, 0) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        field.Margin = new Thickness(12, 0, 12, 0);
        root.Children.Add(field);
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        Content = root;
        field.TextChanged += (_, _) =>
        {
            debounce.Stop();
            debounce.Start();
        };
        field.KeyDown += (_, e) =>
        {
            if (e.Key != Windows.System.VirtualKey.Enter) return;
            Search();
            e.Handled = true;
        };
        debounce.Tick += (_, _) => Search();
        Activated += (_, _) => field.Focus(FocusState.Programmatic);
        Closed += (_, _) =>
        {
            debounce.Stop();
            onClose();
        };
    }

    public async void Search()
    {
        debounce.Stop();
        var current = ++generation;
        var reply = await request("help", new JsonObject { ["query"] = field.Text });
        if (current != generation) return;
        if (reply.Ok) Display(reply.Result.Objects("entries").ToList());
        else Show(reply.Message);
    }

    private void Show(string text)
    {
        content.Blocks.Clear();
        var paragraph = new Paragraph();
        paragraph.Inlines.Add(new Run { Text = text });
        content.Blocks.Add(paragraph);
    }

    private void Display(List<JsonObject> entries)
    {
        if (entries.Count == 0)
        {
            Show("No matching functions.");
            return;
        }
        content.Blocks.Clear();
        var mono = new FontFamily("Cascadia Mono, Consolas");
        foreach (var entry in entries)
        {
            if (entry.Str("name") is not { } name) continue;
            var paragraph = new Paragraph { Margin = new Thickness(0, 0, 0, 14) };
            paragraph.Inlines.Add(new Run
            {
                Text = entry.Str("signature") ?? name, FontFamily = mono, FontSize = 13, FontWeight = FontWeights.SemiBold,
            });
            if (entry.Str("description") is { Length: > 0 } description)
            {
                paragraph.Inlines.Add(new LineBreak());
                paragraph.Inlines.Add(new Run { Text = description, FontSize = 13 });
            }
            if (entry.Str("example") is { Length: > 0 } example)
            {
                paragraph.Inlines.Add(new LineBreak());
                paragraph.Inlines.Add(new Run
                {
                    Text = example, FontFamily = mono, FontSize = 12, Foreground = Theme.Resource("StudioMutedBrush"),
                });
            }
            content.Blocks.Add(paragraph);
        }
        scroll.ChangeView(null, 0, null, true);
    }
}
