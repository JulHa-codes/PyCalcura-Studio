using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.UI;

namespace PyCalcuraStudio;

// Network Lab, Validation step (NetworkValidationPane.swift): metrics per split, task-specific views (parity and
// residuals, confusion matrix and ROC curves, observed vs predicted over time), learning curves and permutation
// importance from `nn_report`.

/// Horizontal bars with ± std whiskers (permutation importance).
public sealed class NetworkImportanceView : Grid
{
    public IReadOnlyList<(string Name, double Mean, double Std)> Entries { get; private set; } = [];
    private readonly Canvas layer = new() { IsHitTestVisible = false };

    public NetworkImportanceView()
    {
        Children.Add(layer);
        Height = 40;
        SizeChanged += (_, _) => Redraw();
        ActualThemeChanged += (_, _) => Redraw();
        AutomationProperties.SetName(this, "Permutation importance");
    }

    public void Set(IEnumerable<(string Name, double Mean, double Std)> entries)
    {
        Entries = [.. entries.OrderByDescending(entry => entry.Mean)];
        Height = Math.Max(Entries.Count, 1) * 22 + 12;
        AutomationProperties.SetName(this, "Permutation importance: "
                                           + string.Join(", ", Entries.Select(entry => $"{entry.Name} {StudioFormatting.Number(entry.Mean, 3)}")));
        Redraw();
    }

    private void Redraw()
    {
        layer.Children.Clear();
        var muted = Theme.Muted.Color;
        if (Entries.Count == 0)
        {
            Drawing.TextAt(layer, "No importance values", new Point(8, 6), 10.5, muted, mono: true);
            return;
        }
        var width = ActualWidth;
        if (width <= 0) return;
        var labelWidth = Math.Min(Entries.Max(entry => Drawing.Measure(entry.Name, 11).Width), width * 0.3) + 12;
        var maximum = Math.Max(Entries.Max(entry => entry.Mean + entry.Std), 1e-12);
        var barWidth = Math.Max(width - labelWidth - 90, 10);
        var barColor = Theme.WithAlpha(CalcuraPalette.Colors[2], 0.8);
        for (var index = 0; index < Entries.Count; index++)
        {
            var (name, mean, std) = Entries[index];
            var y = 6 + index * 22.0;
            Drawing.TextAt(layer, Drawing.Fit(name, 11, labelWidth - 14), new Point(4, y + 1), 11, Theme.Text.Color);
            var bar = new Rect(labelWidth, y + 3, Math.Max(Math.Max(mean, 0) / maximum * barWidth, 1), 14);
            Drawing.Add(layer, Drawing.RoundedRectangle(bar, 3), barColor);
            if (std > 0)
            {
                var low = labelWidth + Math.Max(mean - std, 0) / maximum * barWidth;
                var high = labelWidth + (mean + std) / maximum * barWidth;
                var whisker = new Microsoft.UI.Xaml.Media.GeometryGroup();
                whisker.Children.Add(Drawing.Lines([new Point(low, y + 10), new Point(high, y + 10)]));
                whisker.Children.Add(Drawing.Lines([new Point(high, y + 6), new Point(high, y + 14)]));
                Drawing.Add(layer, whisker, stroke: muted);
            }
            var text = StudioFormatting.Number(mean, 3) + (std > 0 ? " ± " + StudioFormatting.Number(std, 2) : "");
            Drawing.TextAt(layer, text, new Point(labelWidth + barWidth + 8, y + 2), 10.5, muted, mono: true);
        }
    }
}

