using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LLMGateway.Configuration;
using LLMGateway.Data;
using LLMGateway.Data.Repositories;
using LLMGateway.Endpoints;
using LLMGateway.Middleware;
using LLMGateway.Services;
using LLMGateway.Usage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace LLMGateway.Tests.Integration;

public sealed class DeviceRelayUsageTests : IAsyncLifetime
{
    private const string Writer = "synthetic-writer";
    private const string Reader = "synthetic-reader";
    private const string Login = "synthetic-subscription";
    private const string Responses = "/codex/responses";
    private const string Keys = "/admin/apikeys";
    private const string Usage = "/admin/usage?groupBy=device,model";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("relay-usage-");
    private readonly Upstream _upstream = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateEmptyBuilder(new() { ContentRootPath = _root.FullName });
        builder.WebHost.UseTestServer();
        var services = builder.Services;
        services.AddRouting();
        services.ConfigureHttpJsonOptions(o =>
            o.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default));
        services.Configure<GatewayOptions>(o =>
        {
            o.MaxConcurrentRequestsPerDevice = 1;
            o.AdminApiKeys = [new() { Key = Writer }, new() { Key = Reader, ReadOnly = true }];
        });
        var path = Path.Combine(_root.FullName, "gateway.db");
        services.AddDbContext<AppDbContext>(o => o.UseSqlite($"Data Source={path};Pooling=False"));
        services.AddScoped<IApiKeyRepository, SqliteApiKeyRepository>();
        services.AddScoped<IProviderRepository, SqliteProviderRepository>();
        services.AddScoped<ProviderRouter>();
        services.AddScoped<IProviderRouter, RestrictedProviderRouter>();
        services.AddScoped<ProxyService>();
        services.AddSingleton(sp => new UsageStore(path, sp.GetRequiredService<ILogger<UsageStore>>()));
        services.AddHostedService(sp => sp.GetRequiredService<UsageStore>());
        services.AddCodexRelay();
        // Replace transport for every named client. Even an accidental provider fallback cannot use the network.
        services.PostConfigureAll<HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _upstream));

        _app = builder.Build();
        await using (var scope = _app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        _app.UseMiddleware<ApiKeyMiddleware>();
        _app.UseMiddleware<UsageMiddleware>();
        _app.MapAdminApiKeyEndpoints();
        _app.MapCodexEndpoints(serverLogin: true);
        _app.MapUsage();
        _app.MapChatCompletionEndpoints();
        _app.MapGet("/health", () => Results.Ok());
        await _app.StartAsync();
        _client = _app.GetTestClient();
        _client.Timeout = TimeSpan.FromSeconds(30);
    }

    public async Task DisposeAsync()
    {
        _upstream.Release.TrySetResult();
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _root.Delete(true);
    }

    private async Task<string> Send(HttpMethod method, string path, HttpStatusCode expected,
        string? bearer = null, string? device = null, string? json = null, string? legacy = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (bearer != null) request.Headers.Authorization = new("Bearer", bearer);
        if (device != null) request.Headers.Add("X-Gateway-Key", device);
        if (legacy != null) request.Headers.Add("X-Api-Key", legacy);
        if (json != null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _client.SendAsync(request);
        Assert.Equal(expected, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<(int Id, string Key)> Create(string name)
    {
        var body = await Send(HttpMethod.Post, Keys, HttpStatusCode.Created, Writer,
            json: JsonSerializer.Serialize(new { name }));
        using var doc = JsonDocument.Parse(body);
        return (doc.RootElement.GetProperty("id").GetInt32(), doc.RootElement.GetProperty("key").GetString()!);
    }

    private Task<string> Infer(string key, string model, HttpStatusCode expected = HttpStatusCode.OK) =>
        Send(HttpMethod.Post, Responses, expected, Login, key, JsonSerializer.Serialize(new { model }));

    private async Task<JsonElement[]> ReadFinalUsage()
    {
        // Drain the real hosted writer before the final read. No inference is issued after this point.
        await _app.Services.GetRequiredService<UsageStore>().StopAsync(default);
        using var doc = JsonDocument.Parse(await Send(HttpMethod.Get, Usage, HttpStatusCode.OK, Reader));
        var health = doc.RootElement.GetProperty("health");
        foreach (var field in new[] { "pending", "dropped", "writeErrors" })
            Assert.Equal(0, health.GetProperty(field).GetInt32());
        return doc.RootElement.GetProperty("rows").EnumerateArray().Select(r => r.Clone()).ToArray();
    }

    private sealed class SessionStub : IAsyncDisposable
    {
        private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _job;
        public string Reply = JsonSerializer.Serialize(new { access = Login, account = "account-owner", expires = 4000000000 });
        public int Calls;
        public TaskCompletionSource<string> Rejected = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public SessionStub(IOptions<GatewayOptions> options)
        {
            var path = Path.Combine(Path.GetTempPath(), $"gw-{Guid.NewGuid():N}.sock");
            options.Value.CodexSessionSocket = path;
            _listener.Bind(new UnixDomainSocketEndPoint(path));
            _listener.Listen(8);
            _job = Run();
        }

        private async Task Run()
        {
            try
            {
                while (true)
                {
                    using var connection = await _listener.AcceptAsync(_stop.Token);
                    using var stream = new NetworkStream(connection);
                    using var reader = new StreamReader(stream);
                    var cmd = await reader.ReadLineAsync(_stop.Token);
                    if (cmd == "session")
                    {
                        Interlocked.Increment(ref Calls);
                        await stream.WriteAsync(Encoding.UTF8.GetBytes(Reply), _stop.Token);
                    }
                    else Rejected.TrySetResult(cmd ?? "");
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            await _job;
            _listener.Dispose();
            _stop.Dispose();
        }
    }

    [Fact]
    public async Task ServerSessionUsesOnlyDeviceKeysAndMetersResponsesPerDevice()
    {
        await using var session = new SessionStub(_app.Services.GetRequiredService<IOptions<GatewayOptions>>());
        _upstream.ServerLogin = true;
        var a = await Create("desktop");
        var b = await Create("laptop");
        const string simple = """{"model":"gpt-first","input":"hello"}""";
        foreach (var path in new[] { Responses, "/v1/responses" })
        {
            await Send(HttpMethod.Post, path, HttpStatusCode.Unauthorized, json: simple);
            await Send(HttpMethod.Post, path, HttpStatusCode.Unauthorized, Writer, json: simple);
            await Send(HttpMethod.Post, path, HttpStatusCode.Unauthorized, Login, a.Key, simple);
            await Send(HttpMethod.Post, path, HttpStatusCode.Unauthorized, a.Key, b.Key, simple);
            await Send(HttpMethod.Post, path, HttpStatusCode.Unauthorized, a.Key, json: simple, legacy: b.Key);
        }
        using (var spoof = new HttpRequestMessage(HttpMethod.Get, "/v1/models"))
        {
            spoof.Headers.Authorization = new("Bearer", a.Key);
            spoof.Headers.Add("ChatGPT-Account-ID", "untrusted");
            using var result = await _client.SendAsync(spoof);
            Assert.Equal(HttpStatusCode.Unauthorized, result.StatusCode);
        }
        await Send(HttpMethod.Post, "/v1/chat/completions", HttpStatusCode.Forbidden, a.Key, json: "{}");
        Assert.Equal(0, session.Calls);
        var models = await Send(HttpMethod.Get, "/v1/models", HttpStatusCode.OK, a.Key);
        Assert.Contains("gpt-first", models);
        Assert.DoesNotContain("gpt-hidden", models);
        var body = await Send(HttpMethod.Post, "/v1/responses", HttpStatusCode.OK, a.Key, json: simple);
        using (var doc = JsonDocument.Parse(body))
            Assert.Equal(11, doc.RootElement.GetProperty("usage").GetProperty("input_tokens").GetInt32());
        Assert.Equal(StreamBody(19, 7), await Send(HttpMethod.Post, "/v1/responses", HttpStatusCode.OK,
            device: b.Key, json: """{"model":"gpt-second","stream":true,"input":"hello"}"""));
        await Send(HttpMethod.Put, $"{Keys}/{a.Id}", HttpStatusCode.OK, Writer, json: """{"isActive":false}""");
        await Send(HttpMethod.Post, "/v1/responses", HttpStatusCode.Unauthorized, a.Key, json: simple);
        _upstream.CheckNormalized = false;
        await Send(HttpMethod.Post, Responses, HttpStatusCode.OK, b.Key, json: """{"model":"gpt-second"}""");
        Assert.Equal(4, session.Calls);
        Assert.Equal(4, _upstream.Calls);
        Assert.Collection(await ReadFinalUsage(), row => AssertUsage(row, a.Id, 1, 11, 3),
            row => AssertUsage(row, b.Id, 2, 38, 14));
    }

    [Fact]
    public async Task MissingExpiredInvalidAndRejectedSessionNeverReplayOrLeak()
    {
        var settings = _app.Services.GetRequiredService<IOptions<GatewayOptions>>();
        settings.Value.CodexSessionSocket = Path.Combine(_root.FullName, "missing");
        var a = await Create("desktop");
        const string path = "/v1/responses", simple = """{"model":"gpt-first","input":"hello"}""";
        await Send(HttpMethod.Post, path, HttpStatusCode.ServiceUnavailable, a.Key, json: simple);
        await using var session = new SessionStub(settings);
        var valid = session.Reply;
        foreach (var invalid in new[] { "{}", "not json", "", valid.Replace("4000000000", "1"),
            valid.Replace("account-owner", "bad header"), valid.Replace(Login, "sk-gw-wrong"), new string('a', 24576) })
        {
            session.Reply = invalid;
            var error = await Send(HttpMethod.Post, path, HttpStatusCode.ServiceUnavailable, a.Key, json: simple);
            Assert.DoesNotContain(Login, error);
            Assert.DoesNotContain(a.Key, error);
        }
        Assert.Equal(0, _upstream.Calls);
        session.Reply = valid;
        _upstream.ServerLogin = _upstream.Reject = true;
        var message = await Send(HttpMethod.Post, path, HttpStatusCode.ServiceUnavailable, a.Key, json: simple);
        Assert.Contains("server_login_unavailable", message);
        Assert.DoesNotContain(Login, message);
        Assert.Matches("^rejected [0-9a-f]{64}$", await session.Rejected.Task.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.Equal(1, _upstream.Calls);
    }

    [Fact]
    public async Task CompatibilityRejectsMalformedOrTruncatedStreamsAndPreservesOutputItems()
    {
        await using var session = new SessionStub(_app.Services.GetRequiredService<IOptions<GatewayOptions>>());
        var a = await Create("cli");
        const string path = "/v1/responses", simple = """{"model":"gpt-first","input":"hello"}""";
        foreach (var invalid in new[] { "[]", "{", "{}", """{"input":"ok","model":"gpt-first","store":true}""",
            """{"input":"a","model":"gpt-first","model":"b"}""" })
            await Send(HttpMethod.Post, path, HttpStatusCode.BadRequest, a.Key, json: invalid);
        Assert.Equal(0, _upstream.Calls);
        _upstream.ServerLogin = true;
        _upstream.CustomBody = "data: {\"type\":\"response.output_item.done\",\"item\":{\"type\":\"message\",\"id\":\"msg_1\"}}\n\n";
        await Send(HttpMethod.Post, path, HttpStatusCode.BadGateway, a.Key, json: simple);
        _upstream.CustomBody += StreamBody(11, 3);
        var body = await Send(HttpMethod.Post, path, HttpStatusCode.OK, a.Key, json: simple);
        Assert.Contains("msg_1", body);
    }

    [Fact]
    public async Task SharedLoginKeepsDeviceTotalsSeparateAfterRevocation()
    {
        var a = await Create("first");
        var b = await Create("second");
        Assert.NotEqual(a.Id, b.Id);
        Assert.NotEqual(a.Key, b.Key);
        await Send(HttpMethod.Get, "/health", HttpStatusCode.OK);
        await Send(HttpMethod.Get, "/codex/models", HttpStatusCode.OK, Login, a.Key);
        await Send(HttpMethod.Post, "/v1/chat/completions", HttpStatusCode.Forbidden, a.Key, json: "{}");

        var list = await Send(HttpMethod.Get, Keys, HttpStatusCode.OK, Reader);
        Assert.DoesNotContain(a.Key, list);
        Assert.DoesNotContain(b.Key, list);
        await Send(HttpMethod.Get, Usage, HttpStatusCode.Unauthorized, a.Key);
        await Send(HttpMethod.Get, Keys, HttpStatusCode.Unauthorized, Login, a.Key);
        await Send(HttpMethod.Post, Keys, HttpStatusCode.Forbidden, Reader, json: """{"name":"third"}""");
        await Send(HttpMethod.Delete, $"{Keys}/{b.Id}", HttpStatusCode.Forbidden, Reader);

        Assert.Equal(StreamBody(11, 3), await Infer(a.Key, "gpt-first"));
        Assert.Equal(StreamBody(19, 7), await Infer(b.Key, "gpt-second"));
        await Send(HttpMethod.Put, $"{Keys}/{a.Id}", HttpStatusCode.OK, Writer, json: """{"isActive":false}""");
        await Infer(a.Key, "gpt-first", HttpStatusCode.Unauthorized);
        Assert.Equal(StreamBody(19, 7), await Infer(b.Key, "gpt-second"));
        await Send(HttpMethod.Delete, $"{Keys}/{b.Id}", HttpStatusCode.NoContent, Writer);
        await Infer(b.Key, "gpt-second", HttpStatusCode.Unauthorized);

        Assert.Equal(4, _upstream.Calls);
        var rows = await ReadFinalUsage();
        Assert.Collection(rows,
            row => AssertUsage(row, a.Id, 1, 11, 3),
            row => AssertUsage(row, b.Id, 2, 38, 14));
        using var filtered = JsonDocument.Parse(await Send(HttpMethod.Get, $"{Usage}&deviceId={b.Id}", HttpStatusCode.OK, Reader));
        AssertUsage(Assert.Single(filtered.RootElement.GetProperty("rows").EnumerateArray()), b.Id, 2, 38, 14);
    }

    private static void AssertUsage(JsonElement row, int id, int count, int input, int output)
    {
        Assert.Equal(id, row.GetProperty("deviceId").GetInt32());
        Assert.Equal("gpt-synthetic", row.GetProperty("model").GetString());
        Assert.Equal(count, row.GetProperty("requests").GetInt32());
        Assert.Equal(count, row.GetProperty("success").GetInt32());
        Assert.Equal(input, row.GetProperty("inputTokens").GetInt32());
        Assert.Equal(output, row.GetProperty("outputTokens").GetInt32());
    }

    [Theory]
    [InlineData("application/octet-stream", "event: response.completed\r\n")]
    [InlineData(null, "")]
    [InlineData("text/plain", ": keep-alive\n\n")]
    [InlineData("application/octet-stream", "\uFEFF")]
    [InlineData("TEXT/EVENT-STREAM", "")]
    public async Task FragmentedCodexEventsAreMeteredEvenWithoutSseContentType(string? media, string prefix)
    {
        var device = await Create("streaming");
        const string completed = """{"type":"response.completed","response":{"model":"gpt-synthetic","usage":{"input_tokens":71,"output_tokens":13,"input_tokens_details":{"cached_tokens":4},"output_tokens_details":{"reasoning_tokens":2}}}}""";
        var body = prefix + "data: " + completed + "\r\n\r\n";
        _upstream.CustomBody = body;
        _upstream.MediaType = media;
        using var request = new HttpRequestMessage(HttpMethod.Post, Responses);
        request.Headers.Authorization = new("Bearer", Login);
        request.Headers.Add("X-Gateway-Key", device.Key);
        request.Content = new StringContent("""{"model":"gpt-first","stream":true}""", Encoding.UTF8, "application/json");
        using var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.Equal(Encoding.UTF8.GetBytes(body), await response.Content.ReadAsByteArrayAsync());
        var row = Assert.Single(await ReadFinalUsage());
        AssertUsage(row, device.Id, 1, 71, 13);
        Assert.Equal(4, row.GetProperty("cachedTokens").GetInt32());
        Assert.Equal(2, row.GetProperty("reasoningTokens").GetInt32());
        Assert.Equal(0, row.GetProperty("partial").GetInt32());
        Assert.Equal(0, row.GetProperty("unknown").GetInt32());
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task UnlabelledJsonRemainsNonStreaming()
    {
        var device = await Create("json");
        _upstream.CustomBody = """{"model":"gpt-synthetic","usage":{"input_tokens":9,"output_tokens":6}}""";
        _upstream.MediaType = null;
        Assert.Equal(_upstream.CustomBody, await Infer(device.Key, "gpt-first"));
        AssertUsage(Assert.Single(await ReadFinalUsage()), device.Id, 1, 9, 6);
    }

    [Fact]
    public async Task MissingOrConflictingCredentialsNeverReachRelayOrMeter()
    {
        var a = await Create("first");
        var b = await Create("second");
        foreach (var token in new string?[] { null, a.Key, b.Key, Writer, Reader })
            await Send(HttpMethod.Post, Responses, HttpStatusCode.Unauthorized, token, a.Key, "{}");
        foreach (var key in new string?[] { null, Login, Writer, Reader })
            await Send(HttpMethod.Post, Responses, HttpStatusCode.Unauthorized, Login, key, "{}");
        await Send(HttpMethod.Post, Responses, HttpStatusCode.Unauthorized, Login, a.Key, "{}", b.Key);
        Assert.Equal(0, _upstream.Calls);
        Assert.Empty(await ReadFinalUsage());
    }

    [Fact]
    public async Task RelayIdleDeadlineCancelsTransportAndAllowsNextRequest()
    {
        var device = await Create("idle");
        var options = _app.Services.GetRequiredService<IOptions<CodexRelayOptions>>().Value;
        var original = options.IdleTimeout;
        options.IdleTimeout = TimeSpan.FromSeconds(1);
        // Leave Release unsignalled: only the relay's deadline can cancel the upstream wait.
        await Infer(device.Key, "gpt-timeout", HttpStatusCode.GatewayTimeout);
        Assert.True(_upstream.Entered.Task.IsCompletedSuccessfully);
        Assert.True(_upstream.Cancelled);
        options.IdleTimeout = original;
        await Infer(device.Key, "gpt-first");
        Assert.Equal(2, _upstream.Calls);
        var rows = await ReadFinalUsage();
        Assert.Equal(2, rows.Length);
        AssertUsage(Assert.Single(rows, r => r.GetProperty("model").GetString() == "gpt-synthetic"),
            device.Id, 1, 11, 3);
        Assert.Equal(1, Assert.Single(rows, r => r.GetProperty("model").GetString() == "unknown")
            .GetProperty("failed").GetInt32());
    }

    [Fact]
    public async Task TimedOutRequestReleasesOnlyItsDeviceSlot()
    {
        var a = await Create("first");
        var b = await Create("second");
        var blocked = Infer(a.Key, "gpt-timeout", HttpStatusCode.GatewayTimeout);
        try
        {
            await _upstream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Infer(a.Key, "gpt-first", HttpStatusCode.TooManyRequests);
            await Infer(b.Key, "gpt-second");
        }
        finally
        {
            _upstream.Release.TrySetResult();
        }
        await blocked;
        await Infer(a.Key, "gpt-first");
        Assert.Equal(3, _upstream.Calls);
        var rows = await ReadFinalUsage();
        Assert.Equal(3, rows.Length);
        AssertUsage(Assert.Single(rows, r => r.GetProperty("deviceId").GetInt32() == a.Id &&
            r.GetProperty("model").GetString() == "gpt-synthetic"), a.Id, 1, 11, 3);
        AssertUsage(Assert.Single(rows, r => r.GetProperty("deviceId").GetInt32() == b.Id), b.Id, 1, 19, 7);
        var failure = Assert.Single(rows, r => r.GetProperty("model").GetString() == "unknown");
        Assert.Equal(a.Id, failure.GetProperty("deviceId").GetInt32());
        Assert.Equal(1, failure.GetProperty("failed").GetInt32());
        Assert.Equal(1, failure.GetProperty("unknown").GetInt32());
    }

    private static string StreamBody(int input, int output)
    {
        var data = JsonSerializer.Serialize(new
        {
            type = "response.completed",
            response = new { model = "gpt-synthetic", usage = new { input_tokens = input, output_tokens = output } }
        });
        return $"data: {data}\r\n\r\ndata: {data}\r\n\r\n";
    }

    private sealed class Fragments(string data, int size = 7) : MemoryStream(Encoding.UTF8.GetBytes(data))
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(size, buffer.Length)], cancellationToken);
    }

    private sealed class Upstream : HttpMessageHandler
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public bool Cancelled;
        public bool ServerLogin, Reject;
        public bool CheckNormalized = true;
        public string? CustomBody;
        public string? MediaType = "text/event-stream";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Interlocked.Increment(ref Calls);
            Assert.Equal($"Bearer {Login}", Assert.Single(request.Headers.GetValues("Authorization")));
            Assert.False(request.Headers.Contains("X-Gateway-Key"));
            Assert.False(request.Headers.Contains("X-Api-Key"));
            if (ServerLogin)
            {
                Assert.Equal("account-owner", Assert.Single(request.Headers.GetValues("ChatGPT-Account-ID")));
                if (Reject) return new(HttpStatusCode.Unauthorized) { Content = new StringContent(Login) };
            }
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/backend-api/codex/models", request.RequestUri!.AbsolutePath);
                var modelsBody = ServerLogin ? """{"models":[{"slug":"gpt-first","visibility":"list"},{"slug":"gpt-hidden","visibility":"hide"}]}""" : "{}";
                return new(HttpStatusCode.OK) { Content = new StringContent(modelsBody, Encoding.UTF8, "application/json") };
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/backend-api/codex/responses", request.RequestUri!.AbsolutePath);
            Assert.False(request.Content!.Headers.Contains("X-Gateway-Key"));
            using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(token));
            var model = doc.RootElement.GetProperty("model").GetString();
            if (ServerLogin && CheckNormalized)
            {
                Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
                Assert.False(doc.RootElement.GetProperty("store").GetBoolean());
                Assert.Equal("hello", doc.RootElement.GetProperty("input")[0].GetProperty("content")[0].GetProperty("text").GetString());
            }
            if (model == "gpt-timeout")
            {
                Entered.TrySetResult();
                try
                {
                    await Release.Task.WaitAsync(token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    Cancelled = true;
                    throw;
                }
                throw new HttpRequestException("Synthetic transport timeout", new TimeoutException());
            }
            Assert.True(model is "gpt-first" or "gpt-second");
            var content = new StreamContent(CustomBody is { } body
                ? new Fragments(body, 1)
                : new Fragments(model == "gpt-first" ? StreamBody(11, 3) : StreamBody(19, 7)));
            if (MediaType != null) content.Headers.ContentType = new MediaTypeHeaderValue(MediaType);
            return new(HttpStatusCode.OK) { Content = content };
        }
    }
}
