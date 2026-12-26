using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json.Nodes;
using StbEditor.Automation;

byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jew8AAAAASUVORK5CYII=");
const string TestSecret = "pipe-test-данные";
int hellos = 0, operations = 0;

if (args is ["--child", string childDirectory])
{
    using var child = Server(childDirectory);
    child.Start();
    Check(child.Running, child.Error ?? "child listener");
    Console.WriteLine(child.InstanceId);
    Console.ReadLine();
    return;
}

string executable = Environment.ProcessPath!;
string directory = Directory.CreateTempSubdirectory("stb-pipes-").FullName;
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
CancellationToken token = deadline.Token;
try
{
    using var server = Server(directory);
    server.Start();
    Check(server.Running && server.Error is null, server.Error ?? "listener startup");
    var start = new ProcessStartInfo(executable)
    {
        UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardInput = true,
    };
    start.ArgumentList.Add("--child");
    start.ArgumentList.Add(directory);
    using var child = Process.Start(start)!;
    try
    {
        string? childId = await child.StandardOutput.ReadLineAsync(token);
        Check(childId is not null, "child did not publish an instance");
        var sessions = LocalClient.Sessions(executable, directory);
        Check(sessions.Count == 2 && sessions.Contains(new SessionInfo(childId!, child.Id))
            && sessions.Contains(new SessionInfo(server.InstanceId, Environment.ProcessId)), "two live instances");
        IOException ambiguity = await Throws<IOException>(() => LocalClient.ConnectAsync(executable, null, token, directory));
        Check(ambiguity.Message.Contains(server.InstanceId) && ambiguity.Message.Contains(childId!), "ambiguous selection did not identify both instances");
        await using (var childClient = await LocalClient.ConnectAsync(executable, childId, token, directory))
        {
            Check(HealthPid(await childClient.SendAsync(Method("health"), null, token)) == child.Id, "connect to the explicitly selected child");
        }
        Check(LocalClient.Sessions(Path.Combine(Environment.SystemDirectory, "cmd.exe"), directory).Count == 0,
            "discovery must match the expected executable");
        var stale = new LocalDescriptor(NewId(), child.Id, LocalWindows.CurrentStartTime() - 1);
        stale.Publish(directory);
        Check(LocalClient.Sessions(executable, directory).All(s => s.InstanceId != stale.InstanceId), "reject stale start time");
        await Throws<IOException>(() => LocalClient.ConnectAsync(executable, stale.InstanceId, token, directory));
        await ForeignPid(child.Id, childId!);
    }
    finally
    {
        child.StandardInput.Close();
        await child.WaitForExitAsync(token);
    }
    Check(LocalClient.Sessions(executable, directory).Single().InstanceId == server.InstanceId, "child descriptor removed on shutdown");

    await using (var client = await LocalClient.ConnectAsync(executable, server.InstanceId, token, directory))
    {
        Check(client.InstanceId == server.InstanceId, "handshake instance");
        var wrongInstance = Method("health");
        wrongInstance["instance_id"] = NewId();
        Check(HealthPid(await client.SendAsync(wrongInstance, null, token)) == Environment.ProcessId, "client binds every request to the handshake instance");
        await Throws<ArgumentException>(() => client.SendAsync(Method("health"), TestSecret, token));
        var oversized = Method("health");
        oversized["ignored"] = new string('x', LocalWire.JsonLimit);
        await Throws<ArgumentException>(() => client.SendAsync(oversized, null, token));
        PipeReply refused = await client.SendAsync(Method("not_allowed"), null, token);
        Check(refused.Body["error"]?["code"]?.GetValue<string>() == "denied", "operation rejection is not a transport failure");
        Check((await client.SendAsync(Method("save_plugin"), null, token)).Body["error"]?["code"]?.GetValue<string>() == "denied",
            "an unprivileged save uses an empty separate frame");
        Check((await client.SendAsync(Method("save_plugin"), TestSecret, token)).Body["state"]?.GetValue<string>() == "succeeded",
            "save secret travels in a separate frame");
        PipeReply shot = await client.SendAsync(Method("shot"), null, token);
        Check(shot.Png?.AsSpan().SequenceEqual(png) == true && shot.Body["artifact"]?["id"]?.GetValue<string>() == "test-image",
            "binary image must match its metadata");
        Check(HealthPid(await client.SendAsync(Method("health"), null, token)) == Environment.ProcessId, "framing remains synchronized");
    }

    int before = Volatile.Read(ref operations);
    int priorHellos = Volatile.Read(ref hellos);
    await using (var raw = await RawConnect(server.InstanceId))
    {
        var wire = new LocalWire(raw);
        JsonObject hello = HelloRequest(server.InstanceId);
        hello["major"] = 2;
        await wire.WriteFrame(LocalWire.EncodeJson(hello), token);
        await Closed(raw);
    }
    Check(Volatile.Read(ref hellos) == priorHellos, "incompatible hello never reached the host callback");
    await using (var raw = await RawConnect(server.InstanceId))
    {
        var wire = await Handshake(raw, server.InstanceId);
        JsonObject request = Method("health");
        request["instance_id"] = NewId();
        await wire.WriteFrame(LocalWire.EncodeJson(request), token);
        await Closed(raw);
    }
    await using (var raw = await RawConnect(server.InstanceId))
    {
        await Handshake(raw, server.InstanceId);
        byte[] frame = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, LocalWire.JsonLimit + 1);
        await raw.WriteAsync(frame, token);
        await Closed(raw);
    }
    await using (var raw = await RawConnect(server.InstanceId))
    {
        await Handshake(raw, server.InstanceId);
        await raw.WriteAsync(new byte[] { 10, 0, 0, 0, (byte)'{' }, token);
    }
    await using (var raw = await RawConnect(server.InstanceId))
    {
        var wire = new LocalWire(raw);
        await wire.WriteFrame("{\"method\":\"hello\",\"method\":\"health\"}"u8.ToArray(), token);
        await Closed(raw);
    }
    Check(Volatile.Read(ref operations) == before, "a malformed or incompatible client never reached the operation handler");
    await using (var after = await LocalClient.ConnectAsync(executable, server.InstanceId, token, directory))
        Check(HealthPid(await after.SendAsync(Method("health"), null, token)) == Environment.ProcessId,
            "malformed clients do not stop the listener");

    foreach (string field in new[] { "major", "minor", "instance_id", "mode" })
        await BadHello(field);
    await BadPng();
    using (var collision = Server(directory))
    using (LocalWindows.CreatePipe(LocalDescriptor.PipeName(collision.InstanceId), true, 8))
    {
        collision.Start();
        Check(!collision.Running && collision.Error is not null, "first-instance collision must fail before discovery");
        Check(!File.Exists(Path.Combine(directory, collision.InstanceId + ".json")), "no descriptor for failed listener");
    }
    Acl();
    server.Dispose();
    Check(!server.Running && LocalClient.Sessions(executable, directory).Count == 0, "listener shutdown unpublishes discovery");
    Console.WriteLine("Pipe transport tests passed.");
}
finally { Directory.Delete(directory, recursive: true); }

