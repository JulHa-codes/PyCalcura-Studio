using System.Text.Json.Nodes;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace PyCalcuraStudio;

/// Optimizer Studio "Parameters" step (OptimizerParametersPane.swift): parameter table, linear and nonlinear
/// constraints, solver and options.
public sealed class OptimizerParametersPane : OptimizerPane
{
    public OptimizerGrid Parameters { get; } = new([
        new("name", "Name", 1.2, OptimizerGrid.Kind.Text, "name"),
        new("initial", "Start", 96, OptimizerGrid.Kind.Number, "1", "Start value of the solver"),
        new("lower", "Lower", 96, OptimizerGrid.Kind.Number, "−∞", "Empty: unbounded"),
        new("upper", "Upper", 96, OptimizerGrid.Kind.Number, "+∞", "Empty: unbounded"),
        new("fixed", "Fixed", 48, OptimizerGrid.Kind.Check, Tip: "Keeps the start value"),
        new("scale", "Scale", 84, OptimizerGrid.Kind.Number, "1", "Typical magnitude; the solver works with value / scale"),
    ], "Parameters");
    public OptimizerGrid Linear { get; } = new([
        new("terms", "Linear combination", 1, OptimizerGrid.Kind.Text, "a + 2*k",
            "A sum of parameters with numeric factors, for example a + 2*k - 0.5*c"),
        new("sense", "Sense", 76, OptimizerGrid.Kind.Choice, Choices: OptimizerSpec.Senses),
        new("rhs", "Right side", 96, OptimizerGrid.Kind.Number, "0"),
    ], "Linear constraints");
    public OptimizerGrid Nonlinear { get; } = new([
        new("expression", "Expression", 1, OptimizerGrid.Kind.Text, "a*k", "Any expression of the parameters (and data constants)"),
        new("sense", "Sense", 76, OptimizerGrid.Kind.Choice, Choices: OptimizerSpec.Senses),
        new("rhs", "Right side", 96, OptimizerGrid.Kind.Number, "0"),
    ], "Nonlinear constraints");
    public ComboBox SolverPopup { get; } = new() { FontSize = 12, MinWidth = 300 };
    public PropertyForm Options { get; } = new();
    private readonly ComboBox loss = Popup(["Linear (plain least squares)", "Soft L1", "Huber", "Cauchy", "Arctan"], "Robust loss");
    private readonly TextBox multistart = StudioUI.Field("0", 70);
    private readonly TextBox multistartSeed = StudioUI.Field("0", 70);
    private readonly TextBox confidence = StudioUI.Field("0.95", 70);
    private readonly TextBlock solverHelp = StudioUI.Note("");
    private readonly TextBlock solverWarning = StudioUI.Note("");
    private readonly Button removeParameter;
    private readonly Button removeLinear;
    private readonly Button removeNonlinear;
    private readonly Grid startForm;
    private OptimizerSpec spec = new();
    private OptimizerLibrary library = OptimizerLibrary.Empty;
    private string menuSignature = "";
    private string? shownSolver;
    /// Solver id per item of the solver list (null for headers).
    private List<string?> solverIds = [];
    private bool updating;

