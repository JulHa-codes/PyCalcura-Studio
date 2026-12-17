using System.Globalization;
using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;

namespace PyCalcuraStudio;

/// Optimizer Studio "Validation" step (OptimizerValidationPane.swift): the optimizer report (STUDIO.md, "Optimizer
/// report") as cards, tables, native charts, profiles and buttons that open the full figures.
public sealed class OptimizerValidationPane : OptimizerPane
{
    /// Opens figures by name (`optim_report` with `figures`).
    public Action<List<string>>? OnFigures { get; set; }
    /// Profiles a free parameter (`optim_profile`).
    public Action<string>? OnProfile { get; set; }
    /// Refreshes the report from the session (`optim_report`).
    public Action? OnRefresh { get; set; }
    /// Display name of a solver id (the library label).
    public Func<string, string>? SolverLabel { get; set; }

    public JsonObject? Report { get; private set; }
    private readonly TextBlock placeholder = StudioUI.Note("Run the optimization to see its validation: estimates with confidence "
                                                           + "intervals, fit quality, residual checks and constraints.", 12.5);
    private readonly OptimizerDiagnosticsView banner = new();
    public MetricCard Status { get; } = new("Status");
    public MetricCard ObjectiveCard { get; } = new("Objective");
    public MetricCard R2Train { get; } = new("R² fit", tint: Theme.Success);
    public MetricCard R2Validation { get; } = new("R² validation", tint: Theme.Success);
    public MetricCard Rmse { get; } = new("RMSE", tint: Theme.Category("continuous"));
    public MetricCard Evaluations { get; } = new("Evaluations", tint: Theme.Muted);
    public MetricCard Time { get; } = new("Time", tint: Theme.Muted);
    public MetricsTable ParametersTable { get; } = new(["Parameter", "Estimate", "SE", "CI low", "CI high", "t", "p", "Bound"]);
    public MetricsTable Metrics { get; } = new(["Metric", "Fit rows", "Validation rows"]);
    public MetricsTable Diagnostics { get; } = new(["Check", "Value", "Meaning"]);
    public MetricsTable ConstraintTable { get; } = new(["Constraint", "Value", "Sense", "Right side", "Active", "Violation", "Multiplier"]);
    public MetricsTable Multistart { get; } = new(["Start", "Objective", "Status", "Optimum", "Parameters"]);
    public MatrixHeatView Correlation { get; } = new();
    public OptimizerScatterView Parity { get; } = new();
    public OptimizerScatterView Residuals { get; } = new();
    public TrainingChartView Convergence { get; } = new();
    public TrainingChartView Profile { get; } = new();
    private readonly ComboBox profileParameter = new() { FontSize = 12, MinWidth = 110 };
    private readonly Button profileButton;
    private readonly TextBlock profileStatus = StudioUI.Label("", 11.5, foreground: StudioUI.Muted);
    private readonly ProgressBar profileProgress = new() { Width = 120, Minimum = 0, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Center };
    private readonly Grid cards;
    private readonly Dictionary<string, FrameworkElement> sections = [];
    private readonly List<Button> figureButtons = [];
    private bool canAct;
    private string mode = "fit";
    public JsonObject? ProfileResult { get; private set; }
    private List<JsonObject> parameterRows = [];
    private List<JsonObject> constraintRows = [];

