using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace PyCalcuraStudio;

// Network Lab panes (NetworkPanes.swift): Data, Training and Progress (the Architecture and Validation panes have their
// own files).

/// What the panes need from the window.
public interface INetworkPaneHost
{
    NetworkDocument Network { get; }
    NetworkCheck? Check { get; }
    IReadOnlyList<WorkspaceVariable> WorkspaceVariables { get; }
    /// Applies an undoable change to the document (marks it edited and schedules a check).
    void Edit(string actionName, Action<NetworkDocument> body);
    void StopTraining();
}

// MARK: - Layout helpers

public static class NetworkUI
{
    public const string Inputs = "";
    public const string Target = "";
    public const string Layout = "";
    public const string Split = "";
    public const string Normalize = "";
    public const string Summary = "";
    public const string Speed = "";
    public const string Schedule = "";
    public const string Stopping = "";
    public const string Numbers = "";
    public const string Cost = "";
    public const string Run = "";

    /// Vertical scrolling column filling the width.
    public static (ScrollViewer Scroll, StackPanel Stack) Column() => StudioUI.ScrollingColumn();

    /// Equal-width or (with `widths`) fixed-width columns side by side, aligned at the top.
    public static Grid Columns(IReadOnlyList<FrameworkElement> views, double spacing = 12, IReadOnlyList<GridLength>? widths = null)
    {
        var grid = new Grid { ColumnSpacing = spacing };
        for (var index = 0; index < views.Count; index++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = widths?[index] ?? new GridLength(1, GridUnitType.Star) });
            views[index].VerticalAlignment = VerticalAlignment.Top;
            Grid.SetColumn(views[index], index);
            grid.Children.Add(views[index]);
        }
        return grid;
    }

    public static TextBlock Label(string text = "", double size = 11.5, bool mono = false) => new()
    {
        Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = mono ? StudioUI.Mono : new FontFamily("Segoe UI Variable Text, Segoe UI"),
    };

    public static JsonObject Choice(string name, string label, IEnumerable<string> choices, string value, string help) => new()
    {
        ["name"] = name, ["kind"] = "choice", ["label"] = label, ["choices"] = new JsonArray([.. choices.Select(choice => (JsonNode?)choice)]),
        ["default"] = value, ["help"] = help,
    };

    public static JsonObject Int(string name, string label, int value, int? min = null, int? max = null, string help = "")
    {
        var entry = new JsonObject { ["name"] = name, ["kind"] = "int", ["label"] = label, ["default"] = value, ["help"] = help };
        if (min is { } low) entry["min"] = low;
        if (max is { } high) entry["max"] = high;
        return entry;
    }

    public static JsonObject Float(string name, string label, double? value, double? min = null, double? max = null, string help = "")
    {
        var entry = new JsonObject { ["name"] = name, ["kind"] = "float", ["label"] = label, ["default"] = StudioJson.Number(value), ["help"] = help };
        if (min is { } low) entry["min"] = low;
        if (max is { } high) entry["max"] = high;
        return entry;
    }

    public static JsonObject Bool(string name, string label, bool value, string help) =>
        new() { ["name"] = name, ["kind"] = "bool", ["label"] = label, ["default"] = value, ["help"] = help };

    public static string DiagnosticsText(IEnumerable<NetworkCheck.Diagnostic> items) => string.Join("\n", items.Select(item => "⚠ " + item.Message));
}

// MARK: - Data pane

public sealed class NetworkDataPane : Grid
{
    private readonly INetworkPaneHost host;
    public WorkspaceVariablePicker Inputs { get; } = new(WorkspaceVariablePicker.PickMode.Multiple, numericOnly: true);
    public WorkspaceVariablePicker Targets { get; } = new(WorkspaceVariablePicker.PickMode.Multiple, numericOnly: true);
    private readonly NetworkFormSlot layoutForm = new(118);
    private readonly NetworkFormSlot splitForm = new(118);
    private readonly NetworkFormSlot normalizeForm = new(118);
    private readonly TextBlock summary = NetworkUI.Label("", 11, mono: true);
    private readonly TextBlock problems = NetworkUI.Label();
    private readonly TextBlock targetHint = NetworkUI.Label();