    public OptimizerParametersPane()
    {
        var addParameter = StudioUI.IconButton(StudioGlyphs.Add, "Add a parameter", AddParameter);
        removeParameter = StudioUI.IconButton(StudioGlyphs.Remove, "Remove the selected parameter", RemoveParameter);
        var addLinear = StudioUI.IconButton(StudioGlyphs.Add, "Add a linear constraint", AddLinear);
        removeLinear = StudioUI.IconButton(StudioGlyphs.Remove, "Remove the selected linear constraint", RemoveLinear);
        var addNonlinear = StudioUI.IconButton(StudioGlyphs.Add, "Add a nonlinear constraint", AddNonlinear);
        removeNonlinear = StudioUI.IconButton(StudioGlyphs.Remove, "Remove the selected nonlinear constraint", RemoveNonlinear);

        Parameters.Validate = ValidateParameter;
        Parameters.OnCommitCell = CommitParameter;
        Parameters.OnSelectionChange = row => removeParameter.IsEnabled = row is not null;
        Parameters.CellTint = (row, _) => row >= 0 && row < spec.Parameters.Count && spec.Parameters[row].Fixed ? Theme.Muted : null;
        Linear.Validate = (row, column, text) => ValidateConstraint(column, text);
        Linear.OnCommitCell = CommitLinear;
        Linear.OnSelectionChange = row => removeLinear.IsEnabled = row is not null;
        Nonlinear.Validate = (row, column, text) => ValidateConstraint(column, text);
        Nonlinear.OnCommitCell = CommitNonlinear;
        Nonlinear.OnSelectionChange = row => removeNonlinear.IsEnabled = row is not null;
        Linear.MinRows = 2;
        Nonlinear.MinRows = 2;
        foreach (var button in new[] { removeParameter, removeLinear, removeNonlinear }) button.IsEnabled = false;

        var parameterNote = StudioUI.Note("Empty bounds mean unbounded. Fixed parameters keep their start value. "
                                          + "Rename a parameter and the expressions follow.");
        var parameterBody = StudioUI.Column([Parameters, parameterNote], 6);
        var linearTitle = StudioUI.Split([StudioUI.Label("Linear", 12, FontWeights.SemiBold)], [addLinear, removeLinear], 2);
        var nonlinearTitle = StudioUI.Split([StudioUI.Label("Nonlinear", 12, FontWeights.SemiBold)], [addNonlinear, removeNonlinear], 2);
        var constraintNote = StudioUI.Note("Constraints need a solver that supports them (marked in the solver list).");
        var constraintBody = StudioUI.Column([linearTitle, Linear, nonlinearTitle, Nonlinear, constraintNote], 6);

        AutomationProperties.SetName(SolverPopup, "Solver");
        SolverPopup.SelectionChanged += (_, _) => SolverChanged();
        solverWarning.Foreground = Theme.Amber.Brush;
        solverHelp.MaxWidth = 480;
        solverWarning.MaxWidth = 480;
        Options.LabelWidth = 150;
        Options.OnChange = (name, value) =>
            Edit($"Change {name.Replace('_', ' ')}", $"option.{name}", next => next.Options[name] = value?.DeepClone());
        ToolTipService.SetToolTip(loss, "Robust losses reduce the influence of outliers (least-squares solvers only)");
        loss.SelectionChanged += (_, _) =>
        {
            if (updating || loss.SelectedIndex < 0) return;
            var value = OptimizerSpec.Losses[loss.SelectedIndex];
            Edit("Change Robust Loss", next => next.Loss = value);
        };
        ToolTipService.SetToolTip(multistart, "Number of starts (0 or 1: only the start values). Further starts are seeded "
                                              + "Latin-hypercube points inside the bounds (unbounded: start ± 10·scale).");
        ToolTipService.SetToolTip(confidence, "Confidence level of the parameter intervals (for example 0.95)");
        AutomationProperties.SetName(multistart, "Multi-start count");
        AutomationProperties.SetName(multistartSeed, "Multi-start seed");
        AutomationProperties.SetName(confidence, "Confidence level");
        OnCommit(multistart, text => CommitWhole(multistart, text, value => Edit("Change Multi-start", next => next.MultistartCount = value)));
        OnCommit(multistartSeed, text => CommitWhole(multistartSeed, text,
                                                     value => Edit("Change Multi-start Seed", next => next.MultistartSeed = value)));
        OnCommit(confidence, text =>
        {
            if (StudioFormatting.ParseNumber(text) is { } value && value > 0 && value < 1)
            {
                confidence.Foreground = Theme.Text.Brush;
                Edit("Change Confidence Level", next => next.Confidence = value);
            }
            else
            {
                confidence.Foreground = Theme.Danger.Brush;
                ToolTipService.SetToolTip(confidence, "Enter a level between 0 and 1, for example 0.95");
            }
        });
        var solverForm = StudioUI.Form([("Solver", SolverPopup), ("", solverHelp), ("", solverWarning)], 150);
        startForm = StudioUI.Form([
            ("Robust loss", loss),
            ("Multi-start", StudioUI.Row([multistart, StudioUI.Label("Seed", 11.5, foreground: StudioUI.Muted), multistartSeed])),
            ("Confidence level", confidence),
        ], 150);
        var optionsTitle = StudioUI.Label("Solver options", 12, FontWeights.SemiBold);
        var solverBody = StudioUI.Column([solverForm, optionsTitle, Options, startForm], 10);

        var (scroll, stack) = StudioUI.ScrollingColumn();
        stack.Children.Add(DiagnosticsView);
        stack.Children.Add(StudioUI.Section("Parameters", StudioGlyphs.Sliders, parameterBody, [addParameter, removeParameter]));
        stack.Children.Add(StudioUI.Section("Constraints", StudioGlyphs.List, constraintBody));
        stack.Children.Add(StudioUI.Section("Solver", StudioGlyphs.Settings, solverBody));
        Children.Add(scroll);
    }