public sealed class NetworkValidationPane : Grid
{
    private readonly INetworkPaneHost host;
    /// Called with figure names to create PyCalcura Studio figures (`nn_report` with `figures`).
    public Action<string>? OnFigure { get; set; }
    public JsonObject? Report { get; private set; }
    private readonly TextBlock empty = StudioUI.Label("Train the network to see the validation.", 13, foreground: StudioUI.Muted);
    private readonly TextBlock headline = StudioUI.Label("", 12, mono: true);
    private readonly TextBlock notes = NetworkUI.Label();
    private readonly ComboBox figureMenu = new() { PlaceholderText = "Create Figure", MinWidth = 170, FontSize = 12 };
    private bool fillingMenu;
    public MetricCard TrainCard { get; } = new("Train");
    public MetricCard ValidationCard { get; } = new("Validation");
    public MetricCard TestCard { get; } = new("Test");
    public MetricsTable TargetTable { get; } = new(["Target", "R²", "RMSE", "MAE", "MAPE"]);
    public OptimizerScatterView Parity { get; } = new();
    public OptimizerScatterView Residuals { get; } = new();
    public MatrixHeatView Confusion { get; } = new();
    private readonly StudioSegmented normalize = new("Counts", "Row %");
    public MetricsTable ClassTable { get; } = new(["Class", "Precision", "Recall", "F1", "Support", "AUC"]);
    public TrainingChartView Roc { get; } = new();
    public TrainingChartView Sequence { get; } = new();
    public TrainingChartView Learning { get; } = new();
    public NetworkImportanceView Importance { get; } = new();
    private readonly List<FrameworkElement> regressionViews;
    private readonly List<FrameworkElement> classificationViews;
    private readonly List<FrameworkElement> sequenceViews;
    private readonly List<FrameworkElement> resultViews;

    private static readonly Dictionary<string, string> FigureTitles = new()
    {
        ["learning"] = "Learning Curves", ["parity"] = "Parity Plot", ["residuals"] = "Residuals", ["histogram"] = "Residual Histogram",
        ["confusion"] = "Confusion Matrix", ["roc"] = "ROC Curves", ["pr"] = "Precision–Recall Curves", ["sequence"] = "Sequence Prediction",
        ["importance"] = "Importance",
    };

    private static Theme.Pair Fixed(int index)
    {
        var color = CalcuraPalette.Colors[index % CalcuraPalette.Colors.Length];
        var hex = (uint)(color.R << 16 | color.G << 8 | color.B);
        return new Theme.Pair(hex, hex);
    }