    public OptimizerValidationPane()
    {
        cards = OptimizerRunPane.EqualRow([Status, ObjectiveCard, R2Train, R2Validation, Rmse, Evaluations, Time], 8);
        cards.Height = 76;
        ParametersTable.AccessibilityName = "Parameter estimates";
        Metrics.AccessibilityName = "Fit metrics";
        Diagnostics.AccessibilityName = "Diagnostics";
        ConstraintTable.AccessibilityName = "Constraints at the optimum";
        Multistart.AccessibilityName = "Multi-start results";
        ParametersTable.CellTint = ParameterTint;
        ConstraintTable.CellTint = ConstraintTint;
        foreach (var (table, height) in new[] { (ParametersTable, 160.0), (Metrics, 200.0), (Diagnostics, 200.0), (ConstraintTable, 120.0),
                                                (Multistart, 140.0) })
        {
            table.Height = height;
        }
        AutomationProperties.SetName(profileParameter, "Parameter to profile");
        profileButton = StudioUI.SmallButton("Profile…", ProfileClicked,
                                             "Objective profile along one parameter (re-optimizes the others in fit mode)");
        var refresh = StudioUI.IconButton(StudioGlyphs.Refresh, "Refresh the report from the session", () => OnRefresh?.Invoke());

        Correlation.ColorScale = MatrixHeatView.ScaleKind.Diverging;
        Correlation.Range = (-1, 1);
        Correlation.ValueDigits = 2;
        Correlation.EmptyMessage = "No correlation (fit mode with free parameters)";
        AutomationProperties.SetName(Correlation, "Parameter correlation");
        Parity.Title = "Observed vs predicted";
        Parity.XLabel = "Predicted";
        Parity.YLabel = "Observed";
        Parity.IdentityLine = true;
        Residuals.Title = "Residuals";
        Residuals.XLabel = "Predicted";
        Residuals.YLabel = "Observed − predicted";
        Residuals.ZeroLine = true;
        Convergence.Title = "Convergence";
        Convergence.XLabel = "Evaluations";
        Convergence.YLabel = "Objective";
        Convergence.AddSeries("best", Theme.Accent, width: 2);
        Convergence.AddSeries("current", Theme.Muted, width: 1, alpha: 0.55);
        Convergence.BestSeries = "best";
        Convergence.EmptyMessage = "No history";
        Profile.XLabel = "Parameter value";
        Profile.YLabel = "Objective";
        Profile.AddSeries("objective", Theme.Accent, width: 2);
        Profile.AddSeries("threshold", Theme.Amber, dashed: true, width: 1.4);
        Profile.EmptyMessage = "Choose a parameter and click Profile…";

        (string Name, string Title)[] figureNames = [("parity", "Parity"), ("residuals", "Residuals"), ("histogram", "Histogram"),
                                                     ("fit", "Fit"), ("convergence", "Convergence"), ("correlation", "Correlation"),
                                                     ("profiles", "Profiles"), ("multistart", "Multi-start")];
        foreach (var (name, title) in figureNames)
        {
            figureButtons.Add(StudioUI.SmallButton(title, () => OnFigures?.Invoke([name]),
                                                   $"Opens the {title.ToLowerInvariant()} figure in a plot window"));
        }
        figureButtons.Add(StudioUI.SmallButton("All Figures", AllFiguresClicked, "Opens all figures of the result in plot windows"));

        var (scroll, stack) = StudioUI.ScrollingColumn();
        stack.Children.Add(placeholder);
        stack.Children.Add(banner);
        stack.Children.Add(cards);
        var parameterTools = StudioUI.Row([profileParameter, profileButton, refresh], 6);
        Add("parameters", StudioUI.Section("Parameters", StudioGlyphs.Sliders, ParametersTable, [parameterTools]), stack);
        Parity.Height = 240;
        Add("fit", StudioUI.Section("Fit", StudioGlyphs.Chart, OptimizerRunPane.EqualRow([Parity, Residuals], 12)), stack);
        var structure = OptimizerRunPane.EqualRow([Correlation, Convergence], 12);
        structure.Height = 240;
        Add("structure", StudioUI.Section("Correlation and convergence", StudioGlyphs.Grid, structure), stack);
        Add("metrics", StudioUI.Section("Metrics", StudioGlyphs.List, Metrics), stack);
        Add("diagnostics", StudioUI.Section("Diagnostics", StudioGlyphs.Seal, Diagnostics), stack);
        Add("constraints", StudioUI.Section("Constraints", StudioGlyphs.List, ConstraintTable), stack);
        Add("multistart", StudioUI.Section("Multi-start", StudioGlyphs.Target, Multistart), stack);
        Profile.Height = 220;
        Add("profile", StudioUI.Section("Profile", StudioGlyphs.Chart, Profile, [profileStatus, profileProgress]), stack);
        var figurePanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var button in figureButtons) figurePanel.Children.Add(button);
        var figureScroll = new ScrollViewer
        {
            Content = figurePanel, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled,
        };
        Add("figures", StudioUI.Section("Figures", StudioGlyphs.Chart, figureScroll), stack);
        Children.Add(scroll);
        Show(null);
    }

    private void Add(string id, FrameworkElement section, StackPanel stack)
    {
        sections[id] = section;
        stack.Children.Add(section);
    }

    public override void Update(OptimizerPaneState state)
    {
        mode = state.Spec.Mode;
        canAct = state.Session.CanRun && Report is not null;
        foreach (var button in figureButtons) button.IsEnabled = canAct;
        profileButton.IsEnabled = canAct && profileParameter.Items.Count > 0;
    }

    // MARK: Report

    /// Fills the pane from an optimizer report; null shows the placeholder.
    public void Show(JsonObject? report, string? message = null)
    {
        Report = report;
        var has = report is not null;
        placeholder.Visibility = StudioUI.Visible(!has);
        if (message is not null) placeholder.Text = message;
        cards.Visibility = StudioUI.Visible(has);
        foreach (var section in sections.Values) section.Visibility = StudioUI.Visible(has);
        banner.Show([]);
        if (report is null) return;
        var fit = (report.Str("mode") ?? mode) == "fit";
        var train = report.Obj("metrics")?.Obj("train");
        var validation = report.Obj("metrics")?.Obj("validation");
        var statusText = report.Str("status") ?? "failed";
        Status.Value = StatusTitle(statusText);
        Status.Tint = StatusColor(statusText);
        Status.Subtitle = report.Str("message") ?? "";
        Status.Tip = report.Str("message");
        ObjectiveCard.Title = fit ? "SSE" : "Objective";
        ObjectiveCard.Value = StudioFormatting.Number(report["fun"], 5);
        ObjectiveCard.Subtitle = fit ? "weighted, fit rows" : "at the optimum";
        R2Train.Value = StudioFormatting.Number(train?["r2"], 5);
        R2Train.Subtitle = train is null ? "" : $"n = {StudioFormatting.Number(train["n"])}";
        R2Validation.Value = StudioFormatting.Number(validation?["r2"], 5);
        R2Validation.Subtitle = validation is null ? "no split" : $"n = {StudioFormatting.Number(validation["n"])}";
        Rmse.Value = StudioFormatting.Number(train?["rmse"], 4);
        Rmse.Subtitle = validation is null ? "fit rows" : $"validation {StudioFormatting.Number(validation["rmse"], 4)}";
        Evaluations.Value = StudioFormatting.Number(report["nfev"]);
        var solver = report.Str("solver") ?? "";
        Evaluations.Subtitle = SolverLabel?.Invoke(solver) ?? solver;
        Evaluations.Tip = Evaluations.Subtitle;
        Time.Value = StudioFormatting.Duration(report["elapsed"]);
        foreach (var card in new[] { R2Train, R2Validation, Rmse }) card.Visibility = StudioUI.Visible(fit);
        if (StudioFormatting.Double(train?["r2"]) is { } r2) R2Train.Tint = r2 > 0.9 ? Theme.Success : r2 > 0.5 ? Theme.Amber : Theme.Danger;

        FillParameters(report);
        FillWarnings(report);
        FillMetrics(train, validation);
        FillDiagnostics(report.Obj("diagnostics") ?? [], fit);
        FillConstraints([.. report.Objects("constraints")]);
        FillMultistart([.. report.Objects("multistart")], [.. report.Objects("params").Select(entry => entry.Str("name")).OfType<string>()]);
        FillCharts(report);
        sections["fit"].Visibility = StudioUI.Visible(fit);
        sections["metrics"].Visibility = StudioUI.Visible(fit);
        if (ProfileResult is null) sections["profile"].Visibility = Visibility.Visible;
    }

    public static string StatusTitle(string status) => status switch
    {
        "converged" => "Converged",
        "stopped" => "Stopped",
        "max_iter" => "Limit reached",
        "finished" => "Finished",
        _ => "Failed",
    };

    public static Theme.Pair StatusColor(string status) => status switch
    {
        "converged" or "finished" => Theme.Success,
        "stopped" or "max_iter" => Theme.Amber,
        _ => Theme.Danger,
    };

    private void FillParameters(JsonObject report)
    {
        parameterRows = [.. report.Objects("params")];
        ParametersTable.SetRows(parameterRows.Select(row =>
        {
            var isFixed = row.Bool("fixed") ?? false;
            var bound = row.Str("at_bound") is { } side ? $"at {side}" : isFixed ? "fixed" : "";
            return (IReadOnlyList<string>)[
                row.Str("name") ?? "", StudioFormatting.Number(row["estimate"], 6), StudioFormatting.Number(row["se"], 3),
                StudioFormatting.Number(row["ci_low"], 5), StudioFormatting.Number(row["ci_high"], 5), StudioFormatting.Number(row["t"], 3),
                PValue(row["p"]), bound];
        }), ["Parameter", "Estimate", "SE", "CI low", "CI high", "t", "p", "Bound"]);
        var free = parameterRows.Where(row => !(row.Bool("fixed") ?? false)).Select(row => row.Str("name")).OfType<string>().ToList();
        var selected = profileParameter.SelectedItem as string;
        profileParameter.Items.Clear();
        foreach (var name in free) profileParameter.Items.Add(name);
        profileParameter.SelectedIndex = selected is not null && free.Contains(selected) ? free.IndexOf(selected) : free.Count > 0 ? 0 : -1;
        profileButton.IsEnabled = canAct && free.Count > 0;
    }

    public static string PValue(JsonNode? value)
    {
        if (StudioFormatting.Double(value) is not { } p) return StudioFormatting.Missing;
        return p < 1e-4 ? "< 0.0001" : p.ToString("F4", CultureInfo.InvariantCulture);
    }

    private Theme.Pair? ParameterTint(int row, int column)
    {
        if (row < 0 || row >= parameterRows.Count) return null;
        var entry = parameterRows[row];
        if (entry.Bool("fixed") == true) return Theme.Muted;
        if (entry.Str("at_bound") is not null) return column is 0 or 1 or 7 ? Theme.Amber : null;
        if (column == 6 && StudioFormatting.Double(entry["p"]) is { } p && p > 0.05) return Theme.Amber;
        return null;
    }

    private void FillWarnings(JsonObject report)
    {
        var info = report.Obj("diagnostics") ?? [];
        var messages = new List<OptimizerDiagnostic>();
        if (info.Bool("identifiable") == false)
        {
            messages.Add(new OptimizerDiagnostic("", "Some parameters are not identifiable from the data: their standard errors are "
                                                     + "undefined or very large. Fix or remove parameters, or add data that separates them."));
        }
        foreach (var warning in info.Strings("warnings")) messages.Add(new OptimizerDiagnostic("", warning, OptimizerDiagnostic.Level.Warning));
        if (report.Str("status") == "failed" && report.Str("message") is { Length: > 0 } message)
        {
            messages.Insert(0, new OptimizerDiagnostic("", message));
        }
        banner.Show(messages);
    }

    private void FillMetrics(JsonObject? train, JsonObject? validation)
    {
        (string Title, string Key, int Digits)[] rows = [("Observations", "n", 0), ("R²", "r2", 5), ("Adjusted R²", "adj_r2", 5),
                                                         ("RMSE", "rmse", 5), ("MAE", "mae", 5), ("AIC", "aic", 6), ("BIC", "bic", 6)];
        Metrics.SetRows(rows.Select(row => (IReadOnlyList<string>)[
            row.Title, StudioFormatting.Number(train?[row.Key], Math.Max(row.Digits, 1)),
            validation is null ? StudioFormatting.Missing : StudioFormatting.Number(validation[row.Key], Math.Max(row.Digits, 1))]));
    }

    private void FillDiagnostics(JsonObject info, bool fit)
    {
        var rows = new List<IReadOnlyList<string>>();
        void Add(string title, string value, string meaning) => rows.Add([title, value, meaning]);
        if (info.Bool("identifiable") is { } identifiable)
        {
            Add("Identifiable", identifiable ? "yes" : "no",
                identifiable ? "Every free parameter is determined by the data" : "Some parameters cannot be separated");
        }
        if (info.ContainsKey("condition"))
        {
            var condition = StudioFormatting.Double(info["condition"]);
            Add("Condition number", StudioFormatting.Number(info["condition"], 3),
                (condition ?? 0) > 1e8 ? "High: parameters are strongly coupled" : "Sensitivity of the solution");
        }
        if (fit)
        {
            var dw = StudioFormatting.Double(info["durbin_watson"]);
            Add("Durbin–Watson", StudioFormatting.Number(info["durbin_watson"], 3),
                dw is { } d ? (d >= 1 && d <= 3 ? "No strong residual autocorrelation" : "Residuals are autocorrelated") : "Not available");
            var shapiro = StudioFormatting.Double(info["shapiro_p"]);
            Add("Shapiro–Wilk p", StudioFormatting.Number(info["shapiro_p"], 3),
                shapiro is { } s ? (s < 0.05 ? "Residuals deviate from a normal distribution" : "Residuals look normal") : "Not available");
        }
        Add("Gradient norm", StudioFormatting.Number(info["gradient_norm"], 3), "Close to 0 at an unconstrained optimum");
        var eigen = (info.Arr("hessian_eigenvalues") ?? []).Select(StudioFormatting.Double).OfType<double>().ToList();
        if (eigen.Count > 0)
        {
            var text = string.Join(", ", eigen.Take(6).Select(value => StudioFormatting.Number(value, 3))) + (eigen.Count > 6 ? ", …" : "");
            Add("Hessian eigenvalues", text, eigen.All(value => value > 0) ? "Positive: a local minimum" : "Not all positive");
        }
        var sensitivity = (Report?.Objects("sensitivity") ?? [])
            .Select(item => item.Str("name") is { } name ? $"{name} {StudioFormatting.Number(item["value"], 2)}" : null).OfType<string>().ToList();
        if (sensitivity.Count > 0) Add("Sensitivity", string.Join(", ", sensitivity), "Relative effect of each parameter");
        Diagnostics.SetRows(rows);
    }

    private void FillConstraints(List<JsonObject> rows)
    {
        constraintRows = rows;
        sections["constraints"].Visibility = StudioUI.Visible(rows.Count > 0);
        ConstraintTable.SetRows(rows.Select(row => (IReadOnlyList<string>)[
            row.Str("label") ?? "", StudioFormatting.Number(row["value"], 6), row.Str("sense") ?? "", StudioFormatting.Number(row["rhs"], 6),
            (row.Bool("active") ?? false) ? "active" : "", StudioFormatting.Number(row["violation"], 3),
            StudioFormatting.Number(row["multiplier"], 4)]));
    }

    private Theme.Pair? ConstraintTint(int row, int column)
    {
        if (row < 0 || row >= constraintRows.Count) return null;
        if (StudioFormatting.Double(constraintRows[row]["violation"]) is { } violation && violation > 1e-6) return Theme.Danger;
        if (constraintRows[row].Bool("active") == true && column is 0 or 4) return Theme.Accent;
        return null;
    }

    private void FillMultistart(List<JsonObject> rows, List<string> names)
    {
        sections["multistart"].Visibility = StudioUI.Visible(rows.Count > 0);
        var values = rows.Select(row => StudioFormatting.Double(row["fun"])).OfType<double>().ToList();
        double? best = values.Count > 0 ? values.Min() : null;
        Multistart.SetRows(rows.Select(row =>
        {
            var parameters = row.Obj("params") ?? [];
            var text = string.Join("  ", names.Where(parameters.ContainsKey).Select(name => $"{name}={StudioFormatting.Number(parameters[name], 4)}"));
            var fun = StudioFormatting.Double(row["fun"]);
            var marker = fun is not null && fun == best ? " ★" : "";
            return (IReadOnlyList<string>)[
                StudioFormatting.Number(row["start"]), StudioFormatting.Number(row["fun"], 6) + marker, row.Str("status") ?? "",
                StudioFormatting.Number(row["optimum"]), text];
        }));
    }

    private void FillCharts(JsonObject report)
    {
        var correlationInfo = report.Obj("correlation") ?? [];
        var names = correlationInfo.Strings("names");
        Correlation.Set(correlationInfo["matrix"], names, names);
        var series = report.Obj("series") ?? [];
        static List<double> Values(JsonArray? array) => [.. (array ?? []).Select(value => StudioFormatting.Double(value) ?? double.NaN)];
        var observed = Values(series.Arr("observed"));
        var predicted = Values(series.Arr("predicted"));
        var residual = Values(series.Arr("residuals"));
        var validation = series.Strings("split").Select(item => item == "validation").ToList();
        Parity.Set(predicted, observed, validation);
        Residuals.Set(predicted, residual, validation);
        var history = report.Objects("history").ToList();
        var steps = history.Select(entry => StudioFormatting.Double(entry["step"]) ?? double.NaN).ToList();
        Convergence.SetSeries("best", steps, [.. history.Select(entry => StudioFormatting.Double(entry["best"]))]);
        Convergence.SetSeries("current", steps, [.. history.Select(entry => StudioFormatting.Double(entry["fun"]))]);
        var bests = history.Select(entry => StudioFormatting.Double(entry["best"])).OfType<double>().ToList();
        Convergence.LogY = bests.Count > 2 && bests.All(value => value > 0) && bests.Max() / Math.Max(bests.Min(), 1e-300) > 100;
    }

    // MARK: Profile

    public void ProfileStarted(string parameter)
    {
        sections["profile"].Visibility = Visibility.Visible;
        profileStatus.Text = $"Profiling {parameter}…";
        profileProgress.Visibility = Visibility.Visible;
        profileProgress.Value = 0;
        Profile.Title = $"Profile of {parameter}";
        Profile.Reset(keepSeries: true);
        profileButton.IsEnabled = false;
    }

    public void ProfileProgress(int step, int? total, JsonObject metrics)
    {
        if (total is { } count && count > 0)
        {
            profileProgress.Maximum = count;
            profileProgress.Value = step;
            profileStatus.Text = $"{step} / {count}";
        }
        else
        {
            profileProgress.Maximum = 21;
            profileProgress.Value = step;
            profileStatus.Text = $"{step} points";
        }
        if (StudioFormatting.Double(metrics["value"]) is { } x && StudioFormatting.Double(metrics["objective"]) is { } y)
        {
            Profile.Append("objective", x, y);
        }
    }

    /// The `optim_profile` result: values, objective, threshold; or the error.
    public void ShowProfile(Reply reply, string parameter)
    {
        profileProgress.Visibility = Visibility.Collapsed;
        profileButton.IsEnabled = canAct;
        if (!reply.Ok || reply.Result is not JsonObject values)
        {
            profileStatus.Text = reply.Message;
            ToolTipService.SetToolTip(profileStatus, reply.Message);
            return;
        }
        ProfileResult = values;
        var xs = (values.Arr("values") ?? []).Select(value => StudioFormatting.Double(value) ?? double.NaN).ToList();
        var ys = (values.Arr("objective") ?? []).Select(StudioFormatting.Double).ToList();
        var order = Enumerable.Range(0, Math.Min(xs.Count, ys.Count)).OrderBy(index => xs[index]).ToList();
        Profile.Title = $"Profile of {parameter}";
        Profile.SetSeries("objective", [.. order.Select(index => xs[index])], [.. order.Select(index => ys[index])]);
        var finite = xs.Where(double.IsFinite).ToList();
        if (StudioFormatting.Double(values["threshold"]) is { } threshold && finite.Count > 0)
        {
            Profile.SetSeries("threshold", [finite.Min(), finite.Max()], [threshold, threshold]);
            var level = (int)((StudioFormatting.Double(Report?["confidence"]) ?? 0.95) * 100);
            profileStatus.Text = $"Dashed: {level} % confidence limit";
        }
        else
        {
            Profile.SetSeries("threshold", [], []);
            profileStatus.Text = values.Str("status") == "stopped" ? "Stopped" : $"Objective along {parameter}";
        }
        if (values.Str("status") == "stopped") profileStatus.Text = "Stopped – partial profile";
    }

    // MARK: Actions

    private void ProfileClicked()
    {
        if (profileParameter.SelectedItem is string name) OnProfile?.Invoke(name);
    }

    private void AllFiguresClicked()
    {
        List<string> names = mode != "fit" ? ["convergence"] : ["parity", "residuals", "histogram", "fit", "convergence", "correlation"];
        if ((Report?.Arr("multistart")?.Count ?? 0) > 0) names.Add("multistart");
        if (ProfileResult is not null) names.Add("profiles");
        OnFigures?.Invoke(names);
    }

    /// Selects the parameter to profile (test hook).
    public void SelectProfileParameter(string name)
    {
        var index = profileParameter.Items.IndexOf(name);
        if (index >= 0) profileParameter.SelectedIndex = index;
    }
}

