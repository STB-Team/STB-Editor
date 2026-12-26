using System.IO.Pipes;
using System.Text.Json.Nodes;

namespace StbEditor.Automation;

public sealed class LocalServer : IDisposable
{
    private const int ClientLimit = 8;
    private readonly Func<JsonObject, string?, CancellationToken, Task<PipeReply>> _handle;
    private readonly Action<string> _log;
    private readonly string _directory;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _ordinary = new(ClientLimit - 2);
    private NamedPipeServerStream[]? _pipes;
    private CancellationTokenSource? _stop;
    private string? _descriptor;
    private bool _started, _disposed;
    private volatile bool _running;
    private volatile string? _error;

    public LocalServer(Func<JsonObject, string?, CancellationToken, Task<PipeReply>> handle, Action<string> log)
        : this(handle, log, LocalDescriptor.DirectoryPath) { }

    internal LocalServer(Func<JsonObject, string?, CancellationToken, Task<PipeReply>> handle, Action<string> log,
        string directory)
    {
        _handle = handle;
        _log = log;
        _directory = directory;
    }

    public string InstanceId { get; } = Guid.NewGuid().ToString("N");
    public bool Running => _running;
    public string? Error => _error;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) return;
            _started = true;
            var pipes = new NamedPipeServerStream[ClientLimit];
            _pipes = pipes;
            try
            {
                for (int i = 0; i < pipes.Length; ++i) pipes[i] = CreatePipe(first: i == 0);
                var descriptor = new LocalDescriptor(InstanceId, Environment.ProcessId, LocalWindows.CurrentStartTime());
                descriptor.Publish(_directory);
                _descriptor = descriptor.FilePath(_directory);
                var stop = new CancellationTokenSource();
                _stop = stop;
                _running = true;
                _ = Task.Run(() => Monitor(pipes, stop));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                Fail("Local API could not start: " + ex.Message);
            }
        }
    }

    private NamedPipeServerStream CreatePipe(bool first)
    {
        var handle = LocalWindows.CreatePipe(LocalDescriptor.PipeName(InstanceId), first, ClientLimit);
        try { return new(PipeDirection.InOut, true, false, handle); }
        catch { handle.Dispose(); throw; }
    }

    private async Task Monitor(NamedPipeServerStream[] pipes, CancellationTokenSource stop)
    {
        var workers = new Task[pipes.Length];
        for (int i = 0; i < pipes.Length; ++i) workers[i] = Listen(pipes, i, stop.Token);
        await Task.WhenAll(workers).ConfigureAwait(false);
        lock (_gate)
        {
            _stop = null;
            stop.Dispose();
        }
    }

    private async Task Listen(NamedPipeServerStream[] pipes, int index, CancellationToken token)
    {
        NamedPipeServerStream pipe = pipes[index];
        try
        {
            while (true)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    try { await Serve(pipe, token).ConfigureAwait(false); }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException)
                    {
                        if (!token.IsCancellationRequested) _log("Local API connection closed: " + ex.GetType().Name);
                    }
                    if (token.IsCancellationRequested) return;
                    pipe.Disconnect();
                }
                catch (IOException ex) when ((ex.HResult & 0xFFFF) is 109 or 232 or 233)
                {
                    // A client can close before ConnectNamedPipe completes or before we disconnect.
                    // Reset only that handle; the other instances keep ownership of the name.
                    lock (_gate)
                    {
                        if (!_running) return;
                        pipe.Dispose();
                        pipe = pipes[index] = CreatePipe(first: false);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            lock (_gate)
                if (_running) Fail("Local API listener stopped: " + ex.Message);
        }
    }

    private async Task Serve(NamedPipeServerStream pipe, CancellationToken stop)
    {
        var wire = new LocalWire(pipe);
        using (var handshake = LocalWire.Deadline(stop, LocalWire.HandshakeTimeout))
        {
            JsonObject hello = await wire.ReadJson(handshake.Token).ConfigureAwait(false);
            if (LocalWire.Field<string>(hello, "method") != "hello"
                || LocalWire.Field<string>(hello, "instance_id") != InstanceId || !LocalWire.VersionMatches(hello))
                throw new IOException("Local API hello did not match this session.");
            PipeReply reply = await Invoke(hello, null, handshake.Token).ConfigureAwait(false);
            if (reply.Png is not null || reply.Body.ContainsKey("artifact") || !LocalWire.HelloMatches(reply.Body, InstanceId))
                throw new IOException("The local API host did not return valid hello metadata.");
            await wire.WriteReply(reply, handshake.Token).ConfigureAwait(false);
        }

        while (true)
        {
            JsonObject? request;
            using (var idle = LocalWire.Deadline(stop, LocalWire.IdleTimeout))
                request = await wire.ReadRequest(idle.Token, stop).ConfigureAwait(false);
            if (request is null) return;
            string? method = LocalWire.Field<string>(request, "method");
            if (string.IsNullOrWhiteSpace(method) || method == "hello"
                || LocalWire.Field<string>(request, "instance_id") != InstanceId
                || (request.ContainsKey("major") && !LocalWire.IsNumber(request, "major", LocalWire.Major))
                || (request.ContainsKey("minor") && !LocalWire.IsNumber(request, "minor", LocalWire.Minor)))
                throw new IOException("Invalid local API request envelope.");
            string? secret = null;
            if (method == "save_plugin")
            {
                using var transfer = LocalWire.Deadline(stop, LocalWire.TransferTimeout);
                secret = await wire.ReadSecret(transfer.Token).ConfigureAwait(false);
            }

            PipeReply reply;
            // Keep dispatch capacity for health/status/cancel while tools and long waits occupy clients.
            if (method is "health" or "job.status" or "job.cancel")
                reply = await Invoke(request, null, stop).ConfigureAwait(false);
            else if (!_ordinary.Wait(0))
                reply = new(LocalWire.Failure("busy", "Too many active local API requests."));
            else
            {
                try { reply = await Invoke(request, secret, stop).ConfigureAwait(false); }
                finally { _ordinary.Release(); }
            }
            using var timeout = LocalWire.Deadline(stop, LocalWire.TransferTimeout);
            await wire.WriteReply(reply, timeout.Token).ConfigureAwait(false);
        }
    }

    private async Task<PipeReply> Invoke(JsonObject request, string? secret, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { return await _handle(request, secret, token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            // A callback may already have handed off a job. Do not invent a failed operation response.
            _log("Local API handler failed: " + ex.GetType().Name);
            throw new IOException("Local API handler failed.");
        }
    }

    private void Fail(string message)
    {
        _error = message;
        Stop();
        _log(message);
    }

    private void Stop()
    {
        _running = false;
        if (_stop is not null) _ = _stop.CancelAsync();
        if (_pipes is { } pipes)
        {
            _pipes = null;
            foreach (var pipe in pipes) pipe?.Dispose();
        }
        if (_descriptor is { } path)
        {
            _descriptor = null;
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { _log("Local API descriptor cleanup failed: " + ex.GetType().Name); }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            Stop();
        }
    }
}