    public NetworkValidationPane(INetworkPaneHost host)
    {
        this.host = host;
        TrainCard.Tint = Theme.Accent;
        ValidationCard.Tint = Fixed(1);
        TestCard.Tint = Fixed(2);
        ToolTipService.SetToolTip(figureMenu, "Create a full PyCalcura Studio figure from the trained network");
        AutomationProperties.SetName(figureMenu, "Create Figure");
        figureMenu.SelectionChanged += (_, _) =>
        {
            if (fillingMenu || figureMenu.SelectedItem is not ComboBoxItem { Tag: string name }) return;
            fillingMenu = true;
            figureMenu.SelectedIndex = -1;
            fillingMenu = false;
            OnFigure?.Invoke(name);
        };
        headline.TextWrapping = TextWrapping.Wrap;
        var headerRow = new Grid { ColumnSpacing = 10 };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerRow.Children.Add(headline);
        SetColumn(figureMenu, 1);
        figureMenu.VerticalAlignment = VerticalAlignment.Top;
        headerRow.Children.Add(figureMenu);
        var header = StudioUI.Column([headerRow, notes], 6);
        var cards = OptimizerRunPane.EqualRow([TrainCard, ValidationCard, TestCard], 10);
        cards.Height = 82;

        Parity.Title = "Observed vs predicted";
        Parity.XLabel = "observed";
        Parity.YLabel = "predicted";
        Parity.IdentityLine = true;
        Residuals.Title = "Residuals";
        Residuals.XLabel = "predicted";
        Residuals.YLabel = "observed − predicted";
        Residuals.ZeroLine = true;
        Parity.Height = 290;
        Residuals.Height = 290;
        TargetTable.Height = 120;
        TargetTable.AccessibilityName = "Metrics per target";
        var targetSection = StudioUI.Section("Per target", StudioGlyphs.Table, TargetTable, padding: 4);
        var scatterRow = NetworkUI.Columns([
            StudioUI.Section("Parity", StudioGlyphs.Target, Parity, padding: 6),
            StudioUI.Section("Residuals", StudioGlyphs.Chart, Residuals, padding: 6),
        ]);
        regressionViews = [targetSection, scatterRow];

        Confusion.RowTitle = "true class";
        Confusion.ColumnTitle = "predicted class";
        Confusion.Height = 320;
        normalize.OnChange = index => Confusion.NormalizeRows = index == 1;
        ClassTable.Height = 180;
        ClassTable.AccessibilityName = "Metrics per class";
        Roc.Title = "ROC curves";
        Roc.XLabel = "false positive rate";
        Roc.YLabel = "true positive rate";
        Roc.EmptyMessage = "No ROC curves";
        Roc.Height = 320;
        var classRow = NetworkUI.Columns([
            StudioUI.Section("Confusion matrix", StudioGlyphs.Grid, Confusion, [normalize], padding: 6),
            StudioUI.Section("ROC", StudioGlyphs.Chart, Roc, padding: 6),
        ]);
        var classSection = StudioUI.Section("Per class", StudioGlyphs.Table, ClassTable, padding: 4);
        classificationViews = [classRow, classSection];

        Sequence.Title = "Observed and predicted (test split)";
        Sequence.XLabel = "sample";
        Sequence.Height = 280;
        var sequenceSection = StudioUI.Section("Over time", NetworkUI.Schedule, Sequence, padding: 6);
        sequenceViews = [sequenceSection];

        Learning.Title = "Learning curves";
        Learning.XLabel = "epoch";
        Learning.LogY = true;
        Learning.BestSeries = "val_loss";
        Learning.Height = 260;
        var learningSection = StudioUI.Section("Learning curves", StudioGlyphs.Chart, Learning, padding: 6);
        var importanceSection = StudioUI.Section("Permutation importance", StudioGlyphs.Weight, Importance);
        var headerSection = StudioUI.Section("Result", StudioGlyphs.Seal, header);
        resultViews = [headerSection, cards, learningSection, importanceSection];

        var (scroll, stack) = NetworkUI.Column();
        empty.Margin = new Thickness(4, 8, 4, 8);
        foreach (var view in new List<FrameworkElement> { empty, headerSection, cards, sequenceSection, targetSection, scatterRow, classRow, classSection,
                                                          learningSection, importanceSection })
        {
            stack.Children.Add(view);
        }
        Children.Add(scroll);
        ActualThemeChanged += (_, _) => notes.Foreground = Theme.Muted.Brush;
        notes.Foreground = Theme.Muted.Brush;
        Show(null);
    }

    /// Whether the confusion matrix holds values (read by the smoke test).
    public bool HasConfusionMatrix => Confusion.Matrix.Count > 0;

    /// Figure names offered for a task.
    public static string[] Figures(string task) => task switch
    {
        "classification" => ["learning", "confusion", "roc", "pr", "importance"],
        "sequence" => ["learning", "sequence", "parity", "residuals", "histogram", "importance"],
        _ => ["learning", "parity", "residuals", "histogram", "importance"],
    };

