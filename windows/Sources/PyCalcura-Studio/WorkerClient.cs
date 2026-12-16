using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.UI.Dispatching;

namespace PyCalcuraStudio;

public enum WorkerStateKind { Starting, Ready, Stopped }

public readonly record struct WorkerState(WorkerStateKind Kind, string Message = "");

public sealed record DebugLocation(string Filename, int Line, string Function)
{
    public static DebugLocation? From(JsonNode? value)
    {
        if (value is not JsonObject fields) return null;
        var filename = fields.Str("filename");
        var line = fields.Int("line");
        var function = fields.Str("function");
        return filename is null || line is not > 0 || function is null ? null : new DebugLocation(filename, line.Value, function);
    }
}

/// `model_open` event: `open_model` in the console asks the desktop to show a model.
public sealed record ModelOpenRequest(string Name, string Xml, string? Path)
{
    public static ModelOpenRequest? From(JsonObject message)
    {
        var name = message.Str("name");
        var xml = message.Str("xml");
        if (name is null || xml is null) return null;
        var path = message["path"];
        if (path is not null && Json.AsString(path) is null) return null;
        var text = Json.AsString(path);
        return new ModelOpenRequest(name, xml, string.IsNullOrEmpty(text) ? null : text);
    }
}

/// Client of the worker protocol (PROTOCOL.md): the app binds an ephemeral loopback port, starts
/// `python -m pycalcura_studio worker --port PORT` with a token in its environment and exchanges
/// newline-delimited JSON frames with it. Output and errors arrive on the child's stdout and stderr.
///
/// All callbacks and request completions run on the UI thread (the dispatcher passed in).
public sealed partial class WorkerClient
{
    private const int FrameLimit = 32 * 1024 * 1024;
    private static readonly string[] AppEvents = ["app_running", "workspace_changed", "app_closed"];
    private static readonly string[] StudioEvents = ["job_started", "job_progress", "job_finished", "studio_open"];

    private readonly object gate = new();
    private readonly DispatcherQueue dispatcher;
    private readonly string cwd;
    private readonly Action<string, bool> onOutput;
    private readonly Action<WorkerState> onState;
    private readonly Action<DebugLocation> onDebugPause;
    private readonly Action<ModelOpenRequest> onModelOpen;
    private readonly Action<string, JsonObject> onAppEvent;
    private readonly Action<string, JsonObject> onStudioEvent;
    private Guid generation = Guid.NewGuid();
    private string token = "";
    private TcpListener? listener;
    private TcpClient? connection;
    private NetworkStream? stream;
    private Process? process;
    private ChildJob? job;
    private bool authenticated;
    private int nextID;
    private readonly Dictionary<int, TaskCompletionSource<JsonObject>> pending = [];
    private readonly SemaphoreSlim writeLock = new(1, 1);

    public WorkerClient(DispatcherQueue dispatcher, string cwd, Action<string, bool> onOutput, Action<WorkerState> onState,
                        Action<DebugLocation> onDebugPause, Action<ModelOpenRequest>? onModelOpen = null,
                        Action<string, JsonObject>? onAppEvent = null, Action<string, JsonObject>? onStudioEvent = null)
    {
        this.dispatcher = dispatcher;
        this.cwd = cwd;
        this.onOutput = onOutput;
        this.onState = onState;
        this.onDebugPause = onDebugPause;
        this.onModelOpen = onModelOpen ?? (_ => { });
        this.onAppEvent = onAppEvent ?? ((_, _) => { });
        this.onStudioEvent = onStudioEvent ?? ((_, _) => { });
    }

    public void Start()
    {
        lock (gate)
        {
            if (listener is not null || process is not null) return;
        }
        _ = Task.Run(StartListeningAsync);
    }

    public void Stop() => Finish("Rechenprozess beendet.");

    /// Ends the child at once (application exit, restart).
    public void Shutdown()
    {
        Process? running;
        lock (gate) running = process;
        try
        {
            if (running is { HasExited: false }) running.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        Finish("Rechenprozess beendet.");
    }

    /// Sends a request; the task completes on the UI thread with the result or fails with a WorkerError.
    public Task<JsonObject> Request(string method, JsonObject? parameters = null)
    {
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        byte[] frame;
        NetworkStream? target;
        Guid current;
        lock (gate)
        {
            if (!authenticated || stream is null)
            {
                return Deliver(completion, new WorkerError("Der Rechenprozess ist nicht bereit."));
            }
            nextID += 1;
            var id = nextID;
            var message = new JsonObject
            {
                ["v"] = 1, ["id"] = id, ["method"] = method, ["params"] = parameters?.DeepClone() ?? new JsonObject(),
            };
            frame = Encoding.UTF8.GetBytes(message.ToJsonString(Json.Compact) + "\n");
            if (frame.Length >= FrameLimit)
            {
                return Deliver(completion, new WorkerError("Die Anfrage überschreitet das Größenlimit des Rechenprozesses."));
            }
            pending[id] = completion;
            target = stream;
            current = generation;
        }
        _ = SendAsync(target, frame, current);
        return completion.Task.ContinueOnUi(dispatcher);
    }

    private Task<JsonObject> Deliver(TaskCompletionSource<JsonObject> completion, Exception error)
    {
        completion.SetException(error);
        return completion.Task.ContinueOnUi(dispatcher);
    }

    private async Task SendAsync(NetworkStream target, byte[] frame, Guid current)
    {
        await writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await target.WriteAsync(frame).ConfigureAwait(false);
            await target.FlushAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            if (IsCurrent(current)) Finish($"Senden fehlgeschlagen: {error.Message}");
        }
        finally
        {
            writeLock.Release();
        }
    }