LocalServer Server(string path)
{
    LocalServer? server = null;
    server = new((request, secret, _) =>
    {
        string? method = request["method"]?.GetValue<string>();
        if (method == "hello")
        {
            Interlocked.Increment(ref hellos);
            return Task.FromResult(new PipeReply(Hello(server!.InstanceId)));
        }
        Interlocked.Increment(ref operations);
        return Task.FromResult(method switch
        {
            "health" when secret is null => new PipeReply(new() { ["state"] = "succeeded", ["data"] = Environment.ProcessId }),
            "save_plugin" when secret == TestSecret && !request.ToJsonString().Contains(TestSecret, StringComparison.Ordinal)
                => new PipeReply(new() { ["state"] = "succeeded" }),
            "shot" => new PipeReply(Image(png.Length), png),
            _ => new PipeReply(LocalWire.Failure("denied", "Not authorized in this test.")),
        });
    }, Console.Error.WriteLine, path);
    return server;
}

async Task ForeignPid(int childPid, string childId)
{
    var descriptor = new LocalDescriptor(NewId(), childPid, StartTime(childId));
    using var fake = RawServer(descriptor.InstanceId);
    descriptor.Publish(directory);
    try
    {
        Task accept = fake.WaitForConnectionAsync(token);
        Task connect = LocalClient.ConnectAsync(executable, descriptor.InstanceId, token, directory);
        await accept;
        IOException refusal = await Throws<IOException>(() => connect);
        Check(refusal.Message.Contains("selected Editor process"), "not the PID advertised by discovery");
        await Closed(fake);
    }
    finally { File.Delete(descriptor.FilePath(directory)); }
}

