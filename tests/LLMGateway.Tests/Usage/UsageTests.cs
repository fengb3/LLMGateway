using System.Text;
using System.Text.Json;
using LLMGateway.Usage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace LLMGateway.Tests.Usage;

public sealed class UsageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private UsageStore Create() => new(Path.Combine(_root, "gateway.db"), NullLogger<UsageStore>.Instance);
    private static readonly Bucket Key = new("2026-01-01", 7, "gpt-test");
    private const string Completed = """
        {"type":"response.completed","response":{"model":"gpt-test","usage":{"input_tokens":20,"output_tokens":7,"input_tokens_details":{"cached_tokens":12},"output_tokens_details":{"reasoning_tokens":2}}}}
        """;

    public void Dispose() => Directory.Delete(_root, true);

    private static List<Dictionary<string, object?>> Rows(UsageStore store) =>
        store.Query(new(2026, 1, 1), new(2026, 1, 1), null, null, "device", 10, 0);

    [Fact]
    public async Task ConcurrentThresholdShutdownAndRestart()
    {
        using (var store = Create())
        {
            await store.StartAsync(default);
            Assert.Empty(Rows(store));
            using var other = Create();
            await Assert.ThrowsAsync<IOException>(() => other.StartAsync(default));
            Parallel.For(0, 2048, i => store.Record(Key, (Outcome)(i % 4), 5, new(20, 7, 12, 2), false));
            await store.StopAsync(default);
            var health = JsonSerializer.SerializeToElement(store.Health);
            Assert.InRange(health.GetProperty("batches").GetInt32(), 1, 16);
            Assert.Equal(0, health.GetProperty("pending").GetInt32());
            Assert.Equal(0, health.GetProperty("dropped").GetInt32());
            Assert.Equal(0, health.GetProperty("writeErrors").GetInt32());
        }
        using var reopened = Create();
        await reopened.StartAsync(default);
        reopened.Record(Key, Outcome.Failed, 12, null, true);
        await reopened.StopAsync(default);
        var row = Assert.Single(Rows(reopened));
        Assert.Equal(2049L, row["requests"]);
        Assert.Equal(513L, row["failed"]);
        Assert.Equal(512L, row["success"]);
        Assert.Equal(512L, row["cancelled"]);
        Assert.Equal(512L, row["incomplete"]);
        Assert.Equal(10252L, row["durationMs"]);
        Assert.Equal(40960L, row["inputTokens"]);
        Assert.Equal(14336L, row["outputTokens"]);
        Assert.Equal(24576L, row["cachedTokens"]);
        Assert.Equal(4096L, row["reasoningTokens"]);
        Assert.Equal(1L, row["unknown"]);
    }

    [Fact]
    public async Task BoundedBurstIsOneBatch()
    {
        using var store = Create();
        Parallel.For(0, 4100, _ => store.Record(Key, Outcome.Success, 1, null, false));
        Assert.Empty(Directory.GetFiles(_root));
        await store.StartAsync(default);
        await store.StopAsync(default);
        var health = JsonSerializer.SerializeToElement(store.Health);
        Assert.Equal(1, health.GetProperty("batches").GetInt32());
        Assert.Equal(4, health.GetProperty("dropped").GetInt32());
        Assert.Equal(4096L, Assert.Single(Rows(store))["requests"]);
    }

    [Fact]
    public async Task NonInferenceRoutesBypassEvenWithDeviceId()
    {
        using var store = Create();
        foreach (var path in new[] { "/device/usage", "/codex/models", "/v1/models", "/admin/usage",
                     "/admin/apikeys", "/health", "/codex/responses/other", "/codex/responses" })
        {
            var ctx = new DefaultHttpContext();
            ctx.Items["LLMGateway.ApiKeyId"] = 7;
            ctx.Request.Path = path;
            ctx.Request.Method = path == "/codex/responses" ? "GET" : "POST";
            var body = ctx.Response.Body;
            await new UsageMiddleware(context =>
            {
                Assert.Same(body, context.Response.Body);
                return Task.CompletedTask;
            }).InvokeAsync(ctx, store);
        }
        Assert.Equal(0, JsonSerializer.SerializeToElement(store.Health).GetProperty("pending").GetInt32());
    }

    [Fact]
    public async Task CancellationPropagatesAndRestoresBody()
    {
        using var store = Create();
        await store.StartAsync(default);
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/v1/messages";
        ctx.Items["LLMGateway.ApiKeyId"] = 7;
        var body = ctx.Response.Body;
        var middleware = new UsageMiddleware(_ => throw new OperationCanceledException());
        await Assert.ThrowsAsync<OperationCanceledException>(() => middleware.InvokeAsync(ctx, store));
        Assert.Same(body, ctx.Response.Body);
        await store.StopAsync(default);
        var row = Assert.Single(store.Query(DateOnly.MinValue, DateOnly.MaxValue, 7, "unknown", "device", 1, 0));
        Assert.Equal(1L, row["cancelled"]);
        Assert.Equal(1L, row["unknown"]);
    }

    [Fact]
    public async Task DuplicateBatchDoesNotAddTwice()
    {
        using var store = Create();
        await store.StartAsync(default);
        var batch = new Dictionary<Bucket, long[]> { [Key] = [1, 1, 0, 0, 0, 20, 1, 0, 0, 0, 0, 1, 1, 0] };
        store.Persist(batch, "same");
        store.Persist(batch, "same");
        await store.StopAsync(default);
        var row = Assert.Single(Rows(store));
        Assert.Equal(1L, row["requests"]);
        Assert.Null(row["inputTokens"]);
    }

    [Fact]
    public async Task LockedDatabaseRetriesThenReportsLoss()
    {
        using var store = Create();
        await store.StartAsync(default);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_root, "usage.sqlite"), Pooling = false
        }.ToString());
        db.Open();
        using var tx = db.BeginTransaction();
        store.Record(Key, Outcome.Failed, 5, null, false);
        await store.StopAsync(default);
        var health = JsonSerializer.SerializeToElement(store.Health);
        Assert.Equal(3, health.GetProperty("writeErrors").GetInt32());
        Assert.Equal(1, health.GetProperty("dropped").GetInt32());
        Assert.Empty(Rows(store));
    }

    [Fact]
    public async Task FragmentedStreamIsPassedThroughAndRecordedOnce()
    {
        using var store = Create();
        await store.StartAsync(default);
        var payload = Encoding.UTF8.GetBytes(
            "data: " + new string('a', UsageObserver.MaxBytes) + "\r\n\r\n" +
            "data: {bad}\n\ndata: {\"delta\":\"不应落盘-private-marker\"}\n\n" +
            "event: response.completed\r\ndata: " + Completed.Replace(",\"response\"", ",\r\ndata: \"response\"") +
            "\r\n\r\ndata: " + Completed + "\n\ndata: {\"type\":\"response.failed\"}\n\n");
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/codex/responses";
        ctx.Items["LLMGateway.ApiKeyId"] = 7;
        using var output = new MemoryStream();
        ctx.Response.Body = output;
        var middleware = new UsageMiddleware(async context =>
        {
            context.Response.ContentType = "text/event-stream; charset=utf-8";
            await context.Response.BodyWriter.WriteAsync(payload.AsMemory(0, UsageObserver.MaxBytes));
            for (int i = UsageObserver.MaxBytes; i < payload.Length; i++)
                await context.Response.Body.WriteAsync(payload.AsMemory(i, 1));
            await context.Response.Body.FlushAsync();
            Assert.Equal(payload, output.ToArray());
        });
        await middleware.InvokeAsync(ctx, store);
        Assert.Same(output, ctx.Response.Body);
        await store.StopAsync(default);
        var row = Assert.Single(store.Query(DateOnly.MinValue, DateOnly.MaxValue, 7, "gpt-test", "model", 1, 0));
        Assert.Equal(1L, row["success"]);
        Assert.Equal(1L, row["partial"]);
        Assert.Equal(20L, row["inputTokens"]);
        Assert.Equal(7L, row["outputTokens"]);
        Assert.Equal(12L, row["cachedTokens"]);
        Assert.Equal(2L, row["reasoningTokens"]);
        store.Dispose(); // Close the WAL before inspecting the checkpointed file.
        Assert.DoesNotContain("private-marker", Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(_root, "usage.sqlite"))));
    }

    [Theory]
    [InlineData("response.failed", "Failed")]
    [InlineData("response.incomplete", "Incomplete")]
    [InlineData("response.cancelled", "Cancelled")]
    [InlineData("response.created", "Incomplete")]
    public void TerminalEvents(string type, string expected)
    {
        var observer = new UsageObserver();
        observer.Feed(Encoding.UTF8.GetBytes($"data: {{\"type\":\"{type}\"}}"), true);
        Assert.Equal(expected, observer.Finish(200, false, false).ToString());
        Assert.Null(observer.Usage);
    }

    [Fact]
    public void NonStreamAndCompatibility()
    {
        var observer = new UsageObserver();
        observer.Feed(Encoding.UTF8.GetBytes(Completed), false);
        Assert.Equal(Outcome.Success, observer.Finish(200, false, false));
        Assert.Equal(new Tokens(20, 7, 12, 2), observer.Usage);
        observer = new();
        observer.Feed("""{"model":"private marker","usage":{"prompt_tokens":5,"completion_tokens":4,"prompt_tokens_details":{"cached_tokens":6}}}"""u8, false);
        Assert.Equal(Outcome.Failed, observer.Finish(502, false, false));
        Assert.Equal("unknown", observer.Model);
        Assert.Equal(new Tokens(5, 4, null, null), observer.Usage);
        observer = new();
        observer.Feed("""
            data: {"type":"message_start","message":{"model":"claude-test","usage":{"input_tokens":3,"cache_read_input_tokens":4,"cache_creation_input_tokens":2,"output_tokens":1}}}

            data: {"type":"message_delta","usage":{"output_tokens":8}}

            data: {"type":"message_stop"}
            """u8, true);
        Assert.Equal(Outcome.Success, observer.Finish(200, false, false));
        Assert.Equal(new Tokens(9, 8, 4, null), observer.Usage);
        observer = new();
        observer.Feed(new byte[UsageObserver.MaxBytes + 1], false);
        Assert.Equal(Outcome.Cancelled, observer.Finish(200, true, true));
        Assert.True(observer.Partial);
        Assert.Null(observer.Usage);
    }

    [Fact]
    public async Task AdminQueryAndDeviceScope()
    {
        using var store = Create();
        await store.StartAsync(default);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = _root });
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(store);
        await using var app = builder.Build();
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Headers.ContainsKey("X-Test")) ctx.Items["LLMGateway.ApiKeyId"] = 8;
            await next();
        });
        app.UseMiddleware<UsageMiddleware>();
        app.MapUsage();
        app.MapPost("/codex/responses", () => Results.Text(Completed, "application/json"));
        await app.StartAsync();
        using var client = app.GetTestClient();
        Assert.Contains("\"rows\":[]", await client.GetStringAsync("/admin/usage"));
        foreach (var invalid in new[] { "limit=501", "offset=-1", "from=bad", "deviceId=0", "model=%27", "groupBy=bad", "from=2025-01-01&to=2026-01-02" })
            Assert.Equal(400, (int)(await client.GetAsync("/admin/usage?" + invalid)).StatusCode);
        (await client.PostAsync("/codex/responses", null)).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Add("X-Test", "synthetic");
        (await client.PostAsync("/codex/responses", null)).EnsureSuccessStatusCode();
        store.Record(Key, Outcome.Success, 1, null, false);
        store.Record(Key with { Device = 9 }, Outcome.Success, 1, null, false);
        await store.StopAsync(default);
        using var json = JsonDocument.Parse(await client.GetStringAsync("/admin/usage?deviceId=8&groupBy=device,model&model=gpt-test"));
        var row = Assert.Single(json.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal(1, row.GetProperty("requests").GetInt32());
        Assert.Equal(20, row.GetProperty("inputTokens").GetInt32());
        Assert.Contains("\"deviceId\":9", await client.GetStringAsync("/admin/usage?to=2026-01-01&limit=1&offset=1"));
        Assert.Contains("\"rows\":[]", await client.GetStringAsync("/admin/usage?to=2026-01-01&deviceId=8"));
        await app.StopAsync();
    }
}
