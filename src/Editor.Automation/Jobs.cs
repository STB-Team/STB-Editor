using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text;
using System.Text.Json;

namespace StbEditor.Automation;

public sealed class JobException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class Job
{
    static readonly ToolResult Cancelled = ToolResult.Text("Job cancelled before commit.", true, "cancelled");
    static readonly ToolResult Expired = ToolResult.Text("Job did not start before its deadline.", true, "expired");

    internal enum Phase { Queued, Running, Committing, Succeeded, Failed, Cancelled, Expired }

    readonly JobQueue _owner;
    readonly TaskCompletionSource<ToolResult> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal readonly string Fingerprint;
    internal readonly DateTimeOffset StartDeadline;
    internal readonly long EnqueuedAt;
    internal Action<Job>? Execute;
    internal LinkedListNode<Job>? QueueNode;
    internal Phase Current;

    internal Job(JobQueue owner, string id, string fingerprint, Action<Job> execute, DateTimeOffset deadline, long enqueuedAt)
    {
        _owner = owner;
        Id = id;
        Fingerprint = fingerprint;
        Execute = execute;
        StartDeadline = deadline;
        EnqueuedAt = enqueuedAt;
    }

    public string Id { get; }
    public string State => _owner.GetPhase(this) switch
    {
        Phase.Queued => "queued",
        Phase.Running => "running",
        Phase.Committing => "committing",
        Phase.Succeeded => "succeeded",
        Phase.Failed => "failed",
        Phase.Cancelled => "cancelled",
        Phase.Expired => "expired",
        _ => throw new InvalidOperationException("Invalid job state."),
    };
    public Task<ToolResult> Completion
    {
        get
        {
            var task = _completion.Task;
            if (!task.IsCompleted)
                _owner.GetPhase(this);
            return task;
        }
    }

    public bool Cancel() => _owner.Cancel(this, queuedOnly: false);
    public bool CancelIfQueued() => _owner.Cancel(this, queuedOnly: true);

    // Mutating handlers must check their context and permissions and win this transition before committing.
    public bool TryCommit() => _owner.TryCommit(this);

    // Repeated readers share the result, so neither the handler nor readers may modify its payload after Finish.
    public void Finish(ToolResult result) => _owner.Finish(this, result);

    internal static ToolResult CancellationResult(bool expired) => expired ? Expired : Cancelled;
    internal void Publish(ToolResult result) => _completion.SetResult(result);
}

// One queue per server instance, shared by its transports. A single UI dispatcher calls PumpOne.
public sealed class JobQueue
{
    readonly record struct Retained(string Id, long FinishedAt, long Bytes);

    readonly object _gate = new();
    readonly TimeProvider _clock;
    readonly int _maxQueued, _maxActive, _maxIssuedKeys, _maxHistory, _maxFingerprintBytes;
    readonly long _maxHistoryBytes;
    readonly TimeSpan _keyLifetime, _historyLifetime, _maxQueueWait;
    readonly Dictionary<string, long> _issued = new(StringComparer.Ordinal);
    readonly Dictionary<string, Job> _jobs = new(StringComparer.Ordinal);
    readonly LinkedList<Job> _queued = new();
    readonly Queue<Retained> _history = new();
    long _historyBytes;
    int _active;