    public void Show(JsonObject? report)
    {
        Report = report;
        var task = report.Str("task") ?? host.Network.Task;
        var shown = report is not null;
        empty.Visibility = StudioUI.Visible(!shown);
        foreach (var view in resultViews) view.Visibility = StudioUI.Visible(shown);
        foreach (var view in regressionViews) view.Visibility = StudioUI.Visible(shown && task != "classification");
        foreach (var view in classificationViews) view.Visibility = StudioUI.Visible(shown && task == "classification");
        foreach (var view in sequenceViews) view.Visibility = StudioUI.Visible(shown && task == "sequence");
        fillingMenu = true;
        figureMenu.Items.Clear();
        foreach (var name in Figures(task)) figureMenu.Items.Add(new ComboBoxItem { Content = FigureTitles.GetValueOrDefault(name, name), Tag = name });
        figureMenu.SelectedIndex = -1;
        fillingMenu = false;
        figureMenu.IsEnabled = shown;
        if (report is null) return;
        FillHeader(report);
        FillCards(report, task);
        if (task == "classification") FillClassification(report);
        else FillRegression(report);
        if (task == "sequence") FillSequence(report);
        FillLearning(report.Obj("history") ?? []);
        var entries = report.Objects("importance").Select(entry => StudioFormatting.Double(entry["mean"]) is { } mean
                ? ((string Name, double Mean, double Std)?)(Json.AsString(entry["feature"]) ?? entry["feature"]?.ToJsonString() ?? "?", mean,
                                                            StudioFormatting.Double(entry["std"]) ?? 0)
                : null)
            .OfType<(string Name, double Mean, double Std)>();
        Importance.Set(entries);
    }

    private void FillHeader(JsonObject report)
    {
        var status = report.Str("status") ?? "finished";
        var statusText = status switch
        {
            "finished" => "Finished",
            "early_stopped" => "Early stopped",
            "stopped" => "Stopped",
            "failed" => "Failed",
            _ => status,
        };
        var parts = new List<string> { $"Status {statusText}" };
        if (report.Int("epochs") is { } epochs) parts.Add($"{epochs} epochs");
        if (report.Int("best_epoch") is { } best) parts.Add($"best epoch {best}");
        if (report["elapsed"] is { } elapsed) parts.Add(StudioFormatting.Duration(elapsed));
        if (report.Int("total_params") is { } count) parts.Add($"{count} parameters");
        headline.Text = string.Join("  ·  ", parts);
        notes.Text = report.Str("message") ?? "";
        notes.Visibility = StudioUI.Visible(notes.Text.Length > 0);
    }

    private static void FillCards(JsonObject report, string task, MetricCard card, string split)
    {
        if (report.Obj("metrics").Obj(split) is not { } values)
        {
            card.Value = StudioFormatting.Missing;
            card.Subtitle = split == "test" ? "no test split" : "no data";
            return;
        }
        if (task == "classification")
        {
            card.Value = StudioFormatting.Percent(values["accuracy"]);
            card.Subtitle = $"accuracy · F1 {StudioFormatting.Number(values["f1"], 3)}"
                            + (StudioFormatting.Double(values["auc"]) is not null ? $" · AUC {StudioFormatting.Number(values["auc"], 3)}" : "")
                            + $" · loss {StudioFormatting.Number(values["loss"], 3)}";
        }
        else
        {
            card.Value = StudioFormatting.Number(values["r2"], 4);
            card.Subtitle = $"R² · RMSE {StudioFormatting.Number(values["rmse"], 3)} · MAE {StudioFormatting.Number(values["mae"], 3)}";
        }
    }

    private void FillCards(JsonObject report, string task)
    {
        FillCards(report, task, TrainCard, "train");
        FillCards(report, task, ValidationCard, "validation");
        FillCards(report, task, TestCard, "test");
    }

    private void FillRegression(JsonObject report)
    {
        TargetTable.SetRows(report.Objects("per_target").Select(entry => (IReadOnlyList<string>)
        [
            Json.AsString(entry["name"]) ?? "", StudioFormatting.Number(entry["r2"]), StudioFormatting.Number(entry["rmse"]),
            StudioFormatting.Number(entry["mae"]), StudioFormatting.Percent(entry["mape"]),
        ]));
        var series = report.Obj("series");
        var observed = (series.Arr("observed") ?? []).Select(value => StudioFormatting.Double(value) ?? double.NaN).ToList();
        var predicted = (series.Arr("predicted") ?? []).Select(value => StudioFormatting.Double(value) ?? double.NaN).ToList();
        var pairs = observed.Zip(predicted).Where(pair => double.IsFinite(pair.First) && double.IsFinite(pair.Second)).ToList();
        Parity.Set([.. pairs.Select(pair => pair.First)], [.. pairs.Select(pair => pair.Second)]);
        Residuals.Set([.. pairs.Select(pair => pair.Second)], [.. pairs.Select(pair => pair.First - pair.Second)]);
    }

