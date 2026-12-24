using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ManInBlack.Sample;
using Microsoft.Extensions.AI;

static void Check(bool valid)
{
    if (!valid)
        throw new Exception("Mock assertion failed.");
}

static async Task Reject<T>(Func<Task> action) where T : Exception
{
    try { await action(); }
    catch (T) { return; }
    throw new Exception("Expected rejection.");
}

static Dictionary<string, string> Decode(string query) => query.TrimStart('?').Split('&')
    .Select(pair => pair.Split('=', 2)).ToDictionary(p => p[0], p => WebUtility.UrlDecode(p[1]));

var host = Guid.NewGuid();
var attempt = new SignIn(host, 23456);
var query = Decode(attempt.BrowserUri().Query);
Check(query["agent_name_hint"] == "ManInBlack" && query["ext_agent_host_id"] == $"urn:uuid:{host:D}");
var registration = Guid.NewGuid().ToString();
using var exchange = attempt.Exchange(query["state"], null, Guid.NewGuid().ToString(), registration);
var form = Decode(await exchange.Content!.ReadAsStringAsync());
Check(form["client_id"] == registration && form["redirect_uri"] == query["redirect_uri"]);
Check(Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"])))
    .TrimEnd('=').Replace('+', '-').Replace('/', '_') == query["code_challenge"]);
await Reject<InvalidOperationException>(() => Task.FromResult(attempt.Exchange(query["state"], null, "x", registration)));
foreach (var failure in new[] { "state", "denied", "changed" })
{
    var again = new SignIn(host, 23457, registration);
    var q = Decode(again.BrowserUri().Query);
    Check(!q.ContainsKey("agent_name_hint") && q["state"] != query["state"]);
    await Reject<InvalidOperationException>(() => Task.FromResult(again.Exchange(
        failure == "state" ? null : q["state"], failure == "denied" ? "access_denied" : null,
        "x", failure == "changed" ? "other" : null)));
}

const string model = "gpt-6.1-sol";
const string delta = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"ok\"}\n\n";
const string complete = """
    {"type":"response.completed","response":{"output":[{"type":"function_call","namespace":"local","name":"utc_now","arguments":"{}","call_id":"sample"}],"usage":{"input_tokens":8,"output_tokens":5,"input_tokens_details":{"cached_tokens":3},"output_tokens_details":{"reasoning_tokens":2}}}}
    """;
var owner = new MockOwner();
var key = Guid.NewGuid().ToString("N");
var reports = new List<string>();
var attempts = 0;
var meter = new DeviceMeter(new("https://meter.invalid/device/usage"), key, new Mock(async (r, ct) =>
{
    Check(r.Method == HttpMethod.Post && r.RequestUri!.AbsoluteUri == "https://meter.invalid/device/usage");
    Check(r.Headers.Count() == 1 && r.Headers.GetValues("X-Gateway-Key").Single() == key);
    Check(r.Content!.Headers.ContentType!.MediaType == "application/json");
    var body = await r.Content.ReadAsStringAsync(ct);
    Check(Encoding.UTF8.GetByteCount(body) <= 4096);
    reports.Add(body);
    return new(reports.Count switch { 1 => HttpStatusCode.ServiceUnavailable, 2 => HttpStatusCode.Accepted,
        3 => HttpStatusCode.BadRequest, 4 => HttpStatusCode.TooManyRequests, _ => HttpStatusCode.Accepted });
}));

var mode = "success";
using var cancel = new CancellationTokenSource();
HttpMessageHandler MockApi() => new Mock(async (r, ct) =>
{
    attempts++;
    Check(r.RequestUri!.AbsoluteUri == "https://api.openai.com/v1/responses" && r.Method == HttpMethod.Post);
    Check(r.Headers.Authorization?.Parameter == owner.Secret && !r.Headers.Contains("X-Gateway-Key"));
    var body = JsonSerializer.Deserialize<JsonElement>(await r.Content!.ReadAsStringAsync(ct));
    Check(!body.GetProperty("store").GetBoolean() && body.GetProperty("stream").GetBoolean());
    var input = body.GetProperty("input");
    Check(input[0].GetProperty("content")[1].GetProperty("type").GetString() == "input_image");
    Check(body.GetProperty("tools")[0].GetProperty("type").GetString() == "namespace");
    if (mode == "follow")
        Check(input[2].GetProperty("type").GetString() == "function_call_output");
    if (mode == "cancel")
    {
        cancel.Cancel();
        ct.ThrowIfCancellationRequested();
    }
    if (mode == "429")
        return new(HttpStatusCode.TooManyRequests) { Content = new StringContent("{}") };
    var sse = delta + (mode switch
    {
        "broken" => "data: [DONE]\n\n",
        "bad" => "data: {\n\n",
        "failure" => "data: {\"type\":\"response.failed\",\"response\":{\"usage\":{\"input_tokens\":1}}}\n\n",
        "limit" => "data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"subscription_sharing_usage_limit_exceeded\"}}}\n\n",
        "partial" => "event: response.incomplete\ndata: {}\n\n",
        _ => "data: " + complete + "\n\n"
    });
    return new(HttpStatusCode.OK) { Content = new StringContent(sse, Encoding.UTF8, "text/event-stream") };
});

