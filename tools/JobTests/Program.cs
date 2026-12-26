using System.Diagnostics;
using System.Text.Json.Nodes;
using StbEditor.Automation;

if (args is ["exit-during-commit"])
{
    var queue = NewQueue(out var clock);
    Job job = Submit(queue, clock, queue.Issue(), running => Check(running.TryCommit(), "child starts commit"));
    Check(queue.PumpOne() && job.State == "committing", "child must exit without completing its job");
    Console.WriteLine(job.Id);
    return;
}

ConcurrentRetries();
CapacityAndExpiry();
DeadlineAndQueueCancellation();
CancellationVersusCommit();
LostResponses();
ProcessExit();
HistoryCountTimeAndBytes();
Console.WriteLine("Job lifecycle tests passed.");

static void ConcurrentRetries()
{
    var queue = NewQueue(out var clock);
    string id = queue.Issue();
    int executions = 0;
    Action<Job> execute = job =>
    {
        Interlocked.Increment(ref executions);
        job.Finish(ToolResult.Text("one result"));
    };
    DateTimeOffset deadline = clock.GetUtcNow().AddMinutes(1);
    var (first, second) = Race(() => queue.Submit(id, "move:one", execute, deadline),
        () => queue.Submit(id, "move:one", execute, deadline));
    Check(ReferenceEquals(first, second), "simultaneous retransmissions must get the same job");
    Reject("conflict", () => queue.Submit(id, "move:two", execute, deadline));
    Check(queue.PumpOne() && !queue.PumpOne() && executions == 1, "a repeated key executes exactly once");
    Check(Result(first).Message == "one result", "the original result is available to both callers");
}

static void CapacityAndExpiry()
{
    var queue = NewQueue(out var clock, maxQueued: 1, maxActive: 1, maxIssuedKeys: 2);
    string id = queue.Issue();
    string waiting = queue.Issue();
    Reject("queue_full", () => queue.Issue());
    Job active = Submit(queue, clock, id, _ => { });
    Reject("queue_full", () => Submit(queue, clock, waiting, UnexpectedExecution));
    Check(queue.PumpOne() && !queue.HasWork, "running jobs are not pending UI work");
    Reject("queue_full", () => Submit(queue, clock, waiting, UnexpectedExecution));
    Check(ReferenceEquals(queue.Find(id), active), "overload preserves active status");
    Check(ReferenceEquals(Submit(queue, clock, id, UnexpectedExecution), active), "overload does not block retries");
    Check(active.Cancel(), "overload does not block cancellation");
    Check(Submit(queue, clock, waiting, UnexpectedExecution).Cancel(), "a refused submission does not consume its key");

    string unused = queue.Issue();
    clock.Advance(TimeSpan.FromSeconds(10));
    Reject("outcome_unknown", () => Submit(queue, clock, unused, UnexpectedExecution));
    Check(queue.Find(unused) is null && queue.Issue() != unused, "an expired key never becomes a new job");

    string bounded = queue.Issue();
    Reject("invalid_request", () => queue.Submit(bounded, new string('я', 129), UnexpectedExecution,
        clock.GetUtcNow().AddMinutes(1)));
    Check(Submit(queue, clock, bounded, UnexpectedExecution).Cancel(), "an oversized fingerprint does not consume its key");
}

static void DeadlineAndQueueCancellation()
{
    var queue = NewQueue(out var clock);
    int executions = 0;
    Action<Job> recordUnexpected = _ => executions++;
    string id = queue.Issue();
    var deadline = clock.GetUtcNow().AddSeconds(2);
    Job expiring = queue.Submit(id, "operation", recordUnexpected, deadline);
    Job clientTimedOut = Submit(queue, clock, queue.Issue(), recordUnexpected);
    Job revokedChannel = Submit(queue, clock, queue.Issue(), recordUnexpected);
    Job otherChannel = Submit(queue, clock, queue.Issue(), job => job.Finish(ToolResult.Text("ok")));

    Check(clientTimedOut.CancelIfQueued(), "queued MCP timeout removes work atomically");
    queue.CancelQueued(job => job.Id == revokedChannel.Id);
    clock.Advance(TimeSpan.FromSeconds(2));
    Check(queue.PumpOne() && !queue.PumpOne(), "expired and cancelled jobs must be skipped");
    Check(executions == 0, "no late execution after queued timeout, revocation or deadline");
    Check(expiring.State == "expired" && Result(expiring).Code == "expired", "start deadline is inclusive");
    Check(Result(clientTimedOut).Code == "cancelled" && Result(revokedChannel).Code == "cancelled", "cancelled jobs complete");
    Check(Result(otherChannel).Message == "ok", "cancelling one channel must not cancel another");
    Check(ReferenceEquals(queue.Submit(id, "operation", recordUnexpected, deadline), expiring), "expired job is not resubmitted");
    Reject("expired", () => queue.Submit(queue.Issue(), "operation", recordUnexpected, deadline));

    Job capped = queue.Submit(queue.Issue(), "operation", recordUnexpected, clock.GetUtcNow().AddDays(1));
    clock.Advance(TimeSpan.FromMinutes(2), advanceWallClock: false);
    Check(Result(capped).Code == "expired" && !queue.PumpOne() && executions == 0,
        "an arbitrarily long client deadline cannot bypass the server's monotonic queue limit");
}

