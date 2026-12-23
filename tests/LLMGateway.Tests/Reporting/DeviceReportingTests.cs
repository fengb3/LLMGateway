using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Configuration;
using LLMGateway.Data.Entities;
using LLMGateway.Data.Repositories;
using LLMGateway.Endpoints;
using LLMGateway.Middleware;
using LLMGateway.Reporting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace LLMGateway.Tests.Reporting;

public sealed class DeviceReportingTests : IAsyncLifetime
{
    private const string First = "sk-gw-fake-one";
    private const string Second = "sk-gw-fake-two";
    private const string ReadKey = "fake-reader";
    private const string Endpoint = "/device/usage";
    private const string Summary = "/admin/usage/reported";
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("gw-report-");
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private string MainPath => Path.Combine(_folder.FullName, "gateway.db");

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = _folder.FullName });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Services.Configure<GatewayOptions>(o =>
            o.AdminApiKeys.Add(new AdminApiKeyEntry { Key = ReadKey, ReadOnly = true }));
        var repo = new Mock<IApiKeyRepository>(MockBehavior.Strict);
        foreach (var (key, id) in new[] { (First, 1), (Second, 2) })
        {
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
            repo.Setup(r => r.GetByKeyHashAsync(hash, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ApiKeyEntity { Id = id, KeyHash = hash });
        }
        builder.Services.AddSingleton(repo.Object);
        builder.Services.AddDeviceReporting(MainPath);
        _app = builder.Build();
        _app.UseMiddleware<ApiKeyMiddleware>();
        _app.MapDeviceReporting();
        _app.MapAdminApiKeyEndpoints();
        _app.MapGet("/admin/usage", () => Results.Ok());
        _app.MapPost("/codex/responses", () => Results.Ok());
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    private async Task Stop()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    public async Task DisposeAsync()
    {
        await Stop();
        _folder.Delete(true);
    }

    private static string Body(Guid id, string status = "completed") => JsonSerializer.Serialize(new
    {
        eventId = id, model = "gpt-5.4", status, durationMs = 123,
        inputTokens = 10, outputTokens = 7, cachedInputTokens = 4, reasoningTokens = 2
    });

    private async Task<HttpStatusCode> Post(string json, string? key = First, string path = Endpoint,
        string? extra = null, string value = "fake", bool chunked = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (key is not null)
            request.Headers.Add("X-Gateway-Key", key);
        if (extra is not null)
            request.Headers.TryAddWithoutValidation(extra, value);
        request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (chunked)
            request.Headers.TransferEncodingChunked = true;
        using var response = await _client.SendAsync(request);
        return response.StatusCode;
    }

    private async Task<ReportSummary> Read()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Summary);
        request.Headers.Add("Authorization", "Bearer " + ReadKey);
        using var response = await _client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var data = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("eventId", data);
        Assert.DoesNotContain(First, data);
        return JsonSerializer.Deserialize(data, ReportJson.Default.ReportSummary)!;
    }

    [Fact]
    public async Task ShutdownFlushesAndDeduplicatesAcrossRestartsByDevice()
    {
        var id = Guid.NewGuid();
        var json = Body(id);
        Assert.Equal(HttpStatusCode.Accepted, await Post(json));
        Assert.Equal(HttpStatusCode.Accepted, await Post(Body(id, "failed")));
        Assert.Equal(HttpStatusCode.Accepted, await Post(json, Second));
        var failure = Body(Guid.NewGuid(), "failed").Replace(":10", ":null").Replace(":7", ":null")
            .Replace(":4", ":null").Replace(":2", ":null");
        Assert.Equal(HttpStatusCode.Accepted, await Post(failure));
        await Stop();
        Assert.False(File.Exists(MainPath));
        Assert.True(File.Exists(MainPath + ".reported.db"));
        await InitializeAsync();
        Assert.Equal(HttpStatusCode.Accepted, await Post(json));
        await Stop();
        await InitializeAsync();
        var result = await Read();
        Assert.Equal("reported", result.Source);
        Assert.False(result.Truncated);
        Assert.Equal(3, result.Rows.Count);
        var first = result.Rows.Single(r => r.DeviceId == 1 && r.Status == "completed");
        Assert.Equal(1, first.Requests);
        Assert.Equal(123, first.DurationMs);
        Assert.Equal(10, first.InputTokens);
        Assert.Equal(7, first.OutputTokens);
        Assert.Equal(4, first.CachedInputTokens);
        Assert.Equal(2, first.ReasoningTokens);
        Assert.Null(result.Rows.Single(r => r.Status == "failed").InputTokens);
        Assert.Equal(1, result.Rows.Single(r => r.DeviceId == 2).Requests);
    }

    [Fact]
    public async Task NoAlternateIdentityOrAdjacentAccess()
    {
        var json = Body(Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(json, null));
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(json, ReadKey));
        foreach (var header in new[] { "Authorization", "x-api-key", "X-Gateway-Key" })
            Assert.Equal(HttpStatusCode.Unauthorized, await Post(json, extra: header, value: "Bearer " + ReadKey));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(json, extra: "X-Device-Id"));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(json, path: Endpoint + "?deviceId=2"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(json, path: "/codex/responses"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Post(json, path: "/admin/apikeys"));
        foreach (var path in new[] { Summary, "/admin/usage" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.GetAsync(path)).StatusCode);
            using var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Add("X-Gateway-Key", First);
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(req)).StatusCode);
        }
        Assert.Empty((await Read()).Rows);
    }

    [Fact]
    public async Task RejectsUnknownDuplicateAndInvalidFieldsAndOversizedBodies()
    {
        var id = Guid.NewGuid();
        var json = Body(id);
        foreach (var invalid in new[]
        {
            "[]", "{", json.Replace("gpt-5.4", @"\uD800"), json.Insert(1, "\"deviceId\":2,"), json.Insert(1, "\"model\":\"gpt-5\","),
            json.Insert(1, "\"other\":null,"), json.Replace("inputTokens", "InputTokens"),
            json.Replace(id.ToString(), id.ToString("N")), json.Replace(id.ToString(), Guid.Empty.ToString()),
            json.Replace("gpt-5.4", "sk-fake"), json.Replace("gpt-5.4", "gpt-5.4/private"),
            json.Replace("completed", "ok"), json.Replace(":123", ":null"), json.Replace(":123", ":-1"),
            json.Replace(":10", ":1.2"), json.Replace(":4", ":11"), json.Replace(":2", ":8"),
            json.Replace(":7", ":2147483648"), json.Replace(":7", ":-1")
        })
            Assert.Equal(HttpStatusCode.BadRequest, await Post(invalid));
        foreach (var chunked in new[] { true, false })
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await Post(json.PadRight(4097), chunked: chunked));
        Assert.Empty((await Read()).Rows);
        Assert.Equal(HttpStatusCode.Accepted, await Post(json.PadRight(4096)));
        Assert.Equal(HttpStatusCode.Accepted, await Post(Body(Guid.NewGuid(), "cancelled")));
        Assert.Equal(HttpStatusCode.Accepted, await Post(Body(Guid.NewGuid(), "incomplete")));
    }

    [Fact]
    public async Task BackgroundFlushIsVisibleWithoutShutdown()
    {
        Assert.Equal(HttpStatusCode.Accepted, await Post(Body(Guid.NewGuid())));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!File.Exists(MainPath + ".reported.db") ||
               _app.Services.GetRequiredService<ReportStore>().IsUnavailable)
            await Task.Delay(30, timeout.Token);
        while (true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, Summary);
            request.Headers.Add("x-api-key", ReadKey);
            using var response = await _client.SendAsync(request, timeout.Token);
            if (response.IsSuccessStatusCode && (await Read()).Rows.Count == 1)
                break;
            await Task.Delay(30, timeout.Token);
        }
    }

    [Fact]
    public async Task UnavailableStorageRejectsThenRecoversAndExpiredEventsCanBeReused()
    {
        var folder = Path.Combine(_folder.FullName, "delayed");
        var store = new ReportStore(Path.Combine(folder, "test.db"));
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var report = new Report(1, Guid.NewGuid(), now, "gpt-5", "completed", 1, 2, 3, 1, null);
        Assert.True(store.Enqueue(report with { Received = now - ReportStore.WindowSeconds, Status = "failed" }));
        Assert.True(store.Enqueue(report));
        await store.StartAsync(default);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!store.IsUnavailable)
                await Task.Delay(30, timeout.Token);
            Assert.False(store.Enqueue(report));
            Directory.CreateDirectory(folder);
            while (store.IsUnavailable)
                await Task.Delay(30, timeout.Token);
        }
        finally
        {
            await store.StopAsync(default);
        }
        Assert.Equal("completed", Assert.Single(store.Summary().Rows).Status);
    }

    [Fact]
    public async Task FullQueueDoesNotBlockAndDrainsMultipleBatches()
    {
        var store = new ReportStore(MainPath + ".reported.db");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var report = new Report(1, Guid.NewGuid(), now, "gpt-5", "completed", 1, 2, 3, 1, null);
        for (var i = 0; i < ReportStore.Capacity; i++)
            Assert.True(store.Enqueue(report with { EventId = Guid.NewGuid() }));
        Assert.False(store.Enqueue(report));
        await store.StartAsync(default);
        await store.StopAsync(default);
        Assert.False(store.Enqueue(report));
        var row = Assert.Single(store.Summary().Rows);
        Assert.Equal(ReportStore.Capacity, row.Requests);
        Assert.Equal(ReportStore.Capacity * 2, row.InputTokens);
        Assert.Null(row.ReasoningTokens);
    }
}
