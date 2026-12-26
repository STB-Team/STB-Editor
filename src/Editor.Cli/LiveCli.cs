using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StbEditor.Cli;

internal static class LiveCli
{
    private const int DefaultTimeoutMs = 120_000;
    private const int MaxTimeoutMs = 900_000;
    private const int MaxJsonBytes = 4 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private const string Help = """
        STB Editor Live automation (local Windows session, no MCP)

        stbedit-cli live [help|--help]
        stbedit-cli live sessions [--exe PATH]
        stbedit-cli live start [--game PATH] [--cell ID] [--settings-dir PATH] [--exe PATH] [--timeout-ms N]
        stbedit-cli live health|status|wait [connection options]
        stbedit-cli live commands (--search QUERY | --describe NAME) [connection options]
        stbedit-cli live call NAME [--args JSON | --args-file PATH|-] [--expected JSON]
            [--request-id KEY] [--start-deadline UTC] [--wait-ms N] [connection options]
        stbedit-cli live job status|wait|cancel ID [--wait-ms N for wait] [connection options]
        stbedit-cli live survey [--cell ID] [--center X Y Z --radius R] [--max-width N]
            [--output-dir DIR] [connection options]
        stbedit-cli live session [--start [--allow-save] [--game PATH] [--cell ID] [--settings-dir PATH]]
            [connection options]

        Connection: --exe PATH (default: STBEditor.exe next to CLI or one directory up)
                    --instance ID (required if more than one session matches; not for launch)
                    --timeout-ms N (1..900000, default 120000)
        Artifact output (call/job/session): --artifacts DIR (scratch directory; default: system temp)
        survey: five views of --center X Y Z at --radius R (Skyrim units); both are required
        without --cell. With --cell, also capture the arrival view and leave that cell open.
        The camera and view options are restored before publishing manifest.json. Do not move
        the camera or change the scene while shooting. Use a fresh scratch --output-dir
        (default: new system temp directory). --max-width is 128..4096 (default 1024).
        start/session --start explicitly launch the GUI; enable Local API in View > AI / MCP first.
        wait polls get_status until data are loaded. health does not wait for the UI.
        call/session wait for a terminal job by default. Set wait_ms (CLI: --wait-ms) to 0
        for an immediate receipt or 1..5000 for one bounded wait. Then poll/cancel by job ID.
        A timeout does not cancel the job. No automatic reconnect or repeat.

        session: UTF-8 JSON Lines, one input request and one output reply per line, no startup banner.
          {"method":"hello"}
          {"method":"commands.search","args":{"query":"cell"}}
          {"method":"screenshot","args":{"max_width":800},"wait_ms":0}
          {"method":"job.wait","args":{"job_id":"JOB_ID","timeout_ms":1000}}
          {"method":"job.cancel","args":{"job_id":"JOB_ID"}}
        Use key.issue (or live call key.issue) to reserve a request ID explicitly.
        Otherwise the CLI issues it for each tool.
        Only session --start --allow-save can pass a launch secret, and only for save_plugin.
        Results are JSON with statuses: exit 0 success/receipt, 1 refusal, 2 input/connection error,
        3 uncertain outcome requiring reconciliation. Help is plain text.
        """;

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = Utf8;
        Console.InputEncoding = Utf8;
        using var stop = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) => { e.Cancel = true; stop.Cancel(); };
        Console.CancelKeyPress += onCancel;
        try
        {
            var options = ParseOptions(args);
            if (options.Command == "help")
            {
                Console.WriteLine(Help);
                return 0;
            }

            var timeout = TimeSpan.FromMilliseconds(options.TimeoutMs);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            deadline.CancelAfter(timeout);
            var ct = deadline.Token;
            var exe = LiveConnection.ResolveExe(options.Exe);
            if (options.Command == "sessions")
                return Write(LiveConnection.List(exe));

            if (options.Command == "session")
            {
                await using var interactive = await LiveConnection.OpenAsync(exe, options, ct);
                return await RunSessionAsync(interactive, timeout, stop.Token);
            }

            // Validate and read the complete input before opening a session or submitting anything.
            if (options.Command == "survey")
            {
                options.Artifacts = Survey.PrepareDirectory(options.Artifacts);
                await using var survey = await LiveConnection.OpenAsync(exe, options, ct);
                return Write(await Survey.RunAsync(survey, options, ct, stop.Token));
            }
            var request = await MakeRequestAsync(options, ct);
            await using var connection = await LiveConnection.OpenAsync(exe, options, ct);
            if (options.Command == "start")
                return Write(connection.Started());
            if (options.Command == "wait")
                return Write(await connection.WaitReadyAsync(ct));
            return Write(await connection.RunAsync(request!, ct));
        }
        catch (LiveFailure failure) { return Write(failure.Body); }
        catch (OperationCanceledException)
        {
            return Write(LiveFailure.Error(stop.IsCancellationRequested ? "interrupted" : "timeout",
                stop.IsCancellationRequested ? "The CLI was interrupted." : "The CLI deadline elapsed.").Body);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Write(LiveFailure.Error("connection_error", ex.Message).Body);
        }
        finally { Console.CancelKeyPress -= onCancel; }
    }

    private static async Task<int> RunSessionAsync(LiveConnection connection, TimeSpan timeout, CancellationToken stop)
    {
        int exitCode = 0;
        using var input = new StreamReader(Console.OpenStandardInput(), Utf8, detectEncodingFromByteOrderMarks: false);
        while (await input.ReadLineAsync(stop) is { } line)
        {
            JsonObject response;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
                deadline.CancelAfter(timeout);
                response = await connection.RunAsync(ParseObject(line, "session line"), deadline.Token);
            }
            catch (LiveFailure failure) { response = failure.Body; }
            catch (OperationCanceledException) when (!stop.IsCancellationRequested)
            {
                response = LiveFailure.Error("timeout", "The CLI deadline elapsed.").Body;
            }
            exitCode = Math.Max(exitCode, Write(response));
            if (!connection.Connected || stop.IsCancellationRequested) break;
        }
        return exitCode;
    }

    private static int Write(JsonObject body)
    {
        Console.WriteLine(body.ToJsonString());
        Console.Out.Flush();
        var error = body["error"] as JsonObject;
        return Text(error?["code"]) switch
        {
            "outcome_unknown" => 3,
            "bad_input" or "invalid_request" or "invalid_arguments" or "unknown_method" or "unknown_command" or
                "connection_error" or "connection_lost" or "no_session" or "ambiguous_session" or "session_closed" or
                "protocol_error" or "start_failed" or "timeout" or "interrupted" or "artifact_write_failed" => 2,
            _ => error is not null || Text(body["state"]) is "failed" or "cancelled" or "expired" ? 1 : 0,
        };
    }

    private static LiveOptions ParseOptions(string[] args)
    {
        if (args is [] or ["help" or "--help" or "-h"]) return new("help");
        var command = args[0];
        int operands = command switch
        {
            "call" => 1,
            "job" => 2,
            "sessions" or "start" or "health" or "status" or "wait" or "commands" or "session" or "survey" => 0,
            _ => throw Input($"Unknown live command '{command}'. See 'stbedit-cli live --help'."),
        };
        if (args is [_, "--help" or "-h"]) return new("help");
        if (args.Length <= operands) throw Input($"Missing operand for live {command}. See 'stbedit-cli live --help'.");
        for (int i = 1; i <= operands; i++)
            if (string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith('-')) throw Input($"Missing operand for live {command}.");

        var options = new LiveOptions(command)
        {
            Operand = operands > 0 ? args[1] : null,
            JobId = operands > 1 ? args[2] : null,
        };
        if (command == "job" && options.Operand is not ("status" or "wait" or "cancel"))
            throw Input("'job' requires status, wait or cancel and a job ID.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = operands + 1; i < args.Length; i++)
        {
            string option = args[i];
            if (!seen.Add(option)) throw Input($"Option '{option}' was specified more than once.");
            switch (option)
            {
                case "--exe": options.Exe = Value(); break;
                case "--instance" when command is not ("start" or "sessions"): options.Instance = Value(); break;
                case "--timeout-ms" when command != "sessions": options.TimeoutMs = Milliseconds(Value(), option, 1, MaxTimeoutMs); break;
                case "--artifacts" when command is "call" or "job" or "session": options.Artifacts = Value(); break;
                case "--output-dir" when command == "survey": options.Artifacts = Value(); break;
                case "--center" when command == "survey":
                    options.SurveyCenter = [Survey.Number(Value(), option), Survey.Number(Value(), option), Survey.Number(Value(), option)];
                    break;
                case "--radius" when command == "survey":
                    options.SurveyRadius = Survey.Number(Value(), option, positive: true);
                    break;
                case "--max-width" when command == "survey": options.SurveyMaxWidth = Milliseconds(Value(), option, 128, 4096); break;
                case "--start" when command == "session": options.Start = true; break;
                case "--allow-save" when command == "session": options.AllowSave = true; break;
                case "--game" when command is "start" or "session": options.Game = Value(); break;
                case "--cell" when command is "start" or "session" or "survey": options.Cell = Value(); break;
                case "--settings-dir" when command is "start" or "session": options.SettingsDir = Value(); break;
                case "--search" when command == "commands": options.Search = Value(allowEmpty: true); break;
                case "--describe" when command == "commands": options.Describe = Value(); break;
                case "--args" when command == "call": options.Args = Value(); break;
                case "--args-file" when command == "call": options.ArgsFile = Value(); break;
                case "--expected" when command == "call": options.Expected = Value(); break;
                case "--request-id" when command == "call": options.RequestId = Value(); break;
                case "--start-deadline" when command == "call": options.StartDeadline = Value(); break;
                case "--wait-ms" when command == "call" || command == "job" && options.Operand == "wait":
                    options.WaitMs = Milliseconds(Value(), option, 0, LiveConnection.MaxWaitMs);
                    break;
                default: throw Input($"Unexpected option '{option}' for live {command}.");
            }

            string Value(bool allowEmpty = false)
            {
                if (++i == args.Length || !allowEmpty && string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw Input($"Option '{option}' requires a value.");
                return args[i];
            }
        }

        if (options.Start && options.Instance is not null) throw Input("--start and --instance are mutually exclusive.");
        if (command == "session" && !options.Start && (options.AllowSave || options.Game is not null || options.Cell is not null || options.SettingsDir is not null))
            throw Input("Launch options for session require --start.");
        if (command == "survey" && options.Cell is null && (options.SurveyCenter is null || options.SurveyRadius is null))
            throw Input("survey requires --cell or both --center X Y Z and --radius R.");
        if (options.Args is not null && options.ArgsFile is not null) throw Input("Use only one of --args and --args-file.");
        if (command == "commands" && (options.Search is null) == (options.Describe is null))
            throw Input("Specify exactly one of --search and --describe.");
        return options;
    }

    private static int Milliseconds(string value, string option, int min, int max) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int ms) && ms >= min && ms <= max
            ? ms : throw Input($"'{option}' must be an integer from {min} to {max}.");

    private static async Task<JsonObject?> MakeRequestAsync(LiveOptions options, CancellationToken ct)
    {
        switch (options.Command)
        {
            case "start" or "wait": return null;
            case "health": return new() { ["method"] = "health" };
            case "status": return new() { ["method"] = "get_status" };
            case "commands": return options.Search is { } query
                ? new() { ["method"] = "commands.search", ["args"] = new JsonObject { ["query"] = query } }
                : new() { ["method"] = "commands.describe", ["args"] = new JsonObject { ["name"] = options.Describe } };
            case "job":
                var job = new JsonObject { ["job_id"] = options.JobId };
                if (options.Operand == "wait") job["timeout_ms"] = options.WaitMs ?? LiveConnection.MaxWaitMs;
                return new() { ["method"] = $"job.{options.Operand}", ["args"] = job };
            case "call":
                var args = options.ArgsFile is { } path ? await ReadArgsAsync(path, ct) : options.Args;
                var request = new JsonObject { ["method"] = options.Operand };
                if (args is not null) request["args"] = ParseObject(args, "arguments");
                if (options.RequestId is { } key) request["request_id"] = key;
                if (options.Expected is { } expected) request["expected"] = ParseObject(expected, "expected context");
                if (options.StartDeadline is { } deadline) request["start_deadline"] = deadline;
                if (options.WaitMs is { } wait) request["wait_ms"] = wait;
                LiveConnection.ValidateRequest(request, toolOnly: true);
                return request;
            default: throw new InvalidOperationException($"No request for {options.Command}.");
        }
    }

    private static async Task<string> ReadArgsAsync(string path, CancellationToken ct)
    {
        try
        {
            using var stream = path == "-" ? Console.OpenStandardInput() : File.OpenRead(path);
            if (stream.CanSeek && stream.Length > MaxJsonBytes) throw Input("Arguments exceed the 4 MiB JSON limit.");
            using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false);
            var buffer = new char[4096];
            var text = new StringBuilder();
            int count;
            while ((count = await reader.ReadAsync(buffer.AsMemory(), ct)) != 0)
            {
                if (text.Length + count > MaxJsonBytes) throw Input("Arguments exceed the 4 MiB JSON limit.");
                text.Append(buffer, 0, count);
            }
            return text.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw Input($"Could not read the UTF-8 arguments: {ex.Message}");
        }
    }

    private static JsonObject ParseObject(string text, string name)
    {
        if (Utf8.GetByteCount(text) > MaxJsonBytes) throw Input($"The {name} exceeds the 4 MiB JSON limit.");
        try
        {
            return JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject
                ?? throw Input($"The {name} must be a JSON object.");
        }
        catch (JsonException) { throw Input($"The {name} is not valid JSON (duplicate fields are not allowed)."); }
    }

    internal static string? Text(JsonNode? value) => value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;
    internal static LiveFailure Input(string message) => LiveFailure.Error("bad_input", message);

    internal sealed class LiveOptions(string command)
    {
        public string Command { get; } = command;
        public string? Operand, JobId, Exe, Instance, Artifacts, Game, Cell, SettingsDir, Search, Describe, Args, ArgsFile, Expected, RequestId, StartDeadline;
        public bool Start = command == "start", AllowSave;
        public int TimeoutMs = DefaultTimeoutMs;
        public int? WaitMs;
        public double[]? SurveyCenter;
        public double? SurveyRadius;
        public int SurveyMaxWidth = 1024;
    }
}

internal sealed class LiveFailure(JsonObject body) : Exception(LiveCli.Text(body["error"]?["message"]))
{
    internal JsonObject Body { get; } = body;

    internal static LiveFailure Error(string code, string message, string? request = null, string? job = null, JsonObject? details = null)
    {
        var error = new JsonObject { ["code"] = code, ["message"] = message };
        if (details is not null) error["details"] = details;
        var body = new JsonObject { ["state"] = "failed", ["error"] = error };
        if (request is not null) body["request_id"] = request;
        if (job is not null) body["job_id"] = job;
        return new(body);
    }
}