static void CancellationVersusCommit()
{
    var queue = NewQueue(out var clock);
    Job cancelled = Submit(queue, clock, queue.Issue(), _ => { });
    Check(queue.PumpOne() && !cancelled.CancelIfQueued(), "MCP timeout cannot cancel an already running job");
    Check(cancelled.Cancel() && !cancelled.TryCommit(), "running cancellation prevents commit");
    cancelled.Finish(ToolResult.Text("late result"));
    Check(Result(cancelled).Code == "cancelled", "late result cannot turn cancellation into success");

    Job contested = Submit(queue, clock, queue.Issue(), _ => { });
    Check(queue.PumpOne(), "contested job must have started");
    var (committed, aborted) = Race(contested.TryCommit, contested.Cancel);
    Check(committed != aborted, "exactly one of concurrent commit and cancellation wins");
    if (committed)
    {
        Check(contested.State == "committing" && !contested.Cancel(), "commit cannot be interrupted");
        contested.Finish(ToolResult.Text("disk written"));
        Check(Result(contested).Message == "disk written", "commit result is not lost to cancellation");
    }
    else
        Check(Result(contested).Code == "cancelled" && !contested.TryCommit(), "cancelled work cannot commit later");

    Job failed = Submit(queue, clock, queue.Issue(), _ => throw new JobException("context_changed", "Document was replaced."));
    Check(queue.PumpOne() && failed.State == "failed" && Result(failed).Code == "context_changed", "handler failures finish the job");
}

static void LostResponses()
{
    var queue = NewQueue(out var clock);
    int writes = 0;
    string id = queue.Issue();
    Job original = Submit(queue, clock, id, _ => { });
    Check(queue.PumpOne(), "start deferred operation");
    clock.Advance(TimeSpan.FromHours(1));
    Check(ReferenceEquals(queue.Find(id), original) && original.State == "running", "key expiry cannot evict running work");
    Check(ReferenceEquals(Submit(queue, clock, id, UnexpectedExecution), original), "losing a response while running does not reschedule");
    Check(original.TryCommit(), "start deadline applies only before running");
    Check(!original.Cancel() && ReferenceEquals(queue.Find(id), original), "lost response after commit begins still has a status");
    writes++;
    original.Finish(ToolResult.Text("written FormKey"));
    var recovered = Submit(queue, clock, id, UnexpectedExecution);
    Check(Result(recovered).Message == "written FormKey" && writes == 1 && !queue.PumpOne(), "committed result survives a lost response");
}

static void ProcessExit()
{
    string executable = Environment.ProcessPath!;
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true };
    if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(ManualClock).Assembly.Location);
    start.ArgumentList.Add("exit-during-commit");
    using var child = Process.Start(start) ?? throw new InvalidOperationException("Failed to start job test child.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var output = child.StandardOutput.ReadToEndAsync(timeout.Token);
    try
    {
        child.WaitForExitAsync(timeout.Token).GetAwaiter().GetResult();
    }
    catch (OperationCanceledException)
    {
        child.Kill();
        throw;
    }
    string id = output.GetAwaiter().GetResult().Trim();
    Check(child.ExitCode == 0 && Guid.TryParseExact(id, "N", out _), "child exited during commit with a valid job key");

    var restarted = NewQueue(out var clock);
    Check(restarted.Find(id) is null, "a fresh server has no status for the prior process");
    Reject("outcome_unknown", () => Submit(restarted, clock, id, UnexpectedExecution));
    Check(!restarted.PumpOne(), "unknown outcome must not schedule the old operation in a fresh instance");
}

