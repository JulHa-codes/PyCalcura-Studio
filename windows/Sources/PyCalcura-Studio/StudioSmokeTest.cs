using System.Text.Json;
using System.Text.Json.Nodes;

namespace PyCalcuraStudio;

/// `--smoke-tool optimizer`: scripted check of Optimizer Studio (the counterpart of StudioSmokeTest.swift).
///
/// It starts once Python is ready: `Foundation` checks the shared IStudioHost path (script tab, Run of a saved file, job
/// events, busy state, Stop, job_status), then the optimizer steps put data in the console, edit the problem (check, "Add
/// as Parameters", undo/redo), save, run the fit with validation, profile a parameter, open a figure, stop a long run
/// and reopen the saved definition script. The result goes through MainWindow.FinishSmoke.
///
/// Network Lab adds its check in a second part of this partial class (StudioSmokeTest.Network.cs) using `Host`,
/// `Foundation`, `Wait`, `Check` and `Directory`, started from `MainWindow.StartNetworkSmoke`.
public sealed partial class StudioSmokeTest(StudioSmokeTest.Host host)
{
    /// What the check needs from the IDE.
    /// Studio: the IStudioHost (the main window). Console: sends a console line, returns an error or null.
    /// Busy: whether the session is busy. Step: names the current step (for timeouts). Finish: ends the smoke run with an
    /// error, or with null and the success line.
    public sealed record Host(MainWindow Studio, Func<string, Task<string?>> Console, Func<bool> Busy, Action<string> Step,
                              Action<string?, string> Finish, Action<string> UseDirectory);

    public sealed class Failure(string message) : Exception(message);

    /// A fresh temporary directory for files written by the check.
    public string Directory { get; private set; } = "";

    private void Prepare(string tool)
    {
        Directory = Path.Combine(Path.GetTempPath(), $"pycalcura-studio-{tool}-smoke-{Guid.NewGuid()}");
        System.IO.Directory.CreateDirectory(Directory);
        host.UseDirectory(Directory);
    }

    public static void Check(bool condition, string message)
    {
        if (!condition) throw new Failure(message);
    }

    /// Polls `condition` every 50 ms (default up to 10 s), or fails.
    public async Task Wait(string what, Func<bool> condition, int attempts = 200)
    {
        host.Step(what);
        for (var attempt = 0; attempt < attempts; attempt++)
        {
            if (condition()) return;
            await Task.Delay(50);
        }
        throw new Failure($"Waiting for {what} timed out");
    }

    // MARK: Optimizer Studio

    public async void RunOptimizer()
    {
        try
        {
            Prepare("optimizer");
            var studio = host.Studio;
            var controller = studio.OpenOptimizer(null, null);
            await Wait("optimizer window", () => controller.Visible);
            Check(controller.Title.StartsWith("Optimizer Studio — ", StringComparison.Ordinal), $"Unexpected window title: {controller.Title}");
            List<string> steps = ["window", .. await Foundation(controller.StudioTag)];
            await OptimizerFit(controller, steps);
            await OptimizerSave(controller, steps);
            await OptimizerProfile(controller, steps);
            await OptimizerStop(controller, steps);
            await OptimizerParse(controller, steps);
            host.Finish(null, $"PYCALCURA_STUDIO_SMOKE_OK optimizer {string.Join(" ", steps)}");
        }
        catch (Exception error)
        {
            host.Finish($"optimizer: {error.Message}", "");
        }
    }

    /// Data in the console, model with "Add as Parameters", undo/redo (STUDIO.md, Optimizer Studio).
    private async Task OptimizerFit(OptimizerWindow controller, List<string> steps)
    {
        controller.TestUse(Directory);
        var data = "import numpy as np; t = np.linspace(0, 4, 60); "
                   + "y = 2.0*np.exp(-1.3*t) + 0.5 + 0.01*np.random.default_rng(3).standard_normal(60)";
        if (await host.Console(data) is { } consoleError) throw new Failure($"Console: {consoleError}");
        await Wait("workspace data", () =>
        {
            var names = host.Studio.StudioVariables.Select(variable => variable.Name).ToHashSet();
            return names.Contains("t") && names.Contains("y") && !host.Busy();
        });
        steps.Add("data");
        controller.TestEdit("Smoke Data", spec =>
        {
            spec.Inputs = ["t"];
            spec.Outputs = ["y"];
            spec.Model.Expression = "a*exp(-k*t) + c";
            spec.Parameters = [];
        });
        controller.CheckNow();
        await Wait("check of the model", () => controller.CheckIsCurrent, 300);
        var check = controller.Check;
        Check(check is not null && check.Unknown.ToHashSet().SetEquals(["a", "k", "c"]) && check.Inputs.SequenceEqual(["t"]),
              $"Unexpected check names: {string.Join(",", check?.Unknown ?? [])} "
              + $"{string.Join("; ", check?.Diagnostics.Select(item => item.Message) ?? [])}");
        steps.Add("check");
        var added = controller.TestAddUnknownParameters();
        Check(added.SequenceEqual(["a", "k", "c"]) && controller.Problem.Spec.ParameterNames.SequenceEqual(["a", "k", "c"]),
              $"Add as Parameters gave {string.Join(",", added)} / {string.Join(",", controller.Problem.Spec.ParameterNames)}");
        steps.Add("add-parameters");
        controller.TestEdit("Smoke Start", spec => spec.Parameters[0].Initial = 1.5);
        controller.Undo();
        var undone = controller.Problem.Spec.Parameters[0].Initial;
        controller.Redo();
        Check(undone == 1.0 && controller.Problem.Spec.Parameters[0].Initial == 1.5,
              $"Undo/redo of a start value: {undone} / {controller.Problem.Spec.Parameters[0].Initial}");
        steps.Add("undo");
        controller.CheckNow();
        await Wait("check without errors", () => controller.CheckIsCurrent, 300);
        Check(controller.Check is { HasErrors: false }, $"Check errors: {Errors(controller)}");
    }

