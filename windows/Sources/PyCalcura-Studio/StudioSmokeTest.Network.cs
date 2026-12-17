using System.Globalization;
using System.Text.Json.Nodes;
using Windows.Foundation;

namespace PyCalcuraStudio;

/// `--smoke-tool network` (the counterpart of StudioSmokeTest+Network.swift): data from the console, a graph built
/// through the drop path, connection rules, undo/redo, copy and paste, live shapes from `nn_check`, Save, a short
/// training with job events and validation, a long training stopped by the user, and reopening the saved definition
/// script. With PYCALCURA_STUDIO_SMOKE_SHOTS=<folder> it also renders every step to PNG.
public sealed partial class StudioSmokeTest
{
    public async void RunNetwork()
    {
        var clipboard = NetworkClipboard.UseSystem;
        try
        {
            Prepare("network");
            NetworkClipboard.UseSystem = false;
            var controller = host.Studio.OpenNetwork(null, null);
            await Wait("network window", () => controller.Visible);
            Check(controller.Title.StartsWith("Network Lab — ", StringComparison.Ordinal), $"Unexpected window title: {controller.Title}");
            controller.Testing = true;
            controller.DirectoryOverride = Directory;
            List<string> steps = ["window", .. await Foundation(controller.StudioTag)];
            await NetworkData(steps);
            await NetworkGraph(controller, steps);
            await NetworkSave(controller, steps);
            await NetworkTrain(controller, steps);
            await NetworkShots(controller);
            await NetworkStop(controller, steps);
            await NetworkReopen(controller, steps);
            host.Finish(null, $"PYCALCURA_STUDIO_SMOKE_OK network {string.Join(" ", steps)}");
        }
        catch (Exception error)
        {
            host.Finish($"network: {error.Message}", "");
        }
        finally
        {
            NetworkClipboard.UseSystem = clipboard;
        }
    }

    private async Task NetworkData(List<string> steps)
    {
        var source = "import numpy as np; _g = np.random.default_rng(0); _t = _g.uniform(0, np.pi, 300); "
                     + "nn_X = np.vstack([np.c_[np.cos(_t), np.sin(_t)], np.c_[1 - np.cos(_t), 0.5 - np.sin(_t)]]) "
                     + "+ _g.normal(0, 0.1, (600, 2)); nn_labels = np.array(['upper'] * 300 + ['lower'] * 300)";
        if (await host.Console(source) is { } consoleError) throw new Failure($"Console: {consoleError}");
        await Wait("workspace data", () =>
        {
            var names = host.Studio.StudioVariables.Select(variable => variable.Name).ToHashSet();
            return names.Contains("nn_X") && names.Contains("nn_labels") && !host.Busy();
        });
        steps.Add("data");
    }