using var client = new PlanClient(owner, meter, MockApi());
var turn = new Turn(model, "fixture", [1, 2], true);
Task<Result> Run() => client.RunAsync(turn, _ => { }, default);
foreach (var denied in new[] { "scope", "expiry", "model", "caller" })
{
    owner.Mode = denied;
    await Reject<UnauthorizedAccessException>(Run);
}
Check(attempts == 0);
owner.Mode = "";
var text = "";
var result = await client.RunAsync(turn, x => text += x, default);
Check(text == "ok" && result.Status == "completed" && result.Usage == new Usage(8, 5, 3, 2));
mode = "follow";
Check((await client.RunAsync(turn.WithClockResult(result, DateTimeOffset.UnixEpoch), _ => { }, default)).Status == "completed");
mode = "cancel";
await Reject<OperationCanceledException>(() => client.RunAsync(turn, _ => { }, cancel.Token));
foreach (var test in new[] { "broken", "partial", "bad", "failure", "limit" })
{
    mode = test;
    Check((await Run()).Status == (test is "broken" or "partial" ? "incomplete" : "failed"));
}
await Reject<InvalidOperationException>(Run);
mode = "429";
using var other = new PlanClient(owner, meter, MockApi());
Check((await other.RunAsync(turn, _ => { }, default)).Paused);
await Reject<InvalidOperationException>(() => other.RunAsync(turn, _ => { }, default));
meter.Record("private-model", "completed", default, default);
await meter.DisposeAsync();
Check(attempts == 9 && reports.Count == 11 && reports[0] == reports[1] && reports[3] == reports[4] && meter.Dropped == 2);
var events = reports.Distinct().Select(s => JsonSerializer.Deserialize<JsonElement>(s)).ToArray();
Check(events.Length == 9 && events.Select(e => e.GetProperty("eventId").GetGuid()).Distinct().Count() == 9);
foreach (var e in events)
{
    Check(e.EnumerateObject().Count() == 8 && e.GetProperty("model").GetString() == model &&
        Guid.ParseExact(e.GetProperty("eventId").GetString()!, "D").Version == 4 && e.GetProperty("durationMs").GetInt32() >= 0);
    foreach (var name in new[] { "inputTokens", "outputTokens", "cachedInputTokens", "reasoningTokens" })
        Check(e.GetProperty(name).ValueKind is JsonValueKind.Null or JsonValueKind.Number);
}
Check(events.Select(e => e.GetProperty("status").GetString()).SequenceEqual(
    ["completed", "completed", "cancelled", "incomplete", "incomplete", "failed", "failed", "failed", "failed"]));
Check(events[2].GetProperty("inputTokens").ValueKind == JsonValueKind.Null && events[6].GetProperty("inputTokens").GetInt32() == 1);
Check(events[0].GetProperty("inputTokens").GetInt32() == 8 && events[0].GetProperty("outputTokens").GetInt32() == 5 &&
    events[0].GetProperty("cachedInputTokens").GetInt32() == 3 && events[0].GetProperty("reasoningTokens").GetInt32() == 2);