    public override void Update(OptimizerPaneState state)
    {
        updating = true;
        spec = state.Spec;
        library = state.Library;
        Parameters.SetRows(spec.Parameters.Select(parameter => (IReadOnlyList<string>)[
            parameter.Name, NumberText(parameter.Initial), NumberText(parameter.Lower), NumberText(parameter.Upper),
            parameter.Fixed ? "1" : "0", NumberText(parameter.Scale)]));
        Linear.SetRows(spec.Linear.Select(item => (IReadOnlyList<string>)[item.Text, item.Sense, NumberText(item.Rhs)]));
        Nonlinear.SetRows(spec.Nonlinear.Select(item => (IReadOnlyList<string>)[item.Expression, item.Sense, NumberText(item.Rhs)]));
        UpdateSolver();
        DiagnosticsView.Show(state.Check?.DiagnosticsFor("parameters", spec.Mode) ?? []);
        updating = false;
    }

    // MARK: Solver

    private void UpdateSolver()
    {
        var signature = $"{spec.Mode}|{spec.HasBounds}|{spec.HasLinear}|{spec.HasNonlinear}|{spec.FreeCount}|{library.Solvers.Count}|{spec.Solver}";
        if (signature != menuSignature)
        {
            menuSignature = signature;
            RebuildSolverMenu();
        }
        var solver = library.Solver(spec.Solver);
        solverHelp.Text = solver?.Help ?? (library.Solvers.Count == 0 ? "Loading the solver library…" : "");
        if (solver?.Incompatibility(spec) is { } reason)
        {
            solverWarning.Text = $"{reason}. Choose another solver.";
            solverWarning.Visibility = Visibility.Visible;
        }
        else
        {
            solverWarning.Visibility = Visibility.Collapsed;
        }
        var values = spec.Options.ToDictionary(pair => pair.Key, pair => pair.Value);
        if (shownSolver != spec.Solver || Options.Schema.Count != (solver?.Options.Count ?? 0))
        {
            shownSolver = spec.Solver;
            Options.Rebuild(solver?.Options ?? [], values);
        }
        else
        {
            var changed = values.Where(pair => !StudioJson.Same(Options.Values.GetValueOrDefault(pair.Key), pair.Value))
                .ToDictionary(pair => pair.Key, pair => pair.Value);
            if (changed.Count > 0) Options.SetValues(changed);
        }
        var leastSquares = solver?.Family == "least_squares";
        StudioUI.SetRowVisible(startForm, 0, spec.IsFit && leastSquares);
        loss.SelectedIndex = Math.Max(0, Array.IndexOf(OptimizerSpec.Losses, spec.Loss));
        ShowText(multistart, spec.MultistartCount.ToString(System.Globalization.CultureInfo.InvariantCulture));
        ShowText(multistartSeed, spec.MultistartSeed.ToString(System.Globalization.CultureInfo.InvariantCulture));
        ShowText(confidence, StudioFormatting.Number(spec.Confidence, 6));
    }