// MARK: - Scatter chart

/// Scatter plot of observed vs predicted or residuals, with an optional y = x or y = 0 line; highlighted points
/// (validation rows) in a second colour.
public sealed class OptimizerScatterView : Grid
{
    private string title = "";
    private string xLabel = "";
    private string yLabel = "";
    private bool identityLine;
    private bool zeroLine;
    private string emptyMessage = "No data";
    public string Title { get => title; set { title = value; Redraw(); } }
    public string XLabel { get => xLabel; set { xLabel = value; Redraw(); } }
    public string YLabel { get => yLabel; set { yLabel = value; Redraw(); } }
    public bool IdentityLine { get => identityLine; set { identityLine = value; Redraw(); } }
    public bool ZeroLine { get => zeroLine; set { zeroLine = value; Redraw(); } }
    public string EmptyMessage { get => emptyMessage; set { emptyMessage = value; Redraw(); } }
    public IReadOnlyList<double> Xs { get; private set; } = [];
    public IReadOnlyList<double> Ys { get; private set; } = [];
    private IReadOnlyList<bool> highlighted = [];
    private readonly Canvas layer = new() { IsHitTestVisible = false };

    public OptimizerScatterView()
    {
        Children.Add(layer);
        SizeChanged += (_, _) => Redraw();
        ActualThemeChanged += (_, _) =>
        {
            Theme.Dark = ActualTheme == ElementTheme.Dark;
            Redraw();
        };
    }