    public NetworkDataPane(INetworkPaneHost host)
    {
        this.host = host;
        Inputs.OnChange = names => host.Edit("Change Inputs", document => document.SetValue(names, "data.inputs"));
        Targets.OnChange = names => host.Edit("Change Targets", document => document.SetValue(names, "data.targets"));
        AutomationProperties.SetName(Inputs, "Input variables");
        AutomationProperties.SetName(Targets, "Target variables");
        layoutForm.OnChange = (name, value) =>
        {
            var path = name is "length" or "horizon" or "stride" or "mode" ? $"data.window.{name}" : $"data.{name}";
            host.Edit("Change Layout", document => document.SetValue(value, path));
            if (name == "layout") Refresh();
        };
        splitForm.OnChange = (name, value) =>
        {
            var stored = name == "method" && Json.AsString(value) == "auto" ? null : value;
            host.Edit("Change Split", document => document.SetValue(stored, $"data.split.{name}"));
        };
        normalizeForm.OnChange = (name, value) => host.Edit("Change Normalization", document => document.SetValue(value, $"data.normalize.{name}"));
        Inputs.Height = 190;
        Targets.Height = 190;
        var targetBox = StudioUI.Column([Targets, targetHint], 6);
        var left = StudioUI.Column([
            StudioUI.Section("Inputs", NetworkUI.Inputs, Inputs, padding: 6),
            StudioUI.Section("Targets", NetworkUI.Target, targetBox, padding: 6),
        ], 12);
        var summaryBox = StudioUI.Column([summary, problems], 8);
        var right = StudioUI.Column([
            StudioUI.Section("Layout", NetworkUI.Layout, layoutForm),
            StudioUI.Section("Split", NetworkUI.Split, splitForm),
            StudioUI.Section("Normalization", NetworkUI.Normalize, normalizeForm),
            StudioUI.Section("Summary", NetworkUI.Summary, summaryBox),
        ], 12);
        var (scroll, stack) = NetworkUI.Column();
        stack.Children.Add(NetworkUI.Columns([left, right], 12, [new GridLength(1, GridUnitType.Star), new GridLength(360)]));
        Children.Add(scroll);
        ActualThemeChanged += (_, _) => ApplyColors();
        ApplyColors();
        Refresh();
    }

    private void ApplyColors()
    {
        summary.Foreground = Theme.Text.Brush;
        problems.Foreground = Theme.Danger.Brush;
        targetHint.Foreground = Theme.Muted.Brush;
    }

    /// Re-reads the document (after edits from elsewhere, undo or loading).
    public void Refresh()
    {
        var document = host.Network;
        var data = document.Data;
        var classification = document.Task == "classification";
        Targets.Filter = classification
            ? variable => StudioFormatting.IsNumeric(variable) || variable.Type.ToLowerInvariant().Contains("str")
                          || variable.Type.ToLowerInvariant().Contains("categor")
            : null;
        targetHint.Text = classification ? "Labels may be numbers, text or categorical values, or a one-hot matrix (N × K)."
            : document.Task == "sequence" ? "Numeric time series (T,) or (T, K); with sliding windows the target is taken horizon steps after each window."
            : "Numeric targets (N,) or (N, K).";
        Inputs.SetSelection(document.Inputs);
        Targets.SetSelection(document.Targets);
        var layout = data.Str("layout") ?? "table";
        var schema = new List<JsonObject>
        {
            NetworkUI.Choice("layout", "Layout", ["table", "windows", "sequences"], layout,
                             "table: one sample per row; windows: sliding windows cut from time series; sequences: one input array of shape (N, T, F)."),
        };
        if (layout == "windows")
        {
            schema.Add(NetworkUI.Int("length", "Window length", 20, 1, help: "Time steps per window."));
            schema.Add(NetworkUI.Int("horizon", "Horizon", 1, 0, help: "Steps between the window end and the target."));
            schema.Add(NetworkUI.Int("stride", "Stride", 1, 1, help: "Steps between the starts of two windows."));
            schema.Add(NetworkUI.Choice("mode", "Targets", ["many_to_one", "many_to_many"], "many_to_one",
                                        "many_to_one: one target per window; many_to_many: a target for every step."));
        }
        schema.Add(NetworkUI.Choice("source", "Data source", ["file", "workspace"], "file",
                                    "file: the selected variables are stored next to the scripts on Save, so they run anywhere; workspace: the scripts read them from the session."));
        var values = NetworkFormSlot.Values(data.Obj("window"));
        values["layout"] = layout;
        values["source"] = data["source"]?.DeepClone() ?? "file";
        layoutForm.Show(schema, values);
        var split = data.Obj("split");
        List<string> methods = ["auto", "random", "chronological", .. classification ? new[] { "stratified" } : []];
        var method = split.Str("method") ?? "auto";
        var splitValues = NetworkFormSlot.Values(split);
        splitValues["method"] = methods.Contains(method) ? method : "auto";
        splitForm.Show([
            NetworkUI.Choice("method", "Method", methods, method, "auto: chronological for windows, stratified for classification, random otherwise."),
            NetworkUI.Float("validation", "Validation", 0.15, 0, 0.9, "Fraction of samples for validation."),
            NetworkUI.Float("test", "Test", 0.15, 0, 0.9, "Fraction of samples kept for the final test."),
            NetworkUI.Int("seed", "Seed", 0, 0, help: "Seed of the random split."),
        ], splitValues);
        normalizeForm.Show([
            NetworkUI.Choice("inputs", "Inputs", ["standard", "minmax", "none"], "standard", "Scaling of the inputs, fitted on the training split."),
            NetworkUI.Choice("targets", "Targets", ["standard", "minmax", "none"], "standard", "Scaling of numeric targets (regression and sequence tasks)."),
        ], NetworkFormSlot.Values(data.Obj("normalize")));
        Update(host.WorkspaceVariables);
        UpdateSummary();
    }