    private void RebuildSolverMenu()
    {
        var wasUpdating = updating;
        updating = true;
        SolverPopup.Items.Clear();
        solverIds = [];
        foreach (var (familyId, familyTitle) in OptimizerLibrary.Families)
        {
            var solvers = library.Solvers.Where(solver => solver.Family == familyId).ToList();
            if (solvers.Count == 0) continue;
            SolverPopup.Items.Add(new ComboBoxItem
            {
                Content = familyTitle.ToUpperInvariant(), IsEnabled = false, FontSize = 10.5, FontWeight = FontWeights.Bold,
            });
            solverIds.Add(null);
            foreach (var solver in solvers)
            {
                var reason = solver.Incompatibility(spec);
                var item = new ComboBoxItem
                {
                    Content = solver.Label, IsEnabled = reason is null || solver.Id == spec.Solver, Padding = new Thickness(22, 5, 10, 6),
                };
                ToolTipService.SetToolTip(item, reason is null ? solver.Help : $"{reason}.");
                AutomationProperties.SetName(item, reason is null ? solver.Label : $"{solver.Label} ({reason})");
                SolverPopup.Items.Add(item);
                solverIds.Add(solver.Id);
            }
        }
        if (library.Solver(spec.Solver) is null)
        {
            SolverPopup.Items.Add(new ComboBoxItem { Content = spec.Solver });
            solverIds.Add(spec.Solver);
        }
        SolverPopup.SelectedIndex = solverIds.IndexOf(spec.Solver);
        updating = wasUpdating;
    }

    private void SolverChanged()
    {
        if (updating) return;
        var index = SolverPopup.SelectedIndex;
        if (index < 0 || index >= solverIds.Count || solverIds[index] is not { } id || id == spec.Solver) return;
        Edit("Change Solver", next =>
        {
            next.Solver = id;
            next.Options = [];
        });
    }

    private static void CommitWhole(TextBox field, string text, Action<int> commit)
    {
        if (int.TryParse(text.Trim(), out var value) && value >= 0)
        {
            field.Foreground = Theme.Text.Brush;
            commit(value);
        }
        else
        {
            field.Foreground = Theme.Danger.Brush;
            ToolTipService.SetToolTip(field, "Enter a whole number ≥ 0");
        }
    }

    // MARK: Parameters

    private string? ValidateParameter(int row, string column, string text)
    {
        var trimmed = text.Trim();
        switch (column)
        {
            case "name":
                if (!OptimizerSpec.IsIdentifier(trimmed)) return "Use letters, digits and _ (not starting with a digit)";
                if (spec.Parameters.Where((_, index) => index != row).Any(parameter => parameter.Name == trimmed))
                {
                    return $"{trimmed} is already a parameter";
                }
                if (spec.Inputs.Contains(trimmed) || spec.Outputs.Contains(trimmed)) return $"{trimmed} is a data variable";
                return null;
            case "initial":
                return StudioFormatting.ParseNumber(trimmed) is { } value && double.IsFinite(value) ? null : "Enter a finite start value";
            case "lower" or "upper":
                if (trimmed.Length == 0) return null;
                return StudioFormatting.ParseNumber(trimmed) is null ? "Enter a number or leave empty (unbounded)" : null;
            case "scale":
                if (trimmed.Length == 0) return null;
                return StudioFormatting.ParseNumber(trimmed) is { } scale && scale > 0 && double.IsFinite(scale) ? null : "Enter a positive scale";
            default:
                return null;
        }
    }

    private void CommitParameter(int row, string column, string text)
    {
        if (row < 0 || row >= spec.Parameters.Count) return;
        var trimmed = text.Trim();
        double? bound = StudioFormatting.ParseNumber(trimmed) is { } number && double.IsFinite(number) ? number : null;
        switch (column)
        {
            case "name":
                var old = spec.Parameters[row].Name;
                if (old == trimmed) return;
                Edit("Rename Parameter", next => next.RenameParameter(old, trimmed));
                break;
            case "initial":
                if (StudioFormatting.ParseNumber(trimmed) is not { } value) return;
                Edit("Change Start Value", $"parameter.{row}.initial", next => next.Parameters[row].Initial = value);
                break;
            case "lower":
                Edit("Change Lower Bound", next => next.Parameters[row].Lower = bound);
                break;
            case "upper":
                Edit("Change Upper Bound", next => next.Parameters[row].Upper = bound);
                break;
            case "fixed":
                Edit(text == "1" ? "Fix Parameter" : "Free Parameter", next => next.Parameters[row].Fixed = text == "1");
                break;
            case "scale":
                Edit("Change Scale", next => next.Parameters[row].Scale = bound ?? 1.0);
                break;
        }
    }

