using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json.Nodes;

namespace StbEditor.Automation;

public sealed class LocalClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly LocalWire _wire;
    private int _sending, _disposed;

    private LocalClient(NamedPipeClientStream pipe, LocalWire wire, string instanceId, JsonObject hello)
    {
        _pipe = pipe;
        _wire = wire;
        InstanceId = instanceId;
        Hello = hello;
    }

    public JsonObject Hello { get; }
    public string InstanceId { get; }

    public static IReadOnlyList<SessionInfo> Sessions(string exe) => Sessions(exe, LocalDescriptor.DirectoryPath);

    internal static IReadOnlyList<SessionInfo> Sessions(string exe, string directory) =>
        LocalDescriptor.Find(directory, null, Path.GetFullPath(exe)).ConvertAll(static x => new SessionInfo(x.InstanceId, x.Pid));

    public static Task<LocalClient> ConnectAsync(string exe, string? instanceId, CancellationToken token) =>
        ConnectAsync(exe, instanceId, token, LocalDescriptor.DirectoryPath);

    internal static async Task<LocalClient> ConnectAsync(string exe, string? instanceId, CancellationToken token,
        string directory)
    {
        token.ThrowIfCancellationRequested();
        string executable = Path.GetFullPath(exe);
        var matches = LocalDescriptor.Find(directory, instanceId, executable);
        if (matches.Count == 0) throw new IOException("No matching local Editor instance.");
        if (matches.Count > 1)
            throw new IOException("Multiple local Editor instances; select an instance: "
                + string.Join(", ", matches.Select(static x => $"{x.InstanceId} (PID {x.Pid})")));
        LocalDescriptor target = matches[0];
        var pipe = new NamedPipeClientStream(".", LocalDescriptor.PipeName(target.InstanceId), PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            using var timeout = LocalWire.Deadline(token, LocalWire.HandshakeTimeout);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            if (LocalWindows.ServerPid(pipe.SafePipeHandle) != target.Pid
                || !LocalWindows.ProcessMatches(target.Pid, target.StartTime, executable))
                throw new IOException("The local pipe server does not match the selected Editor process.");
            // PipeOptions.CurrentUserOnly compares the token's default owner, which may be
            // Administrators in an elevated process. The transport is scoped to the actual user SID.
            using (var identity = WindowsIdentity.GetCurrent())
                if (!Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)), identity.User))
                    throw new IOException("The selected Editor pipe is not owned by the current Windows user.");

            var wire = new LocalWire(pipe);
            var request = new JsonObject
            {
                ["method"] = "hello", ["instance_id"] = target.InstanceId,
                ["major"] = LocalWire.Major, ["minor"] = LocalWire.Minor,
            };
            await wire.WriteFrame(LocalWire.EncodeJson(request), timeout.Token).ConfigureAwait(false);
            JsonObject hello = await wire.ReadJson(timeout.Token).ConfigureAwait(false);
            if (!LocalWire.HelloMatches(hello, target.InstanceId) || hello.ContainsKey("artifact"))
                throw new IOException("The local Editor returned an incompatible session handshake.");
            return new(pipe, wire, target.InstanceId, hello);
        }
        catch (Exception ex)
        {
            pipe.Dispose();
            if (ex is OperationCanceledException && !token.IsCancellationRequested)
                throw new TimeoutException("The local Editor did not complete the session handshake in time.", ex);
            if (ex is UnauthorizedAccessException)
                throw new IOException("The local Editor pipe does not permit this Windows user.", ex);
            throw;
        }
    }

    public async Task<PipeReply> SendAsync(JsonObject request, string? secret, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        token.ThrowIfCancellationRequested();
        string? method = LocalWire.Field<string>(request, "method");
        if (string.IsNullOrWhiteSpace(method) || method == "hello")
            throw new ArgumentException("A local API operation method is required.", nameof(request));
        bool save = method == "save_plugin";
        if (!save && secret is not null)
            throw new ArgumentException("A save secret is permitted only for save_plugin.", nameof(secret));

        if (Interlocked.Exchange(ref _sending, 1) != 0)
            throw new InvalidOperationException("Only one local API request may be in flight on a connection.");
        try
        {
            var payload = LocalWire.EncodeRequest(request, InstanceId);
            byte[]? authorization = save ? LocalWire.EncodeSecret(secret) : null;
            try
            {
                using var timeout = LocalWire.Deadline(token, LocalWire.TransferTimeout);
                await _wire.WriteFrame(payload, timeout.Token).ConfigureAwait(false);
                if (authorization is not null) await _wire.WriteFrame(authorization, timeout.Token).ConfigureAwait(false);
                return await _wire.ReadReply(timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // After any wire failure there is no safe way to resynchronize or replay the request.
                await DisposeAsync().ConfigureAwait(false);
                if (ex is OperationCanceledException && !token.IsCancellationRequested)
                    throw new TimeoutException("The local Editor did not reply in time.", ex);
                if (ex is ArgumentException or ObjectDisposedException)
                    throw new IOException("Invalid or closed local API reply.", ex);
                throw;
            }
            finally { if (authorization is not null) Array.Clear(authorization); }
        }
        finally { Volatile.Write(ref _sending, 0); }
    }

    public ValueTask DisposeAsync() => Interlocked.Exchange(ref _disposed, 1) == 0 ? _pipe.DisposeAsync() : default;
}