    public void Update(IReadOnlyList<WorkspaceVariable> variables)
    {
        Inputs.Update(variables);
        Targets.Update(variables);
    }

    public void UpdateSummary()
    {
        var document = host.Network;
        var lines = new List<string>();
        var names = host.WorkspaceVariables.Select(variable => variable.Name).ToHashSet();
        var missing = document.Inputs.Concat(document.Targets).Where(name => !names.Contains(name)).ToList();
        if (host.Check is { } check)
        {
            var data = check.Data;
            if (data.Obj("samples") is { } split)
            {
                var parts = new[] { "train", "validation", "test" }.Where(key => split.Int(key) is not null).Select(key => $"{key} {split.Int(key)}");
                var total = split["total"] is { } value ? NetworkCheck.Describe(value) : "?";
                lines.Add($"Samples        {total} ({string.Join(" · ", parts)})");
            }
            else if (data["samples"] is { } samples)
            {
                lines.Add($"Samples        {NetworkCheck.Describe(samples)}");
            }
            if (data.Arr("inputs") is { Count: > 0 } inputs) lines.Add($"Inputs         {NetworkCheck.Describe(inputs)}");
            if (data.Arr("targets") is { Count: > 0 } targets) lines.Add($"Targets        {NetworkCheck.Describe(targets)}");
            if (data.Arr("input_shape") is { } shape) lines.Add($"Sample shape   {NetworkCheck.Describe(shape)}");
            if (data.Int("output_size") is { } size) lines.Add($"Outputs        {size}");
            if (check.Classes is { } classes)
            {
                lines.Add($"Classes        {classes.Count}: {string.Join(", ", classes.Take(8))}{(classes.Count > 8 ? ", …" : "")}");
            }
        }
        if (lines.Count == 0) lines.Add("Choose input and target variables from the workspace.");
        summary.Text = string.Join("\n", lines);
        var issues = host.Check?.DiagnosticsFor("data").Select(item => "⚠ " + item.Message).ToList() ?? [];
        if (missing.Count > 0) issues.Add("⚠ Not in the workspace: " + string.Join(", ", missing));
        problems.Text = string.Join("\n", issues);
        problems.Visibility = StudioUI.Visible(issues.Count > 0);
    }
}

// MARK: - Training pane

public sealed class NetworkTrainingPane : Grid
{
    private readonly INetworkPaneHost host;
    public NetworkFormSlot OptimizerForm { get; } = new(130);
    public NetworkFormSlot ScheduleForm { get; } = new(130);
    public NetworkFormSlot StoppingForm { get; } = new(130);
    public NetworkFormSlot NumericsForm { get; } = new(130);
    private readonly TextBlock cost = NetworkUI.Label("", 11, mono: true);
    private readonly TextBlock warning = NetworkUI.Label();
    private readonly TextBlock problems = NetworkUI.Label();