    private void AddParameter()
    {
        var index = spec.Parameters.Count + 1;
        while (spec.ParameterNames.Contains($"p{index}")) index += 1;
        var name = $"p{index}";
        Edit("Add Parameter", next => next.Parameters.Add(new OptimizerParameter(name)));
        var row = spec.Parameters.Count - 1;
        DispatcherQueue.TryEnqueue(() => Parameters.EditCell(row, "name"));
    }

    private void RemoveParameter()
    {
        if (Parameters.SelectedRow is not { } row || row >= spec.Parameters.Count) return;
        Edit("Remove Parameter", next =>
        {
            var name = next.Parameters[row].Name;
            next.Parameters.RemoveAt(row);
            foreach (var item in next.Linear) item.Terms.RemoveAll(term => term.Name == name);
        });
    }

    // MARK: Constraints

    private string? ValidateConstraint(string column, string text)
    {
        var trimmed = text.Trim();
        switch (column)
        {
            case "terms":
                var (terms, error) = OptimizerLinearConstraint.Parse(trimmed);
                if (error is not null) return error;
                return terms!.FirstOrDefault(term => !spec.ParameterNames.Contains(term.Name)) is { } unknown
                    ? $"{unknown.Name} is not a parameter" : null;
            case "expression":
                return trimmed.Length == 0 ? "Enter an expression of the parameters" : null;
            case "rhs":
                return StudioFormatting.ParseNumber(trimmed) is { } value && double.IsFinite(value) ? null : "Enter a finite number";
            default:
                return null;
        }
    }

    private void CommitLinear(int row, string column, string text)
    {
        if (row < 0 || row >= spec.Linear.Count) return;
        switch (column)
        {
            case "terms":
                if (OptimizerLinearConstraint.Parse(text).Terms is not { } terms) return;
                Edit("Change Linear Constraint", next => next.Linear[row].Terms = terms);
                break;
            case "sense":
                Edit("Change Constraint Sense", next => next.Linear[row].Sense = text);
                break;
            case "rhs":
                if (StudioFormatting.ParseNumber(text) is not { } value) return;
                Edit("Change Right Side", next => next.Linear[row].Rhs = value);
                break;
        }
    }

    private void CommitNonlinear(int row, string column, string text)
    {
        if (row < 0 || row >= spec.Nonlinear.Count) return;
        switch (column)
        {
            case "expression":
                Edit("Change Nonlinear Constraint", next => next.Nonlinear[row].Expression = text.Trim());
                break;
            case "sense":
                Edit("Change Constraint Sense", next => next.Nonlinear[row].Sense = text);
                break;
            case "rhs":
                if (StudioFormatting.ParseNumber(text) is not { } value) return;
                Edit("Change Right Side", next => next.Nonlinear[row].Rhs = value);
                break;
        }
    }

    private void AddLinear()
    {
        var terms = spec.Parameters.Take(2).Select(parameter => new OptimizerLinearConstraint.Term(parameter.Name, 1)).ToList();
        Edit("Add Linear Constraint", next => next.Linear.Add(new OptimizerLinearConstraint(terms, "<=", 1)));
        var row = spec.Linear.Count - 1;
        DispatcherQueue.TryEnqueue(() => Linear.EditCell(row, "terms"));
    }

    private void RemoveLinear()
    {
        if (Linear.SelectedRow is not { } row || row >= spec.Linear.Count) return;
        Edit("Remove Linear Constraint", next => next.Linear.RemoveAt(row));
    }

    private void AddNonlinear()
    {
        var expression = string.Join("*", spec.ParameterNames.Take(2));
        Edit("Add Nonlinear Constraint",
             next => next.Nonlinear.Add(new OptimizerNonlinearConstraint(expression.Length == 0 ? "p1**2" : expression, "<=", 1)));
        var row = spec.Nonlinear.Count - 1;
        DispatcherQueue.TryEnqueue(() => Nonlinear.EditCell(row, "expression"));
    }

    private void RemoveNonlinear()
    {
        if (Nonlinear.SelectedRow is not { } row || row >= spec.Nonlinear.Count) return;
        Edit("Remove Nonlinear Constraint", next => next.Nonlinear.RemoveAt(row));
    }
}