    private static string Errors(OptimizerWindow controller) =>
        string.Join("; ", controller.Check?.Errors.Select(item => item.Message) ?? []);

    /// Save, then Run with validation.
    private async Task OptimizerSave(OptimizerWindow controller, List<string> steps)
    {
        host.Step("save");
        var saved = await controller.Save();
        var problem = controller.Problem;
        var missing = new[] { problem.ProblemPath, problem.RunPath, problem.ValidatePath, problem.DataPath }
            .Where(path => !File.Exists(path)).Select(Path.GetFileName).ToList();
        Check(saved && missing.Count == 0 && !problem.IsDirty && controller.Path is { } path && MainWindow.SamePath(path, problem.ProblemPath),
              $"Save: saved={saved} missing={string.Join(",", missing)} dirty={problem.IsDirty}");
        steps.Add("save");
        await Shoot(controller, "data");
        await Shoot(controller, "model");
        await Shoot(controller, "parameters");
        controller.Run();
        await Wait("fit run and report",
                   () => controller.IsIdle && controller.LastJobStatus is not null && controller.Report is not null && !host.Busy(), 1200);
        var report = controller.Report!;
        Check(controller.LastJobStatus is "finished" or "converged" && report.Str("status") == "converged",
              $"Run ended with job {controller.LastJobStatus ?? "none"}, report {report.Str("status") ?? "none"}: {report.Str("message")}");
        steps.Add("run-fit");
        var r2 = StudioFormatting.Double(report.Obj("metrics")?.Obj("train")?["r2"]) ?? 0;
        var estimates = new Dictionary<string, double>();
        foreach (var row in report.Objects("params"))
        {
            if (row.Str("name") is { } name && StudioFormatting.Double(row["estimate"]) is { } estimate) estimates[name] = estimate;
        }
        var truth = new Dictionary<string, double> { ["a"] = 2.0, ["k"] = 1.3, ["c"] = 0.5 };
        var close = truth.All(pair => estimates.TryGetValue(pair.Key, out var value) && Math.Abs(value - pair.Value) < 0.05);
        Check(r2 > 0.99 && close && controller.ValidationPane.ParametersTable.Rows.Count == 3 && controller.SelectedStep == "validation"
              && controller.ValidationPane.Parity.Xs.Count == 60,
              $"Validation: R²={r2} estimates={string.Join(",", estimates.Select(pair => $"{pair.Key}={pair.Value}"))} "
              + $"rows={controller.ValidationPane.ParametersTable.Rows.Count} step={controller.SelectedStep}");
        steps.Add("validation");
        await Shoot(controller, "run");
        await Shoot(controller, "validation");
    }

    /// Profile of a parameter (a job inside its own request) and a figure.
    private async Task OptimizerProfile(OptimizerWindow controller, List<string> steps)
    {
        controller.Profile("k");
        await Wait("profile of k", () => controller.IsIdle && controller.LastProfile is not null && !host.Busy(), 1200);
        var values = controller.LastProfile?.Arr("values")?.Count ?? 0;
        Check(values >= 5 && controller.LastProfile?["threshold"] is not null && controller.ValidationPane.ProfileResult is not null,
              $"Profile: {controller.LastProfile?.ToJsonString()}");
        steps.Add("profile");
        controller.OpenFigures(["parity"]);
        await Wait("figures", () => controller.IsIdle && controller.LastFigures.Count > 0 && !host.Busy(), 400);
        steps.Add("figures");
    }

    /// A long genetic-algorithm run stopped from the window keeps its best point.
    private async Task OptimizerStop(OptimizerWindow controller, List<string> steps)
    {
        controller.TestEdit("Smoke Long Run", spec =>
        {
            spec.Solver = "ga";
            spec.Options = new Dictionary<string, JsonNode?> { ["population"] = 400, ["generations"] = 100_000, ["seed"] = 0 };
        });
        controller.CheckNow();
        await Wait("check of the long run", () => controller.CheckIsCurrent, 300);
        Check(controller.Check is { HasErrors: false }, $"Check errors: {Errors(controller)}");
        controller.Run();
        await Wait("long run progress", () => controller.RunProgress.Step > 0 && controller.LastJobStatus is null, 600);
        controller.Stop();
        await Wait("stopped run", () => controller.IsIdle && controller.LastJobStatus is not null && !host.Busy()
                                        && controller.Report?.Str("solver") == "ga", 1200);
        Check(controller.LastJobStatus == "stopped" && controller.Report?.Str("status") == "stopped",
              $"Long run ended with job {controller.LastJobStatus ?? "none"}, report {controller.Report?.Str("status") ?? "none"}");
        steps.Add("stop-run");
    }