    public NetworkTrainingPane(INetworkPaneHost host)
    {
        this.host = host;
        OptimizerForm.OnChange = (name, value) =>
        {
            host.Edit($"Change {(name == "learning_rate" ? "Learning Rate" : "Training Option")}", document => document.SetValue(value, $"training.{name}"));
            UpdateCost();
        };
        ScheduleForm.OnChange = (name, value) =>
        {
            host.Edit("Change Schedule", document => document.SetValue(value, $"training.schedule.{name}"));
            if (name == "type") Refresh();
        };
        StoppingForm.OnChange = (name, value) => host.Edit("Change Early Stopping", document => document.SetValue(value, $"training.early_stopping.{name}"));
        NumericsForm.OnChange = (name, value) => host.Edit("Change Training Option", document => document.SetValue(value, $"training.{name}"));
        var costBox = StudioUI.Column([cost, warning, problems], 8);
        var left = StudioUI.Column([
            StudioUI.Section("Optimizer", NetworkUI.Speed, OptimizerForm),
            StudioUI.Section("Learning rate schedule", NetworkUI.Schedule, ScheduleForm),
        ], 12);
        var right = StudioUI.Column([
            StudioUI.Section("Early stopping", NetworkUI.Stopping, StoppingForm),
            StudioUI.Section("Numerics", NetworkUI.Numbers, NumericsForm),
            StudioUI.Section("Estimated cost", NetworkUI.Cost, costBox),
        ], 12);
        var (scroll, stack) = NetworkUI.Column();
        stack.Children.Add(NetworkUI.Columns([left, right]));
        Children.Add(scroll);
        ActualThemeChanged += (_, _) => ApplyColors();
        ApplyColors();
        Refresh();
    }

    private void ApplyColors()
    {
        cost.Foreground = Theme.Text.Brush;
        warning.Foreground = Theme.Amber.Brush;
        problems.Foreground = Theme.Danger.Brush;
    }

    public void Refresh()
    {
        var document = host.Network;
        var training = document.Training;
        var catalog = document.Catalog;
        OptimizerForm.Show([
            NetworkUI.Choice("optimizer", "Optimizer", catalog.Optimizers, "adam",
                             "adam/adamw: adaptive moments; sgd: stochastic gradient descent with momentum; rmsprop: running RMS scaling; "
                             + "lbfgs: full-batch quasi-Newton (small networks)."),
            NetworkUI.Float("learning_rate", "Learning rate", 0.001, 1e-12, help: "Initial step size."),
            NetworkUI.Int("epochs", "Epochs", 200, 1, 1_000_000, "Maximum number of passes over the training data."),
            NetworkUI.Int("batch_size", "Batch size", 32, 1, help: "Samples per gradient step (ignored by lbfgs)."),
            NetworkUI.Float("momentum", "Momentum", 0.9, 0, 0.999, "Momentum of sgd and rmsprop."),
            NetworkUI.Float("weight_decay", "Weight decay", 0.0, 0, help: "Decoupled weight decay (adamw) or L2 term."),
        ], NetworkFormSlot.Values(training));
        var schedule = training.Obj("schedule");
        var type = schedule.Str("type") ?? "constant";
        var scheduleSchema = new List<JsonObject>
        {
            NetworkUI.Choice("type", "Schedule", catalog.Schedules, "constant",
                             "constant; step: multiply by factor every step epochs; exponential: multiply by factor every epoch; cosine: decay "
                             + "to the minimum; plateau: reduce when the validation loss stalls."),
        };
        if (type == "step") scheduleSchema.Add(NetworkUI.Int("step", "Every (epochs)", 50, 1, help: "Epochs between reductions."));
        if (type is "step" or "exponential" or "plateau") scheduleSchema.Add(NetworkUI.Float("factor", "Factor", 0.5, 1e-9, 1, "Multiplier applied at each reduction."));
        if (type == "plateau") scheduleSchema.Add(NetworkUI.Int("patience", "Patience", 5, 0, help: "Epochs without improvement before a reduction."));
        if (type is "cosine" or "plateau" or "step" or "exponential") scheduleSchema.Add(NetworkUI.Float("min_lr", "Minimum rate", 1e-6, 0, help: "Lower limit of the learning rate."));
        ScheduleForm.Show(scheduleSchema, NetworkFormSlot.Values(schedule));
        StoppingForm.Show([
            NetworkUI.Bool("enabled", "Enabled", true, "End training when the monitored value stops improving."),
            NetworkUI.Choice("monitor", "Monitor", ["val_loss", "loss", "val_metric", "metric"], "val_loss",
                             "Value watched for improvement (metric: R² or accuracy, higher is better)."),
            NetworkUI.Int("patience", "Patience", 20, 0, help: "Epochs without improvement before stopping."),
            NetworkUI.Float("min_delta", "Minimum change", 0.0, 0, help: "Smallest change that counts as improvement."),
            NetworkUI.Bool("restore_best", "Restore best", true, "Load the weights of the best epoch at the end."),
        ], NetworkFormSlot.Values(training.Obj("early_stopping")));
        NumericsForm.Show([
            NetworkUI.Float("clip_norm", "Gradient clipping", null, 1e-12, help: "Rescale gradients whose norm exceeds this value; empty: no clipping."),
            NetworkUI.Int("seed", "Seed", 0, 0, help: "Seed of weight initialization and batch order."),
            NetworkUI.Choice("dtype", "Precision", ["float32", "float64"], "float32", "float32 is faster; float64 is more accurate."),
        ], NetworkFormSlot.Values(training));
        UpdateCost();
    }