    private async Task<List<string>> NetworkGraph(NetworkWindow controller, List<string> steps)
    {
        var network = controller.Network;
        await controller.TestSetData(["nn_X"], ["nn_labels"], "classification");
        Check(network.Task == "classification" && network.Nodes.Any(node => node.Type == "ClassificationHead")
              && network.Nodes.All(node => node.Type != "RegressionHead"),
              $"The task change did not install a classification network: {string.Join(",", network.Nodes.Select(node => node.Type))}");
        controller.TestShowStep("architecture");
        controller.TestClearGraph();
        Check(network.Nodes.Count == 0 && network.Edges.Count == 0, $"Clearing the graph left {network.Nodes.Count} layers");
        string[] types = ["FeatureInput", "Dense", "Dense", "ClassificationHead"];
        var ids = new List<string>();
        for (var index = 0; index < types.Length; index++)
        {
            var id = controller.TestDropLayer(types[index], new Point(340, 72 + index * 120));
            Check(id is not null, $"Dropping {types[index]} inserted nothing");
            ids.Add(id!);
        }
        Check(network.Nodes.Select(node => node.Type).SequenceEqual(types)
              && network.Nodes.Select(node => node.Name).SequenceEqual(["input", "dense_1", "dense_2", "output"]),
              $"Dropped layers: {string.Join(",", network.Nodes.Select(node => $"{node.Type}:{node.Name}"))}");
        controller.TestSetProp(ids[1], "units", 32);
        controller.TestSetProp(ids[2], "units", 16);
        var canvas = controller.Architecture.Canvas;
        for (var index = 0; index + 1 < ids.Count; index++)
        {
            Check(canvas.Connect(ids[index], ids[index + 1]), $"Could not connect {ids[index]} to {ids[index + 1]}");
        }
        // Invalid edges are refused: into an input layer, out of a head, a cycle, a duplicate.
        Check(!canvas.Connect(ids[1], ids[0]) && !canvas.Connect(ids[3], ids[1]) && !canvas.Connect(ids[2], ids[1])
              && !canvas.Connect(ids[0], ids[1]), "An invalid connection was accepted");
        Check(network.Edges.Count == 3, $"Expected 3 connections, found {network.Edges.Count}");
        controller.Undo();
        Check(network.Edges.Count == 2, $"Undo left {network.Edges.Count} connections");
        controller.Redo();
        Check(network.Edges.Count == 3 && Json.AsInt(network.Node(ids[1])?.Props.GetValueOrDefault("units")) == 32,
              "Redo did not restore the network");
        // Copy and paste through the process-local clipboard, then undo it.
        canvas.Select([ids[1], ids[2]]);
        Check(canvas.CopySelection(), "Copy found no selection");
        var pasted = await canvas.PasteFragment();
        Check(pasted.Count == 2 && network.Nodes.Count == 6 && network.Edges.Count == 4,
              $"Copy and paste: {network.Nodes.Count} layers, {network.Edges.Count} connections");
        controller.Undo();
        Check(network.Nodes.Count == 4, $"Undo of paste left {network.Nodes.Count} layers");
        controller.Arrange();
        steps.AddRange(["task", "drop", "connect", "edge-rules", "undo", "paste", "arrange"]);
        await Wait("layer shapes", () => controller.Check is { HasErrors: false } check && ids.All(id => check.Nodes.GetValueOrDefault(id)?.Shape is not null),
                   400);
        var nodes = controller.Check!.Nodes;
        Check(nodes[ids[1]].Shape!.SequenceEqual([32]) && nodes[ids[3]].Shape!.SequenceEqual([2]) && controller.Check.TotalParams > 0,
              $"Unexpected shapes: {string.Join("; ", nodes.Select(pair => $"{pair.Key}={pair.Value.ShapeText}"))}");
        steps.Add("shapes");
        return ids;
    }

    private async Task NetworkSave(NetworkWindow controller, List<string> steps)
    {
        controller.TestSetTraining(new() { ["epochs"] = 150, ["learning_rate"] = 0.01, ["batch_size"] = 32, ["early_stopping.patience"] = 40 });
        await Wait("session for Save", () => !host.Busy() && host.Studio.StudioSession.Ready);
        Check(await controller.Save(), $"Save failed: {controller.StatusText}");
        var name = controller.Network.Name;
        string[] expected = [$"{name}_net.py", $"{name}_train.py", $"{name}_validate.py", $"{name}_data.npz"];
        var written = controller.SavedFiles.Select(Path.GetFileName).ToList();
        Check(expected.All(written.Contains) && controller.SavedFiles.All(File.Exists)
              && Path.GetFileName(controller.Path) == $"{name}_net.py" && !controller.IsDirty,
              $"Saved files: {string.Join(", ", written)} dirty={controller.IsDirty}");
        await Wait("check after save", () => controller.CanTrain);
        steps.Add("save");
    }

