using System.Text.Json;

namespace LLMGateway.Services;

// Only the compatibility surface adapts JSON. Native /codex always streams unchanged.
internal static class ResponsesAdapter
{
    internal const int MaxJson = 8 * 1024 * 1024;

    internal static bool NativeUpload(HttpRequest request) =>
        request.ContentLength > MaxJson &&
        request.Headers.Accept.Any(s => s?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true);

    private static async Task<MemoryStream> ReadAsync(Stream source, Action progress,
        CancellationToken cancel, bool upload)
    {
        var data = new MemoryStream();
        var buffer = new byte[32 * 1024];
        int n;
        while ((n = await source.ReadAsync(buffer, cancel)) > 0)
        {
            progress();
            if (data.Length + n > MaxJson)
            {
                if (upload) throw new BadHttpRequestException("Use the streaming endpoint.", 413);
                throw new InvalidDataException();
            }
            data.Write(buffer, 0, n);
        }
        return data;
    }

    internal static async Task<(HttpContent Content, bool Stream)> PrepareAsync(
        HttpRequest request, Action progress, CancellationToken cancel)
    {
        if (request.ContentLength > MaxJson) throw new BadHttpRequestException("Use the streaming endpoint.", 413);
        using var body = await ReadAsync(request.Body, progress, cancel, true);
        var bytes = body.GetBuffer().AsMemory(0, (int)body.Length);
        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("model", out var model) || model.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(model.GetString()) ||
                !root.TryGetProperty("input", out var input) || input.ValueKind is not (JsonValueKind.String or JsonValueKind.Array) ||
                (root.TryGetProperty("stream", out var streaming) && streaming.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) ||
                (root.TryGetProperty("store", out var store) && store.ValueKind != JsonValueKind.False) ||
                (root.TryGetProperty("instructions", out var instructions) && instructions.ValueKind != JsonValueKind.String))
                throw new BadHttpRequestException("Invalid or unsupported Responses fields.", 400);
            var stream = streaming.ValueKind == JsonValueKind.True;
            if (stream && store.ValueKind == JsonValueKind.False && input.ValueKind == JsonValueKind.Array &&
                instructions.ValueKind == JsonValueKind.String)
                return (new ByteArrayContent(body.GetBuffer(), 0, (int)body.Length), true);

            using var output = new MemoryStream();
            using (var writer = new Utf8JsonWriter(output))
            {
                writer.WriteStartObject();
                writer.WriteBoolean("stream", true);
                writer.WriteBoolean("store", false);
                if (instructions.ValueKind == JsonValueKind.Undefined)
                    writer.WriteString("instructions", "You are a helpful assistant.");
                foreach (var field in root.EnumerateObject())
                {
                    if (field.NameEquals("store") || field.NameEquals("stream")) continue;
                    if (!field.NameEquals("input") || input.ValueKind == JsonValueKind.Array)
                    {
                        field.WriteTo(writer);
                        continue;
                    }
                    writer.WriteStartArray("input");
                    writer.WriteStartObject();
                    writer.WriteString("type", "message");
                    writer.WriteString("role", "user");
                    writer.WriteStartArray("content");
                    writer.WriteStartObject();
                    writer.WriteString("type", "input_text");
                    writer.WriteString("text", input.GetString());
                    writer.WriteEndObject();
                    writer.WriteEndArray();
                    writer.WriteEndObject();
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
            }
            return (new ByteArrayContent(output.GetBuffer(), 0, (int)output.Length), stream);
        }
        catch (JsonException)
        {
            throw new BadHttpRequestException("Invalid JSON.", 400);
        }
    }

    internal static async Task WriteResultAsync(HttpResponse response, Stream source, bool post,
        Action progress, CancellationToken cancel)
    {
        using var data = await ReadAsync(source, progress, cancel, false);
        using var result = new MemoryStream();
        try
        {
            using var json = new Utf8JsonWriter(result);
            var bytes = data.GetBuffer().AsMemory(0, (int)data.Length);
            if (post) WriteCompleted(json, bytes);
            else WriteModels(json, bytes);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new InvalidDataException();
        }
        response.ContentType = "application/json";
        response.Headers.Remove("ETag");
        await response.Body.WriteAsync(result.GetBuffer().AsMemory(0, (int)result.Length), cancel);
    }

    private static void WriteModels(Utf8JsonWriter writer, ReadOnlyMemory<byte> bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        writer.WriteStartObject();
        writer.WriteString("object", "list");
        writer.WriteStartArray("data");
        foreach (var entry in doc.RootElement.GetProperty("models").EnumerateArray())
        {
            if (entry.TryGetProperty("visibility", out var v) && v.GetString() != "list") continue;
            if (!entry.TryGetProperty("slug", out var name) || string.IsNullOrWhiteSpace(name.GetString())) continue;
            writer.WriteStartObject();
            writer.WriteString("id", name.GetString());
            writer.WriteString("object", "model");
            writer.WriteNumber("created", 0);
            writer.WriteString("owned_by", "openai");
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static void WriteCompleted(Utf8JsonWriter writer, ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Span.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        var items = new SortedDictionary<int, JsonElement>();
        // Codex emits a single JSON value per data line. A dropped stream cannot be a success.
        while (!bytes.IsEmpty)
        {
            int newline = bytes.Span.IndexOf((byte)'\n');
            var line = newline < 0 ? bytes : bytes[..newline];
            bytes = newline < 0 ? default : bytes[(newline + 1)..];
            if (!line.Span.StartsWith("data:"u8)) continue;
            var data = line[5..];
            if (data.Span.Trim((byte)' ').StartsWith("[DONE]"u8)) break;
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var type)) continue;
            if (type.ValueEquals("response.output_item.done") && root.TryGetProperty("item", out var item))
            {
                var index = root.TryGetProperty("output_index", out var i) && i.TryGetInt32(out var n) ? n : items.Count;
                items[index] = item.Clone();
                continue;
            }
            if (type.ValueEquals("error") || type.ValueEquals("response.failed")) throw new InvalidDataException();
            if (!type.ValueEquals("response.completed") && !type.ValueEquals("response.incomplete")) continue;
            var response = root.GetProperty("response");
            if (response.ValueKind != JsonValueKind.Object) throw new InvalidDataException();
            if (items.Count == 0 || response.TryGetProperty("output", out var output) &&
                output.ValueKind == JsonValueKind.Array && output.GetArrayLength() > 0)
            {
                response.WriteTo(writer);
                return;
            }
            writer.WriteStartObject();
            foreach (var p in response.EnumerateObject())
                if (!p.NameEquals("output")) p.WriteTo(writer);
            writer.WriteStartArray("output");
            foreach (var it in items.Values) it.WriteTo(writer);
            writer.WriteEndArray();
            writer.WriteEndObject();
            return;
        }
        throw new InvalidDataException();
    }
}