    public void UpdateCost()
    {
        var document = host.Network;
        problems.Text = NetworkUI.DiagnosticsText(host.Check?.DiagnosticsFor("training") ?? []);
        problems.Visibility = StudioUI.Visible(problems.Text.Length > 0);
        if (host.Check is not { } check)
        {
            cost.Text = "The estimate appears after the network is checked.";
            warning.Visibility = Visibility.Collapsed;
            return;
        }
        var epochs = document.Training.Int("epochs") ?? 200;
        var lines = new List<string>
        {
            $"Parameters        {check.TotalParams}",
            $"Per sample        {NetworkCheck.FlopsText(check.FlopsPerSample)} operations",
        };
        var recurrent = document.Nodes.Any(node => node.Type is "LSTM" or "GRU" or "SimpleRNN" or "MultiHeadAttention");
        var heavy = false;
        if (check.Samples is { } samples && samples > 0)
        {
            // Forward plus backward pass ≈ 3 × forward operations.
            var perEpoch = 3 * check.FlopsPerSample * samples;
            lines.Add($"Training samples  {samples}");
            lines.Add($"Per epoch         {NetworkCheck.FlopsText(perEpoch)} operations");
            lines.Add($"All epochs        {NetworkCheck.FlopsText(perEpoch * epochs)} operations (at most)");
            heavy = perEpoch * epochs > (recurrent ? 2e11 : 2e12);
        }
        cost.Text = string.Join("\n", lines);
        warning.Text = heavy
            ? $"⚠ This is a heavy model for NumPy training{(recurrent ? " (recurrent layers step through time in Python)" : "")}. "
              + "Consider fewer units, shorter windows or fewer epochs."
            : "";
        warning.Visibility = StudioUI.Visible(heavy);
    }
}

// MARK: - Progress pane

public sealed class NetworkProgressPane : Grid
{
    public enum TrainingStatus { Idle, Running, Finished, EarlyStopped, Stopped, Failed }

    public static string Text(TrainingStatus status) => status switch
    {
        TrainingStatus.Running => "Running",
        TrainingStatus.Finished => "Finished",
        TrainingStatus.EarlyStopped => "Early stopped",
        TrainingStatus.Stopped => "Stopped",
        TrainingStatus.Failed => "Failed",
        _ => "Not trained yet",
    };

    private readonly INetworkPaneHost host;
    public TrainingStatus Status { get; private set; } = TrainingStatus.Idle;
    public TrainingChartView LossChart { get; } = new();
    public TrainingChartView MetricChart { get; } = new();
    public TrainingChartView RateChart { get; } = new();
    private readonly StudioStatusDot dot = new();
    private readonly TextBlock statusLabel = StudioUI.Label(Text(TrainingStatus.Idle), 14, FontWeights.SemiBold);
    private readonly TextBlock detail = StudioUI.Label("", 11.5, foreground: StudioUI.Muted);
    private readonly ProgressBar epochBar = new() { Minimum = 0, Maximum = 1, Height = 6 };
    private readonly ProgressBar batchBar = new() { Minimum = 0, Maximum = 1, Height = 3 };
    private readonly TextBlock epochLabel = StudioUI.Label("", 11.5, FontWeights.Medium, mono: true);
    private readonly TextBlock timeLabel = StudioUI.Label("", 11.5, foreground: StudioUI.Muted, mono: true);
    private readonly TextBlock message = NetworkUI.Label();
    private readonly Button stop;
    private readonly CheckBox logToggle = new() { Content = "Log scale", MinWidth = 0, FontSize = 12, IsChecked = true };
    public MetricCard LossCard { get; } = new("Loss", tint: Theme.Accent);
    public MetricCard ValLossCard { get; } = new("Validation loss");
    public MetricCard MetricCardView { get; } = new("Metric");
    public MetricCard RateCard { get; } = new("Learning rate");
    private int total;
    /// Epochs whose metrics arrived in the events of the current run.
    private readonly HashSet<int> epochs = [];
    private int lastStep;