    private async Task NetworkTrain(NetworkWindow controller, List<string> steps)
    {
        controller.Train();
        await Wait("training start", () => controller.TrainingRun, 100);
        await Wait("training to finish", () => !controller.TrainingRun && controller.Report is not null, 2400);
        var events = controller.JobEvents;
        Check(events.Contains("job_started") && events.Contains("job_progress") && events.Contains("job_finished"),
              $"Job events: {string.Join(",", events)}");
        var status = controller.ProgressPane.Status;
        Check(status is NetworkProgressPane.TrainingStatus.Finished or NetworkProgressPane.TrainingStatus.EarlyStopped,
              $"Training status: {NetworkProgressPane.Text(status)}");
        Check(controller.ProgressPane.LossChart.Points("loss").X.Count > 0, "No loss curve");
        var metrics = controller.Report.Obj("metrics");
        var split = metrics.Obj("test") ?? metrics.Obj("validation");
        var accuracy = StudioFormatting.Double(split?["accuracy"]);
        Check(accuracy is > 0.85, $"Accuracy too low: {split?.ToJsonString() ?? "none"}");
        Check(controller.ValidationPane.HasConfusionMatrix && controller.ValidationPane.Confusion.Matrix.Count == 2, "No confusion matrix");
        Check(controller.SelectedStep == "validation", "Validation step not shown");
        steps.AddRange(["train", "job-events", "progress", "report", "accuracy=" + accuracy!.Value.ToString("F3", CultureInfo.InvariantCulture),
                        "confusion"]);
    }

    private async Task NetworkStop(NetworkWindow controller, List<string> steps)
    {
        controller.TestSetTraining(new() { ["epochs"] = 100_000, ["early_stopping.enabled"] = false });
        await Wait("session for the long run", () => controller.CanTrain);
        var before = controller.JobEvents.Count;
        controller.Train();
        await Wait("long training start", () => controller.TrainingRun, 100);
        await Wait("long training progress", () => controller.ProgressPane.Status == NetworkProgressPane.TrainingStatus.Running
                                                    && controller.JobEvents.Skip(before).Contains("job_progress")
                                                    && (host.Studio.StudioJob?.Step ?? 0) >= 2, 800);
        controller.StopTraining();
        await Wait("training to stop", () => !controller.TrainingRun && controller.Report is not null, 800);
        Check(controller.ProgressPane.Status == NetworkProgressPane.TrainingStatus.Stopped && controller.Report.Str("status") == "stopped",
              $"After Stop: {NetworkProgressPane.Text(controller.ProgressPane.Status)}, report {controller.Report.Str("status") ?? "none"}");
        steps.Add("stop");
    }

    /// Opens the saved definition script in a second window (file → `nn_parse`) and compares the network.
    private async Task NetworkReopen(NetworkWindow controller, List<string> steps)
    {
        Check(controller.Path is not null, "No definition script");
        var path = controller.Path!;
        var original = controller.Network;
        var reopened = new NetworkWindow(host.Studio, path, null) { Testing = true };
        host.Studio.RegisterStudioWindow(reopened);
        reopened.Activate();
        await Wait("reopened network", () => reopened.Network.Nodes.Count == original.Nodes.Count && reopened.Check is not null, 400);
        var same = reopened.Network.Name == original.Name && reopened.Network.Task == "classification"
                   && reopened.Network.Edges.Count == original.Edges.Count
                   && reopened.Network.Nodes.Select(node => node.Name).SequenceEqual(original.Nodes.Select(node => node.Name))
                   && reopened.Network.Targets.SequenceEqual(["nn_labels"]);
        Check(same && !reopened.IsDirty && reopened.Edits(path),
              $"Reopened network differs: {string.Join(",", reopened.Network.Nodes.Select(node => node.Name))} dirty={reopened.IsDirty}");
        reopened.CloseNow();
        steps.Add("reopen");
    }

    /// Renders each step to PYCALCURA_STUDIO_SMOKE_SHOTS (when set), in the current Windows theme.
    private static async Task NetworkShots(NetworkWindow controller)
    {
        if (Environment.GetEnvironmentVariable("PYCALCURA_STUDIO_SMOKE_SHOTS") is not { Length: > 0 } folder) return;
        System.IO.Directory.CreateDirectory(folder);
        foreach (var step in new[] { "data", "architecture", "training", "progress", "validation" })
        {
            if (step == "architecture")
            {
                controller.TestShowStep(step);
                await Task.Delay(300);
                controller.Architecture.ZoomToFit();
            }
            await controller.TestRender(step, Path.Combine(folder, $"network-{step}.png"));
        }
        controller.TestShowStep("validation");
    }
}