    public JobQueue(TimeProvider? timeProvider = null, int maxQueued = 32, int maxActive = 64,
        int maxIssuedKeys = 128, int maxHistory = 128, long maxHistoryBytes = 32L * 1024 * 1024,
        int maxFingerprintBytes = 256, TimeSpan? keyLifetime = null, TimeSpan? historyLifetime = null,
        TimeSpan? maxQueueWait = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueued);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxActive);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxIssuedKeys);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHistory);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxHistoryBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxFingerprintBytes);
        _clock = timeProvider ?? TimeProvider.System;
        _maxQueued = maxQueued;
        _maxActive = maxActive;
        _maxIssuedKeys = maxIssuedKeys;
        _maxHistory = maxHistory;
        _maxHistoryBytes = maxHistoryBytes;
        _maxFingerprintBytes = maxFingerprintBytes;
        _keyLifetime = keyLifetime ?? TimeSpan.FromMinutes(2);
        _historyLifetime = historyLifetime ?? TimeSpan.FromMinutes(10);
        _maxQueueWait = maxQueueWait ?? TimeSpan.FromMinutes(2);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_keyLifetime, TimeSpan.Zero, nameof(keyLifetime));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_historyLifetime, TimeSpan.Zero, nameof(historyLifetime));
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(_maxQueueWait, TimeSpan.Zero, nameof(maxQueueWait));
    }

    public static string Fingerprint(string method, JsonElement arguments, JsonObject? expected)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartArray();
            writer.WriteStringValue(method);
            Canonical(writer, arguments);
            if (expected is not null) Canonical(writer, JsonSerializer.SerializeToElement(expected));
            writer.WriteEndArray();
        }
        return Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
    }

    private static void Canonical(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var p in value.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(p.Name);
                Canonical(writer, p.Value);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray()) Canonical(writer, item);
            writer.WriteEndArray();
        }
        else value.WriteTo(writer);
    }

    public string Issue()
    {
        lock (_gate)
        {
            long timestamp = _clock.GetTimestamp();
            PruneLocked(_clock.GetUtcNow(), timestamp);
            if (_issued.Count >= _maxIssuedKeys)
                throw new JobException("queue_full", "Too many unused job keys.");

            string id = Guid.NewGuid().ToString("N");
            _issued.Add(id, timestamp);
            return id;
        }
    }

    public Job Submit(string id, string fingerprint, Action<Job> execute, DateTimeOffset deadline)
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock.GetUtcNow();
            long timestamp = _clock.GetTimestamp();
            PruneLocked(now, timestamp);
            if (_jobs.TryGetValue(id, out var existing))
                return string.Equals(existing.Fingerprint, fingerprint, StringComparison.Ordinal) ? existing
                    : throw new JobException("conflict", "Job key was already used for a different request.");
            if (!_issued.ContainsKey(id))
                throw new JobException("outcome_unknown", "Job key is unknown or no longer retained. Check the outcome before retrying.");
            if (deadline <= now)
                throw new JobException("expired", "Start deadline has already passed.");
            if (_queued.Count >= _maxQueued || _active >= _maxActive)
                throw new JobException("queue_full", "Job queue is full.");
            if (fingerprint.Length > _maxFingerprintBytes || Encoding.UTF8.GetByteCount(fingerprint) > _maxFingerprintBytes)
                throw new JobException("invalid_request", "Job fingerprint is too large.");

            var job = new Job(this, id, fingerprint, execute, deadline, timestamp);
            _jobs.Add(id, job);
            _issued.Remove(id);
            job.QueueNode = _queued.AddLast(job);
            _active++;
            return job;
        }
    }

    public Job? Find(string id)
    {
        lock (_gate)
        {
            PruneLocked(_clock.GetUtcNow(), _clock.GetTimestamp());
            return _jobs.GetValueOrDefault(id);
        }
    }

    public bool HasWork
    {
        get
        {
            lock (_gate)
            {
                PruneLocked(_clock.GetUtcNow(), _clock.GetTimestamp());
                return _queued.Count != 0;
            }
        }
    }

    public bool PumpOne()
    {
        Job job;
        Action<Job> execute;
        lock (_gate)
        {
            PruneLocked(_clock.GetUtcNow(), _clock.GetTimestamp());
            if (_queued.First is not { } next)
                return false;
            job = next.Value;
            execute = job.Execute!;
            RemoveQueuedLocked(job);
            job.Current = Job.Phase.Running;
        }

        try
        {
            execute(job);
        }
        catch (JobException error)
        {
            job.Finish(ToolResult.Text(error.Message, true, error.Code));
        }
        catch (Exception)
        {
            job.Finish(ToolResult.Text("Job execution failed.", true, "internal_error"));
        }
        return true;
    }

    public void CancelQueued(Predicate<Job> predicate)
    {
        Job[] candidates;
        lock (_gate)
        {
            PruneLocked(_clock.GetUtcNow(), _clock.GetTimestamp());
            if (_queued.Count == 0)
                return;
            candidates = new Job[_queued.Count];
            _queued.CopyTo(candidates, 0);
        }

        // The predicate may call back into the queue. Recheck that each match is still queued.
        foreach (var job in candidates)
            if (predicate(job))
                job.CancelIfQueued();
    }

    internal Job.Phase GetPhase(Job job)
    {
        lock (_gate)
        {
            ExpireIfQueuedLocked(job);
            return job.Current;
        }
    }

    internal bool Cancel(Job job, bool queuedOnly)
    {
        lock (_gate)
        {
            ExpireIfQueuedLocked(job);
            if (job.Current != Job.Phase.Queued && (queuedOnly || job.Current != Job.Phase.Running))
                return false;
            AbortLocked(job, expired: false, _clock.GetTimestamp());
            return true;
        }
    }

    internal bool TryCommit(Job job)
    {
        lock (_gate)
        {
            if (job.Current != Job.Phase.Running)
                return false;
            job.Current = Job.Phase.Committing;
            return true;
        }
    }

    internal void Finish(Job job, ToolResult result)
    {
        lock (_gate)
            if (job.Current is not (Job.Phase.Running or Job.Phase.Committing))
                return;

        // Serialization and user-defined JSON converters must not hold up status or cancellation.
        long bytes = RetainedBytes(job, result);
        lock (_gate)
        {
            if (job.Current is Job.Phase.Running or Job.Phase.Committing)
                CompleteLocked(job, result.IsError ? Job.Phase.Failed : Job.Phase.Succeeded, result, bytes, _clock.GetTimestamp());
        }
    }

    void PruneLocked(DateTimeOffset now, long timestamp)
    {
        foreach (var (id, issuedAt) in _issued)
            if (_clock.GetElapsedTime(issuedAt, timestamp) >= _keyLifetime)
                _issued.Remove(id); // Dictionary removal does not invalidate its enumerators on .NET.
        PruneHistoryLocked(timestamp);

        for (var node = _queued.First; node is not null;)
        {
            var next = node.Next;
            var job = node.Value;
            if (DeadlineReached(job, now, timestamp))
                AbortLocked(job, expired: true, timestamp);
            node = next;
        }
    }

    bool DeadlineReached(Job job, DateTimeOffset now, long timestamp) =>
        job.StartDeadline <= now || _clock.GetElapsedTime(job.EnqueuedAt, timestamp) >= _maxQueueWait;

    void ExpireIfQueuedLocked(Job job)
    {
        if (job.Current != Job.Phase.Queued)
            return;
        long timestamp = _clock.GetTimestamp();
        if (DeadlineReached(job, _clock.GetUtcNow(), timestamp))
            AbortLocked(job, expired: true, timestamp);
    }

    void RemoveQueuedLocked(Job job)
    {
        _queued.Remove(job.QueueNode!);
        job.QueueNode = null;
        job.Execute = null;
    }

    void AbortLocked(Job job, bool expired, long timestamp)
    {
        if (job.Current == Job.Phase.Queued)
            RemoveQueuedLocked(job);
        var result = Job.CancellationResult(expired);
        CompleteLocked(job, expired ? Job.Phase.Expired : Job.Phase.Cancelled, result, RetainedBytes(job, result), timestamp);
    }

    void CompleteLocked(Job job, Job.Phase phase, ToolResult result, long bytes, long timestamp)
    {
        job.Current = phase;
        _active--;
        PruneHistoryLocked(timestamp);
        if (bytes <= _maxHistoryBytes)
        {
            while (_history.Count >= _maxHistory || bytes > _maxHistoryBytes - _historyBytes)
                EvictOldestLocked();
            _history.Enqueue(new Retained(job.Id, timestamp, bytes));
            _historyBytes += bytes;
        }
        else
        {
            // A caller already holding the job still receives the true result, including after commit.
            _jobs.Remove(job.Id);
        }
        job.Publish(result);
    }

    void PruneHistoryLocked(long timestamp)
    {
        while (_history.TryPeek(out var oldest) && _clock.GetElapsedTime(oldest.FinishedAt, timestamp) >= _historyLifetime)
            EvictOldestLocked();
    }

    void EvictOldestLocked()
    {
        var oldest = _history.Dequeue();
        _jobs.Remove(oldest.Id);
        _historyBytes -= oldest.Bytes;
    }

    long RetainedBytes(Job job, ToolResult result)
    {
        long bytes = (long)job.Id.Length + Encoding.UTF8.GetByteCount(job.Fingerprint) + (result.Png?.Length ?? 0)
            + (result.Message is { } message ? Encoding.UTF8.GetByteCount(message) : 0)
            + (result.Code is { } code ? Encoding.UTF8.GetByteCount(code) : 0);
        if (bytes > _maxHistoryBytes || result.Data is not { } data)
            return bytes;

        using var buffer = new DiscardedJsonBuffer();
        using var writer = new Utf8JsonWriter(buffer);
        data.WriteTo(writer);
        writer.Flush();
        return bytes + writer.BytesCommitted;
    }

    // Reuse each segment after the writer counts it rather than storing a second copy of the JSON.
    sealed class DiscardedJsonBuffer : IBufferWriter<byte>, IDisposable
    {
        byte[]? _segment;

        public void Advance(int count) { }

        public Memory<byte> GetMemory(int sizeHint)
        {
            if (_segment is null || _segment.Length < sizeHint)
            {
                Dispose();
                _segment = ArrayPool<byte>.Shared.Rent(Math.Max(1, sizeHint));
            }
            return _segment;
        }

        public Span<byte> GetSpan(int sizeHint) => GetMemory(sizeHint).Span;

        public void Dispose()
        {
            if (_segment is { } segment)
            {
                ArrayPool<byte>.Shared.Return(segment);
                _segment = null;
            }
        }
    }
}