    private static Windows.UI.Color Palette(int index) => CalcuraPalette.Colors[index % CalcuraPalette.Colors.Length];

    public NetworkProgressPane(INetworkPaneHost host)
    {
        this.host = host;
        LossCard.Tint = Theme.Accent;
        stop = StudioUI.Button("Stop", StudioGlyphs.Stop, () => host.StopTraining(), tip: "Stop training (Ctrl+.)");
        stop.IsEnabled = false;
        AutomationProperties.SetName(epochBar, "Epoch progress");
        AutomationProperties.SetName(batchBar, "Batch progress");
        dot.Color = Theme.Muted;
        var titles = StudioUI.Column([statusLabel, detail], 1);
        var head = new Grid { ColumnSpacing = 10 };
        foreach (var width in new[] { GridLength.Auto, new GridLength(1, GridUnitType.Star), GridLength.Auto, GridLength.Auto })
        {
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        }
        FrameworkElement[] headViews = [dot, titles, timeLabel, stop];
        for (var index = 0; index < headViews.Length; index++)
        {
            SetColumn(headViews[index], index);
            headViews[index].VerticalAlignment = VerticalAlignment.Center;
            head.Children.Add(headViews[index]);
        }
        var statusBox = StudioUI.Column([head, epochLabel, epochBar, batchBar, message], 6);
        var cards = OptimizerRunPane.EqualRow([LossCard, ValLossCard, MetricCardView, RateCard], 10);
        cards.Height = 76;

        LossChart.Title = "Loss";
        LossChart.XLabel = "epoch";
        LossChart.AddSeries("loss", color: Palette(0), width: 1.8);
        LossChart.AddSeries("val_loss", color: Palette(1), dashed: true, width: 1.8);
        LossChart.BestSeries = "val_loss";
        LossChart.EmptyMessage = "Train the network to see the loss";
        LossChart.LogY = true;
        MetricChart.XLabel = "epoch";
        MetricChart.Best = TrainingChartView.BestMode.Maximum;
        MetricChart.EmptyMessage = "Waiting for the first epoch…";
        RateChart.Title = "Learning rate";
        RateChart.XLabel = "epoch";
        RateChart.ShowsLegend = false;
        RateChart.AddSeries("lr", color: Palette(4));
        RateChart.EmptyMessage = "";
        logToggle.Click += (_, _) => LossChart.LogY = logToggle.IsChecked == true;
        LossChart.Height = 280;
        MetricChart.Height = 280;
        RateChart.Height = 150;
        var charts = NetworkUI.Columns([
            StudioUI.Section("Loss", NetworkUI.Schedule, LossChart, [logToggle], padding: 6),
            StudioUI.Section("Metric", StudioGlyphs.Chart, MetricChart, padding: 6),
        ]);
        var (scroll, stack) = NetworkUI.Column();
        stack.Children.Add(StudioUI.Section("Training", NetworkUI.Run, statusBox));
        stack.Children.Add(cards);
        stack.Children.Add(charts);
        stack.Children.Add(StudioUI.Section("Learning rate", NetworkUI.Normalize, RateChart, padding: 6));
        Children.Add(scroll);
        ActualThemeChanged += (_, _) => ApplyColors();
        ApplyColors();
        RefreshLabels();
        Reset(0);
    }

    private void ApplyColors()
    {
        message.Foreground = Theme.Muted.Brush;
        ValLossCard.Tint = new Theme.Pair(Hex(Palette(1)), Hex(Palette(1)));
        MetricCardView.Tint = new Theme.Pair(Hex(Palette(2)), Hex(Palette(2)));
        RateCard.Tint = new Theme.Pair(Hex(Palette(4)), Hex(Palette(4)));
    }