static void HistoryCountTimeAndBytes()
{
    var queue = NewQueue(out var clock, maxHistory: 1);
    Job running = Submit(queue, clock, queue.Issue(), _ => { });
    Check(queue.PumpOne(), "start long operation before filling history");
    Job first = Complete(queue, clock, ToolResult.Text("first"));
    Job second = Complete(queue, clock, ToolResult.Text("second"));
    Check(queue.Find(first.Id) is null && ReferenceEquals(queue.Find(second.Id), second), "count limit evicts the oldest terminal result");
    Reject("outcome_unknown", () => Submit(queue, clock, first.Id, UnexpectedExecution));
    clock.Advance(TimeSpan.FromSeconds(20));
    Check(queue.Find(second.Id) is null && ReferenceEquals(queue.Find(running.Id), running), "history TTL never evicts active jobs");
    Reject("outcome_unknown", () => Submit(queue, clock, second.Id, UnexpectedExecution));

    var bytes = NewQueue(out clock, maxHistoryBytes: 120);
    Job image = Complete(bytes, clock, ToolResult.Image(new byte[15], "image"));
    Job json = Complete(bytes, clock, ToolResult.Json(new JsonObject { ["name"] = new string('x', 30) }));
    Check(bytes.Find(image.Id) is null && ReferenceEquals(bytes.Find(json.Id), json), "PNG and JSON together count against history bytes");
    Job oversized = Complete(bytes, clock, ToolResult.Image(new byte[120], "large"));
    Check(bytes.Find(oversized.Id) is null && Result(oversized).Png?.Length == 120 && oversized.State == "succeeded",
        "an oversized completed result stays truthful for the current caller but is not retained");
    Check(ReferenceEquals(bytes.Find(json.Id), json), "an unretainable result does not evict other history");
}

static JobQueue NewQueue(out ManualClock clock, int maxQueued = 32, int maxActive = 64, int maxIssuedKeys = 128,
    int maxHistory = 128, long maxHistoryBytes = 32 * 1024 * 1024)
{
    clock = new ManualClock();
    return new JobQueue(clock, maxQueued, maxActive, maxIssuedKeys, maxHistory, maxHistoryBytes,
        keyLifetime: TimeSpan.FromSeconds(10), historyLifetime: TimeSpan.FromSeconds(20));
}

static Job Submit(JobQueue queue, TimeProvider clock, string id, Action<Job> handler) =>
    queue.Submit(id, "operation", handler, clock.GetUtcNow().AddMinutes(1));

static Job Complete(JobQueue queue, TimeProvider clock, ToolResult result)
{
    Job job = Submit(queue, clock, queue.Issue(), running => running.Finish(result));
    Check(queue.PumpOne() && job.State == "succeeded", "job completes successfully");
    return job;
}

static ToolResult Result(Job job) => job.Completion.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();

static void UnexpectedExecution(Job _) => throw new InvalidOperationException("Only the original handler may execute.");

static (T first, T second) Race<T>(Func<T> first, Func<T> second)
{
    using var barrier = new Barrier(2);
    var limit = TimeSpan.FromSeconds(5);
    Task<T> Start(Func<T> contender) => Task.Factory.StartNew(() =>
    {
        Check(barrier.SignalAndWait(limit), "race failed to start both contenders");
        return contender();
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    var a = Start(first);
    var b = Start(second);
    Task.WhenAll(a, b).WaitAsync(limit).GetAwaiter().GetResult();
    return (a.Result, b.Result);
}

static void Reject(string code, Action action)
{
    try { action(); }
    catch (JobException error) when (error.Code == code) { return; }
    throw new InvalidOperationException($"Expected job error {code}.");
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

sealed class ManualClock : TimeProvider
{
    long _ticks, _wallTicks;
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp() => _ticks;
    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UnixEpoch.AddTicks(_wallTicks);
    public void Advance(TimeSpan by, bool advanceWallClock = true)
    {
        _ticks += by.Ticks;
        if (advanceWallClock)
            _wallTicks += by.Ticks;
    }
}
