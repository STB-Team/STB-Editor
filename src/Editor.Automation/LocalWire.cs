using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace StbEditor.Automation;

public sealed record PipeReply(JsonObject Body, byte[]? Png = null);

internal sealed class LocalWire(Stream stream)
{
    internal const int Major = 1, Minor = 0;
    internal const string Mode = "live";
    internal const int JsonLimit = 4 * 1024 * 1024, PngLimit = 32 * 1024 * 1024, SecretLimit = 1024;
    internal static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan TransferTimeout = TimeSpan.FromSeconds(15);
    internal static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private readonly byte[] _length = new byte[4];

    internal static T? Field<T>(JsonObject body, string name) where T : class =>
        body[name] is JsonValue value && value.TryGetValue(out T? result) ? result : null;

    internal static bool IsNumber(JsonObject body, string name, int expected) =>
        body[name] is JsonValue value && value.TryGetValue(out int number) && number == expected;

    internal static bool VersionMatches(JsonObject body) => IsNumber(body, "major", Major) && IsNumber(body, "minor", Minor);

    internal static bool HelloMatches(JsonObject body, string id) => VersionMatches(body)
        && Field<string>(body, "instance_id") == id && Field<string>(body, "mode") == Mode
        && body["capabilities"] is JsonObject && body["limits"] is JsonObject;

    internal static JsonObject Failure(string code, string message) => new()
    {
        ["state"] = "failed", ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    internal static byte[] EncodeJson(JsonObject body)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(body);
        if (bytes.Length > JsonLimit) throw new IOException("Local API JSON frame exceeds its size limit.");
        return bytes;
    }

    internal static ReadOnlyMemory<byte> EncodeRequest(JsonObject request, string instanceId)
    {
        var encoded = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(encoded))
        {
            json.WriteStartObject();
            json.WriteString("instance_id", instanceId);
            foreach (var (name, value) in request)
            {
                if (name == "instance_id") continue;
                json.WritePropertyName(name);
                if (value is null) json.WriteNullValue();
                else value.WriteTo(json);
            }
            json.WriteEndObject();
        }
        if (encoded.WrittenCount > JsonLimit)
            throw new ArgumentException("Local API request exceeds its size limit.", nameof(request));
        return encoded.WrittenMemory;
    }

    internal static JsonObject DecodeJson(byte[] bytes)
    {
        try
        {
            _ = Utf8.GetCharCount(bytes);
            if (JsonNode.Parse(bytes) is not JsonObject obj) throw new IOException("Expected a local API JSON object.");
            // JsonObject builds its key index lazily. Reject duplicate top-level keys at the frame boundary.
            _ = obj.Count;
            return obj;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new IOException("Invalid local API JSON frame.", ex);
        }
    }

    internal async Task<JsonObject> ReadJson(CancellationToken token) => DecodeJson(await ReadFrame(JsonLimit, token).ConfigureAwait(false));

    internal async Task<JsonObject?> ReadRequest(CancellationToken idle, CancellationToken lifetime)
    {
        // Bound time for a partial header/body independently of an idle interactive session.
        if (await stream.ReadAsync(_length.AsMemory(0, 1), idle).ConfigureAwait(false) == 0) return null;
        using var transfer = Deadline(lifetime, TransferTimeout);
        await stream.ReadExactlyAsync(_length.AsMemory(1), transfer.Token).ConfigureAwait(false);
        return DecodeJson(await ReadBody(JsonLimit, transfer.Token, null, false).ConfigureAwait(false));
    }

    internal static byte[] EncodeSecret(string? secret)
    {
        if (string.IsNullOrEmpty(secret)) return [];
        if (secret.Length > SecretLimit || Utf8.GetByteCount(secret) > SecretLimit)
            throw new ArgumentException("The local API save secret exceeds its size limit.", nameof(secret));
        return Utf8.GetBytes(secret);
    }

    internal async Task<string?> ReadSecret(CancellationToken token)
    {
        byte[] bytes = await ReadFrame(SecretLimit, token, allowEmpty: true).ConfigureAwait(false);
        try { return bytes.Length == 0 ? null : Utf8.GetString(bytes); }
        catch (DecoderFallbackException) { throw new IOException("Invalid local API save authorization frame."); }
        finally { Array.Clear(bytes); }
    }

    internal async Task<PipeReply> ReadReply(CancellationToken token)
    {
        JsonObject body = await ReadJson(token).ConfigureAwait(false);
        int? size = PngSize(body);
        if (size is null) return new(body);
        byte[] png = await ReadFrame(PngLimit, token, size).ConfigureAwait(false);
        CheckPng(png);
        return new(body, png);
    }

    internal async Task WriteReply(PipeReply reply, CancellationToken token)
    {
        if (PngSize(reply.Body) != reply.Png?.Length) throw new IOException("Local API PNG length does not match artifact metadata.");
        if (reply.Png is not null) CheckPng(reply.Png);
        await WriteFrame(EncodeJson(reply.Body), token).ConfigureAwait(false);
        if (reply.Png is not null) await WriteFrame(reply.Png, token).ConfigureAwait(false);
    }

    private static int? PngSize(JsonObject body)
    {
        if (!body.TryGetPropertyValue("artifact", out JsonNode? node)) return null;
        if (node is not JsonObject artifact || string.IsNullOrWhiteSpace(Field<string>(artifact, "id"))
            || Field<string>(artifact, "mime") != "image/png" || artifact["size"] is not JsonValue value
            || !value.TryGetValue(out int size) || size is < 8 or > PngLimit)
            throw new IOException("Invalid local API PNG artifact metadata.");
        return size;
    }

    private static void CheckPng(byte[] bytes)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!bytes.AsSpan().StartsWith(signature)) throw new IOException("Invalid local API PNG signature.");
    }

    private async Task<byte[]> ReadFrame(int max, CancellationToken token, int? expected = null, bool allowEmpty = false)
    {
        await stream.ReadExactlyAsync(_length, token).ConfigureAwait(false);
        return await ReadBody(max, token, expected, allowEmpty).ConfigureAwait(false);
    }

    private async Task<byte[]> ReadBody(int max, CancellationToken token, int? expected, bool allowEmpty)
    {
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(_length);
        if (size > max || (!allowEmpty && size == 0) || (expected is int exact && size != exact))
            throw new IOException("Invalid local API frame length.");
        if (size == 0) return [];
        var payload = new byte[(int)size];
        await stream.ReadExactlyAsync(payload, token).ConfigureAwait(false);
        return payload;
    }

    internal async Task WriteFrame(ReadOnlyMemory<byte> payload, CancellationToken token)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(_length, (uint)payload.Length);
        await stream.WriteAsync(_length, token).ConfigureAwait(false);
        if (payload.Length != 0) await stream.WriteAsync(payload, token).ConfigureAwait(false);
    }

    internal static CancellationTokenSource Deadline(CancellationToken parent, TimeSpan timeout)
    {
        var timer = CancellationTokenSource.CreateLinkedTokenSource(parent);
        timer.CancelAfter(timeout);
        return timer;
    }
}