using IChatClient adapter = new PlanChatClient(owner, model, null, new Mock(async (r, ct) =>
{
    attempts++;
    Check(r.Headers.Authorization?.Parameter == owner.Secret && r.RequestUri!.Host == "api.openai.com");
    var content = JsonSerializer.Deserialize<JsonElement>(await r.Content!.ReadAsStringAsync(ct))
        .GetProperty("input")[0].GetProperty("content");
    Check(content[0].GetProperty("text").GetString() == "fixture");
    if (mode == "image")
        Check(content[1].GetProperty("image_url").GetString() == "data:image/png;base64,AQI=");
    var end = mode == "partial" ? "" :
        """data: {"type":"response.completed","response":{"usage":{"input_tokens":8,"output_tokens":5,"input_tokens_details":{"cached_tokens":3},"output_tokens_details":{"reasoning_tokens":2}}}}""";
    var body = string.Concat(Enumerable.Repeat(delta, mode == "break" ? 64 : 2)) + end + "\n\n";
    return new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") };
}));
ChatMessage prompt = new(ChatRole.User, "fixture");
await Reject<NotSupportedException>(() => adapter.GetResponseAsync([prompt], new() { Temperature = 1 }));
await Reject<NotSupportedException>(() => adapter.GetResponseAsync([prompt], new() { Tools = [] }));
await Reject<NotSupportedException>(() => adapter.GetResponseAsync([prompt], new() { ModelId = "other" }));
await Reject<NotSupportedException>(() => adapter.GetResponseAsync([new ChatMessage(ChatRole.User,
    [new TextContent("fixture"), new DataContent(new byte[] { 1 }, "image/jpeg")])]));
await Reject<NotSupportedException>(() => adapter.GetResponseAsync([prompt, prompt]));
await Reject<NotSupportedException>(() => adapter.GetResponseAsync([new(ChatRole.System, "fixture")]));
owner.Mode = "caller";
await Reject<UnauthorizedAccessException>(() => adapter.GetResponseAsync([prompt]));
owner.Mode = "";
Check(attempts == 9);
mode = "image";
ChatMessage picture = new(ChatRole.User, [new TextContent("fixture"), new DataContent(new byte[] { 1, 2 }, "image/png")]);
var updates = new List<ChatResponseUpdate>();
await foreach (var update in adapter.GetStreamingResponseAsync([picture], new() { ModelId = model }))
    updates.Add(update);
Check(updates.Count == 3 && updates[0].Text == "ok" && updates[1].Text == "ok" &&
    updates[2].Contents.Single() is UsageContent { Details: { InputTokenCount: 8, OutputTokenCount: 5,
        TotalTokenCount: 13, CachedInputTokenCount: 3, ReasoningTokenCount: 2 } });
mode = "break";
using (var interrupt = new CancellationTokenSource())
{
    await using var iterator = adapter.GetStreamingResponseAsync([prompt], cancellationToken: interrupt.Token).GetAsyncEnumerator();
    Check(await iterator.MoveNextAsync());
    interrupt.Cancel();
    await Reject<OperationCanceledException>(() => iterator.MoveNextAsync().AsTask());
}
await foreach (var update in adapter.GetStreamingResponseAsync([prompt]))
    break;
mode = "success";
var aggregate = await adapter.GetResponseAsync([prompt]);
Check(aggregate.Text == "okok" && aggregate.Usage?.TotalTokenCount == 13);
mode = "partial";
await Reject<InvalidOperationException>(() => adapter.GetResponseAsync([prompt]));

var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var stopped = false;
var stalled = new DeviceMeter(new("https://meter.invalid/device/usage"), key, new Mock(async (_, ct) =>
{
    started.TrySetResult();
    try { await Task.Delay(Timeout.Infinite, ct); }
    finally { stopped = ct.IsCancellationRequested; }
    throw new InvalidOperationException();
}));
stalled.Record(model, "failed", default, default);
await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
for (var i = 0; i < 65; i++)
    stalled.Record(model, "failed", default, default);
Check(stalled.Dropped == 1);
await stalled.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
Check(stopped && stalled.Dropped == 66);
Console.WriteLine("PASS: mock authorization, Responses, IChatClient, tools, cancellation, limits, device reporting and shutdown.");
if (args is ["--gateway", var dll])
    await GatewayTest.RunAsync(dll);
else if (args.Length > 0)
    throw new ArgumentException("Unexpected arguments.");

sealed class Mock(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => handle(request, ct);
}

sealed class MockOwner : IOwnerSession
{
    internal string Secret { get; } = Guid.NewGuid().ToString("N");
    internal string Mode { get; set; } = "";
    public Task<Grant> AuthorizeAsync(Turn action, CancellationToken ct)
    {
        if (Mode == "caller")
            throw new UnauthorizedAccessException();
        return Task.FromResult(new Grant(Secret, DateTimeOffset.UtcNow.AddMinutes(Mode == "expiry" ? -1 : 1),
            Mode == "scope" ? "openid" : "openid chatgpt.tokens.use.direct", Mode == "model" ? [] : [action.Model]));
    }
}