    private bool IsCurrent(Guid value)
    {
        lock (gate) return generation == value;
    }

    private async Task StartListeningAsync()
    {
        Notify(new WorkerState(WorkerStateKind.Starting));
        Guid current;
        TcpListener server;
        lock (gate)
        {
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            current = generation;
            server = new TcpListener(IPAddress.Loopback, 0);
            listener = server;
        }
        try
        {
            server.Start(1);
            var port = ((IPEndPoint)server.LocalEndpoint).Port;
            Launch(port, current);
        }
        catch (Exception error)
        {
            if (IsCurrent(current)) Finish(error is WorkerError ? error.Message : $"Lokale Verbindung fehlgeschlagen: {error.Message}");
            return;
        }
        // The worker must connect and authenticate within 10 seconds; each connection gets 2 seconds for its token.
        using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (IsCurrent(current))
        {
            TcpClient client;
            try
            {
                client = await server.AcceptTcpClientAsync(startup.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                if (IsCurrent(current)) Finish("Der Rechenprozess hat sich beim Start nicht verbunden.");
                return;
            }
            client.NoDelay = true;
            var network = client.GetStream();
            var reader = new FrameReader(network);
            JsonObject? hello = null;
            try
            {
                using var handshake = CancellationTokenSource.CreateLinkedTokenSource(startup.Token);
                handshake.CancelAfter(TimeSpan.FromSeconds(2));
                hello = await reader.ReadAsync(handshake.Token).ConfigureAwait(false);
            }
            catch (Exception) { }
            string expected;
            lock (gate) expected = token;
            if (hello is null || hello.Int("v") != 1 || hello.Str("token") is not { } received
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(received), Encoding.UTF8.GetBytes(expected)))
            {
                client.Dispose();
                continue;
            }
            lock (gate)
            {
                if (generation != current)
                {
                    client.Dispose();
                    return;
                }
                connection = client;
                stream = network;
                authenticated = true;
                listener = null;
            }
            server.Stop();
            Notify(new WorkerState(WorkerStateKind.Ready));
            await ReadLoopAsync(reader, current).ConfigureAwait(false);
            return;
        }
    }

