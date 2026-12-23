using System.Diagnostics;
using System.Net.ServerSentEvents;
using System.Net.Http.Json;
using System.Text.Json;

namespace ManInBlack.Sample;

public sealed class Turn(string model, string text, byte[]? png = null, bool clock = false)
{
    public string Model => model;
    public bool Clock => clock;
    public string Text => text;
    private readonly byte[]? image = png?.ToArray();
    public ReadOnlyMemory<byte> Image => image;
    private readonly List<object> input = [];
    public IReadOnlyList<object> History => input.AsReadOnly();

    internal Turn WithClockResult(Result result, DateTimeOffset approvedTime)
    {
        if (!clock || result.Status != "completed" || result.Output.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException();
        var call = result.Output.EnumerateArray().Single(i => i.GetProperty("type").GetString() == "function_call");
        if (call.GetProperty("namespace").GetString() != "local" || call.GetProperty("name").GetString() != "utc_now" ||
            JsonSerializer.Deserialize<JsonElement>(call.GetProperty("arguments").GetString()!) is not
                { ValueKind: JsonValueKind.Object } args || args.EnumerateObject().Any() ||
            string.IsNullOrEmpty(call.GetProperty("call_id").GetString()))
            throw new InvalidOperationException();

        var next = new Turn(model, text, image, clock);
        next.input.AddRange(input);
        foreach (var item in result.Output.EnumerateArray())
            next.input.Add(item);
        next.input.Add(new { type = "function_call_output", call_id = call.GetProperty("call_id"), output = approvedTime.UtcDateTime.ToString("O") });
        return next;
    }

    internal HttpContent Body()
    {
        var content = new List<object> { new { type = "input_text", text } };
        if (image != null)
            content.Add(new { type = "input_image", image_url = "data:image/png;base64," + Convert.ToBase64String(image) });
        var items = new List<object> { new { role = "user", content } };
        items.AddRange(input);
        var tools = new List<object>();
        if (clock)
            tools.Add(new
            {
                type = "namespace", name = "local", description = "Local utilities",
                tools = new[] { new
                {
                    type = "function", name = "utc_now", description = "Read the UTC clock",
                    parameters = new { type = "object", properties = new { }, required = Array.Empty<string>(), additionalProperties = false },
                    strict = true
                } }
            });
        return JsonContent.Create(new { model, input = items, tools, store = false, stream = true });
    }
}

internal sealed class Result(string status, Usage usage = default, JsonElement output = default, bool paused = false)
{
    internal string Status => status;
    internal Usage Usage => usage;
    internal JsonElement Output => output;
    internal bool Paused => paused;
}

internal sealed class PlanClient(IOwnerSession owner, DeviceMeter? meter = null, HttpMessageHandler? mock = null) : IDisposable
{
    private readonly HttpClient http = Transport.Create(mock);
    private readonly SemaphoreSlim gate = new(1);
    private bool paused;

    internal Task<Result> RunAsync(Turn action, Action<string> onText, CancellationToken ct) =>
        StreamAsync(action, text => { onText(text); return ValueTask.CompletedTask; }, ct);

    internal async Task<Result> StreamAsync(Turn action, Func<string, ValueTask> onText, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (paused)
                throw new InvalidOperationException("Plan paused.");
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
            var grant = await owner.AuthorizeAsync(action, ct);
            grant.Apply(request, action.Model);
            request.Content = action.Body();
            ct.ThrowIfCancellationRequested();
            var start = Stopwatch.GetTimestamp();
            var result = new Result("failed");
            try
            {
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
                if ((int)response.StatusCode is 401 or 403 or 429)
                    paused = true;
                using var stream = await response.Content.ReadAsStreamAsync(ct);
                if (!response.IsSuccessStatusCode)
                {
                    var error = await JsonSerializer.DeserializeAsync<JsonElement>(stream, cancellationToken: ct);
                    paused |= ShouldPause(error);
                    result = new("failed", paused: paused);
                }
                else if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
                {
                    result = await ReadAsync(stream, onText, ct);
                    paused |= result.Paused;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                result = new("cancelled");
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or JsonException)
            {
                result = new("failed", paused: paused);
            }
            finally
            {
                meter?.Record(action.Model, result.Status, Stopwatch.GetElapsedTime(start), result.Usage);
            }
            return result;
        }
        finally { gate.Release(); }
    }

    private static JsonElement Field(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var v) ? v : default;

    private static string? Text(JsonElement e, string key) =>
        Field(e, key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;

    private static int? Count(JsonElement e, string key) =>
        Field(e, key) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var n) && n >= 0 ? n : null;

    private static bool ShouldPause(JsonElement e) =>
        (Text(Field(e, "error"), "code") ?? Text(e, "code")) is
            "subscription_sharing_usage_limit_exceeded" or "subscription_sharing_user_not_eligible"
            or "subscription_sharing_invalid_user" or "chatpass_v2_scope_not_authorized"
            or "chatpass_v2_invalid_authorization_context"
            or "subscription_sharing_usage_unavailable";

    private static async Task<Result> ReadAsync(Stream stream, Func<string, ValueTask> onText, CancellationToken ct)
    {
        await foreach (var message in SseParser.Create(stream).EnumerateAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            if (message.Data == "[DONE]")
                break;
            using var doc = JsonDocument.Parse(message.Data);
            var e = doc.RootElement;
            var type = Text(e, "type") ?? message.EventType;
            var response = Field(e, "response");
            var u = Field(response, "usage");
            var usage = new Usage(Count(u, "input_tokens"), Count(u, "output_tokens"),
                Count(Field(u, "input_tokens_details"), "cached_tokens"),
                Count(Field(u, "output_tokens_details"), "reasoning_tokens"));
            switch (type)
            {
                case "response.output_text.delta":
                    if (Text(e, "delta") is { } delta)
                        await onText(delta);
                    break;
                case "response.completed":
                    if (response.ValueKind != JsonValueKind.Object || Text(response, "status") is not (null or "completed"))
                        return new("failed", usage, paused: ShouldPause(response));
                    return new("completed", usage, Field(response, "output") is { ValueKind: JsonValueKind.Array } items
                        ? items.Clone() : default);
                case "response.cancelled":
                    return new("cancelled", usage);
                case "response.incomplete":
                    return new("incomplete", usage);
                case "error":
                case "response.error":
                case "response.failed":
                    return new("failed", usage, paused: ShouldPause(response) || ShouldPause(e));
            }
        }
        return new("incomplete");
    }

    public void Dispose()
    {
        http.Dispose();
        gate.Dispose();
    }
}