    private static uint Hex(Windows.UI.Color color) => (uint)(color.R << 16 | color.G << 8 | color.B);

    public string MetricName => host.Network.Task == "classification" ? "accuracy" : "R²";

    public void RefreshLabels()
    {
        MetricChart.Title = MetricName == "accuracy" ? "Accuracy" : "R²";
        foreach (var name in MetricChart.SeriesNames.Where(name => name != MetricName && name != "val_" + MetricName).ToList())
        {
            MetricChart.RemoveSeries(name);
        }
        MetricChart.AddSeries(MetricName, color: Palette(2), width: 1.8);
        MetricChart.AddSeries("val_" + MetricName, color: Palette(3), dashed: true, width: 1.8);
        MetricChart.BestSeries = "val_" + MetricName;
        MetricCardView.Title = MetricName == "accuracy" ? "Validation accuracy" : "Validation R²";
    }

    public void Reset(int total)
    {
        this.total = total;
        epochs.Clear();
        lastStep = 0;
        LossChart.Reset(keepSeries: true);
        MetricChart.Reset();
        RateChart.Reset(keepSeries: true);
        RefreshLabels();
        (double, double)? hint = total > 1 ? (1, total) : null;
        foreach (var chart in new[] { LossChart, MetricChart, RateChart }) chart.XRangeHint = hint;
        epochBar.Value = 0;
        batchBar.Value = 0;
        foreach (var card in new[] { LossCard, ValLossCard, MetricCardView, RateCard })
        {
            card.Value = StudioFormatting.Missing;
            card.Subtitle = "";
        }
    }

    // MARK: Job events

    public void JobStarted(JsonObject frame)
    {
        Reset(frame.Int("total") ?? 0);
        SetStatus(TrainingStatus.Running, frame.Str("title") ?? "Training");
        message.Text = "";
        epochLabel.Text = total > 0 ? $"Epoch 0 / {total}" : "Epoch 0";
        timeLabel.Text = "";
    }

    public void JobProgress(JsonObject frame)
    {
        if (Status != TrainingStatus.Running) SetStatus(TrainingStatus.Running, "Training");
        var step = frame.Int("step") ?? lastStep;
        if (frame.Int("total") is { } value && value != total)
        {
            total = value;
            foreach (var chart in new[] { LossChart, MetricChart, RateChart }) chart.XRangeHint = value > 1 ? (1, value) : null;
        }
        var metrics = frame.Obj("metrics") ?? [];
        var batch = metrics.Int("batch");
        var batches = metrics.Int("batches");
        var endOfEpoch = batch is null || batches is null || batch == batches;
        if (endOfEpoch && step > 0)
        {
            if (epochs.Add(step)) Append(step, metrics);
            lastStep = Math.Max(lastStep, step);
        }
        var elapsed = StudioFormatting.Double(frame["elapsed"]) ?? 0;
        var current = endOfEpoch ? step : step + 1;
        epochLabel.Text = total > 0 ? $"Epoch {Math.Min(current, total)} / {total}" : $"Epoch {current}";
        if (batch is { } inside && batches is { } count && count > 0)
        {
            epochLabel.Text += $"   ·   batch {inside} / {count}";
            batchBar.Value = (double)inside / count;
        }
        var fraction = total > 0 ? (step + (endOfEpoch ? 0 : (double)(batch ?? 0) / Math.Max(batches ?? 1, 1))) / total : 0;
        epochBar.Value = Math.Clamp(fraction, 0, 1);
        var time = "elapsed " + StudioFormatting.Duration(elapsed);
        if (fraction > 0.001 && fraction < 1) time += "   ETA " + StudioFormatting.Duration(elapsed / fraction * (1 - fraction));
        timeLabel.Text = time;
        UpdateCards(metrics);
    }