    private void Launch(int port, Guid current)
    {
        var (python, bundled) = LocatePython();
        if (!File.Exists(python))
        {
            throw new WorkerError("Python-Laufzeit fehlt. Starte die installierte App oder setze PYCALCURA_STUDIO_PYTHON.");
        }
        var info = new ProcessStartInfo(python)
        {
            WorkingDirectory = cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (bundled) info.ArgumentList.Add("-I");
        // -P: the working folder is never on sys.path, so a user's signal.py or json.py cannot shadow the standard library.
        foreach (var argument in new[] { "-P", "-B", "-u", "-X", "utf8", "-m", "pycalcura_studio", "worker", "--port", port.ToString() })
        {
            info.ArgumentList.Add(argument);
        }
        info.Environment["PYCALCURA_STUDIO_TOKEN"] = token;
        if (!bundled && !info.Environment.ContainsKey("PYTHONPATH"))
        {
            var source = Path.Combine(Environment.CurrentDirectory, "src");
            if (Directory.Exists(Path.Combine(source, "pycalcura_studio"))) info.Environment["PYTHONPATH"] = source;
        }
        var child = new Process { StartInfo = info, EnableRaisingEvents = true };
        child.Exited += (_, _) =>
        {
            if (!IsCurrent(current)) return;
            int status;
            try { status = child.ExitCode; } catch (InvalidOperationException) { status = -1; }
            // Let the output readers drain before reporting the end.
            Task.Delay(100).ContinueWith(_ => { if (IsCurrent(current)) Finish($"Rechenprozess beendet (Status {status})."); });
        };
        child.Start();
        child.StandardInput.Close();
        var childJob = ChildJob.TryCreate();
        childJob?.Assign(child);
        lock (gate)
        {
            process = child;
            job = childJob;
        }
        _ = PumpAsync(child.StandardOutput.BaseStream, false, current);
        _ = PumpAsync(child.StandardError.BaseStream, true, current);
    }

    /// The bundled runtime next to the executable, PYCALCURA_STUDIO_PYTHON, or the development `.venv`.
    private static (string Path, bool Bundled) LocatePython()
    {
        var overridePath = Environment.GetEnvironmentVariable("PYCALCURA_STUDIO_PYTHON");
        if (!string.IsNullOrEmpty(overridePath)) return (overridePath, false);
        var bundled = Path.Combine(AppContext.BaseDirectory, "python", "python.exe");
        if (File.Exists(bundled)) return (bundled, true);
        return (Path.Combine(Environment.CurrentDirectory, ".venv", "Scripts", "python.exe"), false);
    }

    /// Forwards stdout or stderr as text; the decoder keeps incomplete UTF-8 sequences until the next read.
    private async Task PumpAsync(Stream source, bool isError, Guid current)
    {
        var decoder = new UTF8Encoding(false, false).GetDecoder();
        var bytes = new byte[16 * 1024];
        var chars = new char[Encoding.UTF8.GetMaxCharCount(bytes.Length)];
        try
        {
            while (true)
            {
                var count = await source.ReadAsync(bytes).ConfigureAwait(false);
                var flush = count == 0;
                var length = decoder.GetChars(bytes, 0, count, chars, 0, flush);
                if (length > 0 && IsCurrent(current))
                {
                    var text = new string(chars, 0, length);
                    dispatcher.TryEnqueue(() => { if (IsCurrent(current)) onOutput(text, isError); });
                }
                if (flush) return;
            }
        }
        catch (Exception) { }
    }

    private async Task ReadLoopAsync(FrameReader reader, Guid current)
    {
        while (IsCurrent(current))
        {
            JsonObject? message;
            try
            {
                message = await reader.ReadAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (FrameTooLargeException)
            {
                if (IsCurrent(current)) Finish("Die Antwort des Rechenprozesses ist zu groß.");
                return;
            }
            catch (Exception)
            {
                if (IsCurrent(current)) Finish("Die Verbindung zum Rechenprozess wurde getrennt.");
                return;
            }
            if (message is null)
            {
                if (IsCurrent(current)) Finish("Die Verbindung zum Rechenprozess wurde getrennt.");
                return;
            }
            if (message.Int("v") != 1)
            {
                if (IsCurrent(current)) Finish("Ungültige Nachricht vom Rechenprozess.");
                return;
            }
            if (!Dispatch(message, current)) return;
        }
    }

    /// Routes one frame; false ends the session.
    private bool Dispatch(JsonObject message, Guid current)
    {
        var name = message.Str("event");
        if (name == "debug_paused")
        {
            var location = DebugLocation.From(message["location"]);
            if (location is null)
            {
                Finish("Ungültige Debugger-Position vom Rechenprozess.");
                return false;
            }
            Post(current, () => onDebugPause(location));
            return true;
        }
        if (name == "model_open")
        {
            // A malformed editor request is ignored; it never ends the session.
            if (ModelOpenRequest.From(message) is { } request) Post(current, () => onModelOpen(request));
            return true;
        }
        if (name is not null && AppEvents.Contains(name))
        {
            Post(current, () => onAppEvent(name, message));
            return true;
        }
        if (name is not null && StudioEvents.Contains(name))
        {
            Post(current, () => onStudioEvent(name, message));
            return true;
        }
        var id = message.Int("id");
        TaskCompletionSource<JsonObject>? completion = null;
        lock (gate)
        {
            if (id is { } key && pending.Remove(key, out var found)) completion = found;
        }
        if (completion is null) return true;
        if (message.Bool("ok") == true && message.Obj("result") is { } result)
        {
            result.Parent?.AsObject().Remove("result");
            completion.TrySetResult(result);
        }
        else
        {
            var error = message.Str("error") ?? "Ungültige Antwort vom Rechenprozess.";
            completion.TrySetException(new WorkerError(error, message.Obj("diagnostic")?.DeepClone().AsObject()));
        }
        return true;
    }

    private void Post(Guid current, Action action) =>
        dispatcher.TryEnqueue(() => { if (IsCurrent(current)) action(); });

    private void Finish(string reason)
    {
        List<TaskCompletionSource<JsonObject>> replies;
        Process? running;
        ChildJob? childJob;
        lock (gate)
        {
            generation = Guid.NewGuid();
            authenticated = false;
            try { listener?.Stop(); } catch (SocketException) { }
            listener = null;
            connection?.Dispose();
            connection = null;
            stream = null;
            running = process;
            process = null;
            childJob = job;
            job = null;
            replies = [.. pending.Values];
            pending.Clear();
        }
        if (running is not null)
        {
            try
            {
                if (!running.HasExited) running.Kill(entireProcessTree: true);
            }
            catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        childJob?.Dispose();
        Notify(new WorkerState(WorkerStateKind.Stopped, reason));
        foreach (var completion in replies) completion.TrySetException(new WorkerError(reason));
    }

    private void Notify(WorkerState state) => dispatcher.TryEnqueue(() => onState(state));

    private sealed class FrameTooLargeException : Exception;

    /// Reads newline-terminated UTF-8 JSON frames of at most 32 MiB.
    private sealed class FrameReader(NetworkStream stream)
    {
        private readonly byte[] chunk = new byte[64 * 1024];
        private readonly MemoryStream buffer = new();
        private int scanned;

        /// The next frame, or null at the end of the stream.
        public async Task<JsonObject?> ReadAsync(CancellationToken cancel)
        {
            while (true)
            {
                var data = buffer.GetBuffer();
                var end = Array.IndexOf(data, (byte)10, scanned, (int)buffer.Length - scanned);
                if (end >= 0)
                {
                    var frame = data.AsSpan(0, end);
                    JsonObject? message;
                    try
                    {
                        message = JsonNode.Parse(frame) as JsonObject;
                    }
                    catch (JsonException)
                    {
                        message = null;
                    }
                    var rest = (int)buffer.Length - end - 1;
                    Buffer.BlockCopy(data, end + 1, data, 0, rest);
                    buffer.SetLength(rest);
                    scanned = 0;
                    return message ?? new JsonObject { ["v"] = 0 };
                }
                scanned = (int)buffer.Length;
                if (buffer.Length > FrameLimit) throw new FrameTooLargeException();
                var count = await stream.ReadAsync(chunk, cancel).ConfigureAwait(false);
                if (count == 0) return null;
                buffer.Write(chunk, 0, count);
            }
        }
    }

    /// A Windows job object that ends the worker (and any process it started) when the app exits or crashes.
    private sealed partial class ChildJob : IDisposable
    {
        private nint handle;

        private ChildJob(nint handle) => this.handle = handle;

        public static ChildJob? TryCreate()
        {
            var handle = CreateJobObjectW(0, null);
            if (handle == 0) return null;
            var info = new JobObjectExtendedLimitInformation();
            info.BasicLimitInformation.LimitFlags = 0x2000; // JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            var size = Marshal.SizeOf<JobObjectExtendedLimitInformation>();
            var pointer = Marshal.AllocHGlobal(size);
            try
            {
                Marshal.StructureToPtr(info, pointer, false);
                if (!SetInformationJobObject(handle, 9, pointer, (uint)size)) // JobObjectExtendedLimitInformation
                {
                    CloseHandle(handle);
                    return null;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(pointer);
            }
            return new ChildJob(handle);
        }

        public void Assign(Process child)
        {
            try { AssignProcessToJobObject(handle, child.Handle); } catch (InvalidOperationException) { }
        }

        public void Dispose()
        {
            if (handle != 0) CloseHandle(handle);
            handle = 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectBasicLimitInformation
        {
            public long PerProcessUserTimeLimit;
            public long PerJobUserTimeLimit;
            public uint LimitFlags;
            public nuint MinimumWorkingSetSize;
            public nuint MaximumWorkingSetSize;
            public uint ActiveProcessLimit;
            public nuint Affinity;
            public uint PriorityClass;
            public uint SchedulingClass;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
            public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobObjectExtendedLimitInformation
        {
            public JobObjectBasicLimitInformation BasicLimitInformation;
            public IoCounters IoInfo;
            public nuint ProcessMemoryLimit;
            public nuint JobMemoryLimit;
            public nuint PeakProcessMemoryUsed;
            public nuint PeakJobMemoryUsed;
        }

        [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
        private static partial nint CreateJobObjectW(nint attributes, string? name);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool SetInformationJobObject(nint job, int infoClass, nint info, uint length);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool AssignProcessToJobObject(nint job, nint process);

        [LibraryImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool CloseHandle(nint handle);
    }
}

public static class TaskExtensions
{
    /// Resumes the continuation of a worker reply on the UI thread, like the main-queue delivery on macOS.
    public static Task<T> ContinueOnUi<T>(this Task<T> task, DispatcherQueue dispatcher)
    {
        var completion = new TaskCompletionSource<T>();
        task.ContinueWith(finished =>
        {
            dispatcher.TryEnqueue(() =>
            {
                if (finished.IsFaulted) completion.SetException(finished.Exception!.InnerExceptions);
                else if (finished.IsCanceled) completion.SetCanceled();
                else completion.SetResult(finished.Result);
            });
        }, TaskScheduler.Default);
        return completion.Task;
    }
}