    private static string LabelText(JsonNode? value) => Json.AsString(value) ?? StudioFormatting.Number(value);

    private void FillClassification(JsonObject report)
    {
        if (report.Obj("confusion") is { } matrix)
        {
            var labels = matrix.Arr("labels")?.Select(LabelText).ToList();
            Confusion.Set(matrix["matrix"], labels, labels);
        }
        else
        {
            Confusion.Set([]);
            Confusion.EmptyMessage = "No confusion matrix (multi-label task)";
        }
        ClassTable.SetRows(report.Objects("per_class").Select(entry => (IReadOnlyList<string>)
        [
            LabelText(entry["label"]), StudioFormatting.Number(entry["precision"], 3), StudioFormatting.Number(entry["recall"], 3),
            StudioFormatting.Number(entry["f1"], 3), StudioFormatting.Number(entry["support"]), StudioFormatting.Number(entry["auc"], 3),
        ]));
        Roc.Reset();
        var curves = report.Obj("curves").Obj("roc") ?? [];
        Roc.AddSeries("chance", themed: Theme.Muted, dashed: true);
        Roc.SetSeries("chance", [0, 1], [0, 1], Theme.Muted, dashed: true);
        var index = 0;
        foreach (var label in curves.Select(pair => pair.Key).Order(StringComparer.Ordinal))
        {
            if (curves[label] is not JsonObject curve) continue;
            var fpr = (curve.Arr("fpr") ?? []).Select(StudioFormatting.Double).OfType<double>().ToList();
            var tpr = (curve.Arr("tpr") ?? []).Select(StudioFormatting.Double).ToList();
            Roc.AddSeries(label, color: CalcuraPalette.Colors[index % CalcuraPalette.Colors.Length]);
            Roc.SetSeries(label, fpr, tpr);
            index += 1;
        }
    }

    private void FillSequence(JsonObject report)
    {
        var series = report.Obj("series");
        var observed = (series.Arr("observed") ?? []).Select(StudioFormatting.Double).ToList();
        var predicted = (series.Arr("predicted") ?? []).Select(StudioFormatting.Double).ToList();
        Sequence.Reset();
        Sequence.AddSeries("observed", color: CalcuraPalette.Colors[0]);
        Sequence.SetSeries("observed", [.. Enumerable.Range(0, observed.Count).Select(value => (double)value)], observed);
        Sequence.AddSeries("predicted", color: CalcuraPalette.Colors[1]);
        Sequence.SetSeries("predicted", [.. Enumerable.Range(0, predicted.Count).Select(value => (double)value)], predicted);
    }

    private void FillLearning(JsonObject history)
    {
        Learning.Reset();
        var epochs = (history.Arr("epoch") ?? []).Select(StudioFormatting.Double).OfType<double>().ToList();
        List<double?> Values(string key) => [.. (history.Arr(key) ?? []).Select(StudioFormatting.Double)];
        Learning.AddSeries("loss", color: CalcuraPalette.Colors[0]);
        Learning.SetSeries("loss", epochs, Values("loss"));
        Learning.AddSeries("val_loss", color: CalcuraPalette.Colors[1], dashed: true);
        Learning.SetSeries("val_loss", epochs, Values("val_loss"), dashed: true);
    }

    /// Text of the figure titles (for tests and accessibility).
    public IReadOnlyList<string> FigureItems => [.. figureMenu.Items.OfType<ComboBoxItem>().Select(item => item.Content?.ToString() ?? "")];
}