    /// Closes the window and opens the saved definition script like Open in Studio (optim_parse).
    private async Task OptimizerParse(OptimizerWindow controller, List<string> steps)
    {
        Check(controller.Path is not null && !controller.Problem.IsDirty, "The problem is not saved");
        var path = controller.Path!;
        var expected = controller.Problem.Spec.Clone();
        controller.CloseNow();
        var reopened = host.Studio.OpenOptimizer(path, null);
        Check(reopened != controller, "Open in Studio reused the closed window");
        reopened.Testing = true;
        await Wait("parsed definition script", () => reopened.IsLoaded && reopened.IsIdle, 300);
        var spec = reopened.Problem.Spec;
        Check(spec.Name == expected.Name && spec.Model.Expression == expected.Model.Expression
              && spec.ParameterNames.SequenceEqual(expected.ParameterNames) && spec.Solver == "ga" && spec.Inputs.SequenceEqual(["t"])
              && !reopened.Problem.IsDirty && reopened.Edits(path),
              $"Parsed spec differs: {spec.ToJson().ToJsonString()}");
        reopened.CloseNow();
        steps.Add("parse");
    }

    /// Renders a pane to PYCALCURA_STUDIO_SMOKE_SHOTS (when set), in the current Windows theme.
    private static async Task Shoot(OptimizerWindow controller, string step)
    {
        if (Environment.GetEnvironmentVariable("PYCALCURA_STUDIO_SMOKE_SHOTS") is not { Length: > 0 } folder) return;
        System.IO.Directory.CreateDirectory(folder);
        var previous = controller.SelectedStep ?? "data";
        await controller.TestRender(step, Path.Combine(folder, $"optim-{step}.png"));
        controller.ShowPane(previous);
    }

    // MARK: Shared foundation

    /// Shows a job script in an editor tab, runs it through `StudioRunScript`, follows the job in the session state,
    /// stops it with `StudioStop` and checks the workspace afterwards. Returns the step names.
    public async Task<List<string>> Foundation(string tag)
    {
        var studio = host.Studio;
        var path = Path.Combine(Directory, "smoke_job.py");
        var script = string.Join("\n",
            "import time",
            "from pycalcura_studio import jobs",
            "smoke_job_status = \"running\"",
            "try:",
            $"    with jobs.begin(\"optimizer\", \"Smoke job\", total=2000, tag={JsonSerializer.Serialize(tag)}) as job:",
            "        for step in range(1, 2001):",
            "            time.sleep(0.005)",
            "            job.report(step, fun=1.0 / step, best=1.0 / step, violation=0.0, params={}, start=0)",
            "    smoke_job_status = \"finished\"",
            "except jobs.JobStopped:",
            "    smoke_job_status = \"stopped\"",
            "") + "\n";
        host.Step("script tab");
        var editor = studio.StudioShowScript(path, script, reveal: false);
        Check(editor is not null && editor.Text == script && !editor.IsDirty && editor.Path is not null,
              "The job script did not open as a saved editor tab");
        // A second show with new text replaces the open tab's text and keeps it saved.
        var updated = script + "smoke_job_marker = 1\n";
        Check(studio.StudioShowScript(path, updated, reveal: false) == editor && editor!.Text == updated && !editor.IsDirty,
              "Showing new text did not refresh the open tab");
        var sawJob = false;
        using var observation = studio.StudioObserve(change =>
        {
            if (change is StudioChange.Session(var state) && state.JobRunning && state.JobTag == tag) sawJob = true;
        });
        Reply? outcome = null;
        Check(studio.StudioRunScript(path, reply => outcome = reply), "StudioRunScript refused to run");
        await Wait("job progress", () => (studio.StudioJob?.Step ?? 0) > 0);
        Check(host.Busy() && !studio.StudioSession.CanRun, "The IDE is not busy during the job");
        _ = studio.StudioStop();
        await Wait("run to return", () => outcome is not null, 400);
        Check(outcome!.Value.Error is null, $"Run failed: {outcome.Value.Message}");
        var names = studio.StudioVariables.Select(variable => variable.Name).ToHashSet();
        Check(sawJob && studio.StudioJob is null && !host.Busy() && names.Contains("smoke_job_status") && names.Contains("smoke_job_marker"),
              $"Job state after the run: job={sawJob} variables={string.Join(",", names.Order())}");
        var status = await studio.StudioRequest("job_status");
        Check(status.Ok && status.Result.Str("status") == "stopped" && status.Result.Str("tag") == tag,
              $"job_status after Stop: {(status.Ok ? status.Result.ToJsonString() : status.Message)}");
        return ["script-tab", "run", "job-events", "busy", "stop", "job-status"];
    }
}