    public void Set(IReadOnlyList<double> x, IReadOnlyList<double> y, IReadOnlyList<bool>? highlighted = null)
    {
        var count = Math.Min(x.Count, y.Count);
        Xs = [.. x.Take(count)];
        Ys = [.. y.Take(count)];
        this.highlighted = highlighted ?? [];
        AutomationProperties.SetName(this, $"{title}: {count} points");
        Redraw();
    }

    private static List<double> Ticks(double low, double high, int count)
    {
        var span = high - low;
        if (!(span > 0) || !double.IsFinite(span)) return [low];
        var raw = span / Math.Max(count, 1);
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var step = new[] { 1, 2, 2.5, 5, 10 }.Select(factor => factor * magnitude).FirstOrDefault(value => value >= raw, raw);
        var values = new List<double>();
        var value = Math.Ceiling(low / step - 1e-9) * step;
        while (value <= high + step * 1e-9 && values.Count < 30)
        {
            values.Add(Math.Abs(value) < step * 1e-9 ? 0 : value);
            value += step;
        }
        return values;
    }

    public void Redraw()
    {
        layer.Children.Clear();
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        var muted = Theme.Muted.Color;
        var plot = new Rect(62, 28, Math.Max(width - 76, 10), Math.Max(height - 66, 10));
        Drawing.Add(layer, Drawing.RoundedRectangle(new Rect(0, 0, width, height), 6), Theme.Card.Color);
        Drawing.TextAt(layer, title, new Point(plot.Left, 6), 11.5, Theme.Text.Color, FontWeights.SemiBold);
        var xSize = Drawing.Measure(xLabel, 10.5, FontWeights.Medium);
        Drawing.TextAt(layer, xLabel, new Point(plot.Left + plot.Width / 2 - xSize.Width / 2, height - xSize.Height - 4), 10.5, muted,
                       FontWeights.Medium);
        var ySize = Drawing.Measure(yLabel, 10.5, FontWeights.Medium);
        var yBlock = Drawing.TextAt(layer, yLabel, new Point(4, plot.Top + plot.Height / 2 + ySize.Width / 2), 10.5, muted, FontWeights.Medium);
        yBlock.RenderTransform = new RotateTransform { Angle = -90 };

        var points = Enumerable.Range(0, Xs.Count).Where(index => double.IsFinite(Xs[index]) && double.IsFinite(Ys[index])).ToList();
        if (points.Count == 0)
        {
            Drawing.Add(layer, new RectangleGeometry { Rect = plot }, stroke: Theme.CardBorder.Color);
            Drawing.Text(layer, emptyMessage, new Point(plot.X + plot.Width / 2, plot.Y + plot.Height / 2), 10, muted, plot.Width);
            return;
        }
        double x0 = points.Min(index => Xs[index]), x1 = points.Max(index => Xs[index]);
        double y0 = points.Min(index => Ys[index]), y1 = points.Max(index => Ys[index]);
        if (identityLine)
        {
            x0 = Math.Min(x0, y0);
            y0 = x0;
            x1 = Math.Max(x1, y1);
            y1 = x1;
        }
        if (zeroLine)
        {
            y0 = Math.Min(y0, 0);
            y1 = Math.Max(y1, 0);
        }
        if (x1 - x0 < 1e-12)
        {
            x0 -= 0.5;
            x1 += 0.5;
        }
        if (y1 - y0 < 1e-12)
        {
            y0 -= 0.5;
            y1 += 0.5;
        }
        double padX = (x1 - x0) * 0.05, padY = (y1 - y0) * 0.06;
        x0 -= padX;
        x1 += padX;
        y0 -= padY;
        y1 += padY;
        double Px(double x) => plot.Left + (x - x0) / (x1 - x0) * plot.Width;
        double Py(double y) => plot.Bottom - (y - y0) / (y1 - y0) * plot.Height;
        var gridGeometry = new PathGeometry();
        void Line(Point from, Point to)
        {
            var figure = new PathFigure { StartPoint = from, IsClosed = false, IsFilled = false };
            figure.Segments.Add(new LineSegment { Point = to });
            gridGeometry.Figures.Add(figure);
        }
        foreach (var tick in Ticks(x0, x1, Math.Max((int)(plot.Width / 80), 2)))
        {
            Line(new Point(Px(tick), plot.Top), new Point(Px(tick), plot.Bottom));
            var text = StudioFormatting.Number(tick, 3);
            var size = Drawing.Measure(text, 10, mono: true);
            Drawing.TextAt(layer, text, new Point(Px(tick) - size.Width / 2, plot.Bottom + 3), 10, muted, mono: true);
        }
        foreach (var tick in Ticks(y0, y1, Math.Max((int)(plot.Height / 40), 2)))
        {
            Line(new Point(plot.Left, Py(tick)), new Point(plot.Right, Py(tick)));
            var text = StudioFormatting.Number(tick, 3);
            var size = Drawing.Measure(text, 10, mono: true);
            Drawing.TextAt(layer, text, new Point(plot.Left - size.Width - 5, Py(tick) - size.Height / 2), 10, muted, mono: true);
        }
        Drawing.Add(layer, gridGeometry, stroke: Theme.CardBorder.Color, thickness: 0.5);
        Drawing.Add(layer, new RectangleGeometry { Rect = plot }, stroke: Theme.WithAlpha(muted, 0.5));
        var clip = new Canvas { Width = width, Height = height, Clip = new RectangleGeometry { Rect = plot } };
        layer.Children.Add(clip);
        if (identityLine)
        {
            Drawing.Add(clip, Drawing.Lines([new Point(Px(x0), Py(x0)), new Point(Px(x1), Py(x1))]), stroke: muted, thickness: 1.2,
                        dash: Drawing.Dash(4, 2.5));
        }
        else if (zeroLine)
        {
            Drawing.Add(clip, Drawing.Lines([new Point(plot.Left, Py(0)), new Point(plot.Right, Py(0))]), stroke: muted, thickness: 1.2,
                        dash: Drawing.Dash(4, 2.5));
        }
        var radius = points.Count > 600 ? 1.8 : 2.8;
        var normal = new GeometryGroup();
        var marked = new GeometryGroup();
        foreach (var index in points)
        {
            var target = index < highlighted.Count && highlighted[index] ? marked : normal;
            target.Children.Add(Drawing.Circle(new Point(Px(Xs[index]), Py(Ys[index])), radius));
        }
        Drawing.Add(clip, normal, Theme.WithAlpha(Theme.Accent.Color, 0.8));
        Drawing.Add(clip, marked, Theme.WithAlpha(Theme.Amber.Color, 0.8));
        if (highlighted.Contains(true))
        {
            var x = plot.Right;
            foreach (var (name, color) in new[] { ("validation", Theme.Amber.Color), ("fit", Theme.Accent.Color) })
            {
                var size = Drawing.Measure(name, 10.5, FontWeights.Medium);
                x -= size.Width + 16;
                Drawing.Add(layer, Drawing.Circle(new Point(x + 3.5, 13), 3.5), color);
                Drawing.TextAt(layer, name, new Point(x + 10, 6), 10.5, muted, FontWeights.Medium);
                x -= 8;
            }
        }
    }
}