    public void JobFinished(JsonObject frame)
    {
        var summary = frame.Obj("summary") ?? [];
        var jobStatus = frame.Str("status") ?? "finished";
        var detailStatus = summary.Str("status");
        var text = summary.Str("message") ?? "";
        if (jobStatus == "stopped" || detailStatus == "stopped") SetStatus(TrainingStatus.Stopped, "Stopped by the user");
        else if (jobStatus == "failed" || detailStatus == "failed") SetStatus(TrainingStatus.Failed, "Training failed");
        else if (detailStatus == "early_stopped") SetStatus(TrainingStatus.EarlyStopped, "Early stopping ended the run");
        else SetStatus(TrainingStatus.Finished, "Training finished");
        if (Status is TrainingStatus.Finished or TrainingStatus.EarlyStopped) epochBar.Value = 1;
        batchBar.Value = 0;
        if (StudioFormatting.Double(frame["elapsed"]) is { } elapsed) timeLabel.Text = "elapsed " + StudioFormatting.Duration(elapsed);
        var parts = new List<string>();
        if (summary.Int("epochs") is { } count) parts.Add($"{count} epochs");
        if (summary.Int("best_epoch") is { } best) parts.Add($"best epoch {best}");
        message.Text = string.Join("\n", new[] { string.Join(" · ", parts), text }.Where(line => line.Length > 0));
        if (message.Text.Length == 0 && summary["message"] is { } failure) message.Text = failure.ToJsonString();
    }

    /// A run that could not start (e.g. the script failed before the job began).
    public void Failed(string text)
    {
        SetStatus(TrainingStatus.Failed, "Training failed");
        message.Text = text;
    }

    /// Fills the charts from a report's `history` (complete, unlike the throttled events).
    public void Load(JsonObject history)
    {
        var epochValues = (history.Arr("epoch") ?? []).Select(StudioFormatting.Double).OfType<double>().ToList();
        if (epochValues.Count == 0) return;
        List<double?> Values(string key) => [.. (history.Arr(key) ?? []).Select(StudioFormatting.Double)];
        LossChart.SetSeries("loss", epochValues, Values("loss"));
        LossChart.SetSeries("val_loss", epochValues, Values("val_loss"), dashed: true);
        MetricChart.SetSeries(MetricName, epochValues, Values("metric"));
        MetricChart.SetSeries("val_" + MetricName, epochValues, Values("val_metric"), dashed: true);
        RateChart.SetSeries("lr", epochValues, Values("lr"));
        var last = new JsonObject();
        foreach (var key in new[] { "loss", "val_loss", "metric", "val_metric", "lr" }) last[key] = StudioJson.Number(Values(key).LastOrDefault());
        UpdateCards(last);
    }

    private void Append(int epoch, JsonObject metrics)
    {
        double x = epoch;
        double? Value(string key) => StudioFormatting.Double(metrics[key]);
        LossChart.Append([("loss", Value("loss")), ("val_loss", Value("val_loss"))], x);
        MetricChart.Append([(MetricName, Value("metric")), ("val_" + MetricName, Value("val_metric"))], x);
        RateChart.Append("lr", x, Value("lr"));
    }

    private void UpdateCards(JsonObject metrics)
    {
        LossCard.Value = StudioFormatting.Number(metrics["loss"], 4);
        ValLossCard.Value = StudioFormatting.Number(metrics["val_loss"], 4);
        if (LossChart.BestPoint("val_loss") is { } best)
        {
            ValLossCard.Subtitle = $"best {StudioFormatting.Number(best.Y, 4)} @ {((int)best.X).ToString(CultureInfo.InvariantCulture)}";
        }
        var accuracy = MetricName == "accuracy";
        MetricCardView.Value = accuracy ? StudioFormatting.Percent(metrics["val_metric"]) : StudioFormatting.Number(metrics["val_metric"], 4);
        MetricCardView.Subtitle = "train " + (accuracy ? StudioFormatting.Percent(metrics["metric"]) : StudioFormatting.Number(metrics["metric"], 4));
        RateCard.Value = StudioFormatting.Number(metrics["lr"], 3);
    }

    private void SetStatus(TrainingStatus status, string text)
    {
        Status = status;
        statusLabel.Text = Text(status);
        detail.Text = text;
        dot.Color = status switch
        {
            TrainingStatus.Running => Theme.Accent,
            TrainingStatus.Finished or TrainingStatus.EarlyStopped => Theme.Success,
            TrainingStatus.Stopped => Theme.Amber,
            TrainingStatus.Failed => Theme.Danger,
            _ => Theme.Muted,
        };
        dot.Pulsing = status == TrainingStatus.Running;
        stop.IsEnabled = status == TrainingStatus.Running;
        AutomationProperties.SetName(dot, Text(status));
    }
}