async Task BadHello(string field)
{
    var descriptor = new LocalDescriptor(NewId(), Environment.ProcessId, LocalWindows.CurrentStartTime());
    using var fake = RawServer(descriptor.InstanceId);
    descriptor.Publish(directory);
    try
    {
        Task accept = fake.WaitForConnectionAsync(token);
        Task connect = LocalClient.ConnectAsync(executable, descriptor.InstanceId, token, directory);
        await accept;
        var wire = new LocalWire(fake);
        JsonObject hello = await wire.ReadJson(token);
        Check(hello["method"]?.GetValue<string>() == "hello", "client must handshake before any operation");
        JsonObject reply = Hello(descriptor.InstanceId);
        reply[field] = field is "major" or "minor" ? JsonValue.Create(9) : JsonValue.Create("unrelated");
        await wire.WriteFrame(LocalWire.EncodeJson(reply), token);
        await Throws<IOException>(() => connect);
        await Closed(fake);
    }
    finally { File.Delete(descriptor.FilePath(directory)); }
}

async Task BadPng()
{
    var descriptor = new LocalDescriptor(NewId(), Environment.ProcessId, LocalWindows.CurrentStartTime());
    using var fake = RawServer(descriptor.InstanceId);
    descriptor.Publish(directory);
    try
    {
        Task accept = fake.WaitForConnectionAsync(token);
        Task<LocalClient> connect = LocalClient.ConnectAsync(executable, descriptor.InstanceId, token, directory);
        await accept;
        var wire = new LocalWire(fake);
        _ = await wire.ReadJson(token);
        await wire.WriteFrame(LocalWire.EncodeJson(Hello(descriptor.InstanceId)), token);
        await using var client = await connect;
        Task<PipeReply> call = client.SendAsync(Method("shot"), null, token);
        _ = await wire.ReadJson(token);
        await wire.WriteFrame(LocalWire.EncodeJson(Image(png.Length - 1)), token);
        // Supply only the length prefix: the client must reject it without waiting for or allocating the body.
        byte[] length = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, png.Length);
        await fake.WriteAsync(length, token);
        await Throws<IOException>(() => call);
        await Closed(fake);
    }
    finally { File.Delete(descriptor.FilePath(directory)); }
}

long StartTime(string id) => JsonNode.Parse(File.ReadAllText(Path.Combine(directory, id + ".json")))!["start_time"]!.GetValue<long>();

static NamedPipeServerStream RawServer(string id) =>
    new(PipeDirection.InOut, true, false, LocalWindows.CreatePipe(LocalDescriptor.PipeName(id), true, 1));

async Task<NamedPipeClientStream> RawConnect(string id)
{
    var pipe = new NamedPipeClientStream(".", LocalDescriptor.PipeName(id), PipeDirection.InOut, PipeOptions.Asynchronous);
    await pipe.ConnectAsync(token);
    return pipe;
}

async Task<LocalWire> Handshake(Stream stream, string id)
{
    var wire = new LocalWire(stream);
    await wire.WriteFrame(LocalWire.EncodeJson(HelloRequest(id)), token);
    Check(LocalWire.HelloMatches(await wire.ReadJson(token), id), "raw handshake");
    return wire;
}

async Task Closed(Stream stream)
{
    try { Check(await stream.ReadAsync(new byte[1], token) == 0, "rejected peer wrote data"); }
    catch (IOException) { /* Either EOF or a disconnected pipe is valid. */ }
}

static void Acl()
{
    using var raw = RawServer(NewId());
    using var identity = WindowsIdentity.GetCurrent();
    var security = raw.GetAccessControl();
    var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<PipeAccessRule>().ToArray();
    Check(Equals(security.GetOwner(typeof(SecurityIdentifier)), identity.User), "current user owns the pipe");
    Check(rules is [{ AccessControlType: AccessControlType.Allow } rule] && rule.IdentityReference.Equals(identity.User),
        "pipe ACL only grants the current user access");
}

static JsonObject HelloRequest(string id) => new() { ["method"] = "hello", ["instance_id"] = id, ["major"] = 1, ["minor"] = 0 };
static JsonObject Hello(string id) => new()
{
    ["instance_id"] = id, ["major"] = 1, ["minor"] = 0, ["mode"] = "live",
    ["capabilities"] = new JsonObject(), ["limits"] = new JsonObject(),
};
static JsonObject Method(string method) => new() { ["method"] = method };
static JsonObject Image(int size) => new()
{
    ["state"] = "succeeded", ["artifact"] = new JsonObject { ["id"] = "test-image", ["size"] = size, ["mime"] = "image/png" },
};
static int HealthPid(PipeReply reply) => reply.Body["data"]!.GetValue<int>();
static string NewId() => Guid.NewGuid().ToString("N");
static void Check(bool success, string reason) { if (!success) throw new InvalidOperationException(reason); }
static async Task<T> Throws<T>(Func<Task> call) where T : Exception
{
    try { await call(); }
    catch (T error) { return error; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}
