using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Configuration;
using LLMGateway.Data;
using LLMGateway.Data.Repositories;
using LLMGateway.Endpoints;
using LLMGateway.Middleware;
using LLMGateway.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace LLMGateway.Tests.Middleware;

public sealed class AccessTests : IAsyncLifetime
{
    private const string Writer = "fake-test-writer";
    private const string Reader = "fake-test-reader";
    private const string Upstream = "fake-test-upstream";
    private const string Allowed = "https://provider.invalid/v1";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("gateway-access-");
    private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private GatewayOptions Options => _app.Services.GetRequiredService<IOptions<GatewayOptions>>().Value;

    public async Task InitializeAsync()
    {
        var file = Path.Combine(_root.FullName, "admin");
        await File.WriteAllTextAsync(file, Writer + "\r\n");
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = _root.FullName });
        builder.WebHost.UseTestServer();
        builder.Services.AddRouting();
        builder.Configuration["Gateway:AdminKeyFile"] = file;
        builder.Configuration["Gateway:AdminApiKeys:0:Key"] = Reader;
        builder.Configuration["Gateway:AdminApiKeys:0:ReadOnly"] = "true";
        builder.Configuration["Gateway:MaxConcurrentRequestsPerDevice"] = "1";
        builder.Services.Configure<GatewayOptions>(builder.Configuration.GetSection("Gateway"));
        builder.Services.PostConfigure<GatewayOptions>(o => o.LoadAdminKeyFile());
        builder.Services.AddDbContext<AppDbContext>(o =>
            o.UseSqlite($"Data Source={Path.Combine(_root.FullName, "test.db")};Pooling=False"));
        builder.Services.AddScoped<IApiKeyRepository, SqliteApiKeyRepository>();
        builder.Services.AddScoped<IProviderRepository, SqliteProviderRepository>();
        builder.Services.AddScoped<ProviderRouter>();
        builder.Services.AddScoped<IProviderRouter, RestrictedProviderRouter>();
        _app = builder.Build();
        using var scope = _app.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        _app.UseMiddleware<ApiKeyMiddleware>();
        _app.MapAdminApiKeyEndpoints();
        _app.MapAdminProviderEndpoints();
        _app.MapGet("/admin/usage", () => Results.Ok());
        _app.MapGet("/health", () => Results.Ok());
        _app.MapGet("/health/private", () => Results.Ok());
        _app.MapGet("/v1/models", (HttpContext c) => Results.Ok(c.Items["LLMGateway.ApiKeyId"]));
        _app.MapGet("/codex/models", (HttpContext c) =>
        {
            Assert.False(c.Request.Headers.ContainsKey("X-Gateway-Key"));
            Assert.Equal($"Bearer {Upstream}", c.Request.Headers.Authorization.ToString());
            return Results.Ok(c.Items["LLMGateway.ApiKeyId"]);
        });
        _app.MapPost("/codex/responses", async () =>
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(10));
        });
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _release.TrySetResult();
        _client.Dispose();
        await _app.DisposeAsync();
        _root.Delete(true);
    }

    private Task<HttpResponseMessage> Send(string path, string? bearer = null, string? device = null,
        HttpMethod? method = null, object? body = null)
    {
        var message = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        if (bearer != null)
            message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + bearer);
        if (device != null)
            message.Headers.Add("X-Gateway-Key", device);
        if (body != null)
            message.Content = JsonContent.Create(body);
        return _client.SendAsync(message);
    }

    private async Task<string> Issue(string name)
    {
        var created = await Send("/admin/apikeys", Writer, null, HttpMethod.Post, new { name });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True(created.Headers.CacheControl?.NoStore);
        var data = await created.Content.ReadFromJsonAsync<JsonElement>();
        return data.GetProperty("key").GetString()!;
    }

    [Fact]
    public async Task DeviceLifecycleAndRoles()
    {
        var key = await Issue("tablet");
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(hash, (await db.ApiKeys.SingleAsync()).KeyHash);
        var listing = await Send("/admin/apikeys", Reader);
        Assert.Equal(HttpStatusCode.OK, listing.StatusCode);
        var text = await listing.Content.ReadAsStringAsync();
        Assert.Contains("tablet", text);
        Assert.DoesNotContain(key, text);
        Assert.DoesNotContain(hash, text);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/admin/apikeys", Reader, null, HttpMethod.Post)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/admin/apikeys/1", Reader, null, HttpMethod.Delete)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Send("/admin/usage", Reader)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/admin/usage", key)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/admin/usage", Upstream)).StatusCode);
        Assert.Equal("1", await (await Send("/codex/models", Upstream, key)).Content.ReadAsStringAsync());

        async Task Update(object change) => Assert.Equal(HttpStatusCode.OK,
            (await Send("/admin/apikeys/1", Writer, null, HttpMethod.Put, change)).StatusCode);
        async Task Verify(HttpStatusCode status) =>
            Assert.Equal(status, (await Send("/codex/models", Upstream, key)).StatusCode);

        await Update(new { isActive = false });
        await Verify(HttpStatusCode.Unauthorized);
        await Update(new { isActive = true });
        await Verify(HttpStatusCode.OK);
        await Update(new { expiresAt = DateTime.UtcNow.AddMinutes(-1) });
        await Verify(HttpStatusCode.Unauthorized);
        await Update(new { expiresAt = DateTime.UtcNow.AddHours(1) });
        await Verify(HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.NoContent, (await Send("/admin/apikeys/1", Writer, null, HttpMethod.Delete)).StatusCode);
        await Verify(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ConcurrencyIsPerDeviceAndReleased()
    {
        var a = await Issue("a");
        var b = await Issue("b");
        var first = Send("/codex/responses", Upstream, a, HttpMethod.Post);
        await _entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, (await Send("/codex/models", Upstream, a)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Send("/codex/models", Upstream, b)).StatusCode);
        }
        finally
        {
            _release.TrySetResult();
        }
        (await first).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await Send("/codex/models", Upstream, a)).StatusCode);
    }

    [Fact]
    public async Task IdentityAndRouteConfusionIsDenied()
    {
        var key = await Issue("phone");
        Assert.Equal(HttpStatusCode.OK, (await Send("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Send("/health/private")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/v1/models", key)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await Send("/ADMIN/Providers", Writer)).StatusCode);
        foreach (var token in new[] { Writer, Reader, key, "", null, "bad,token", "a b" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/codex/models", token, key)).StatusCode);
        foreach (var device in new[] { Writer, Upstream, null, key + "," + key })
            Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/codex/models", Upstream, device)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/admin/usage", Writer, key)).StatusCode);
        foreach (var header in new[] { "Authorization", "X-Gateway-Key", "x-api-key" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/codex/models");
            req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Upstream);
            req.Headers.Add("X-Gateway-Key", key);
            req.Headers.TryAddWithoutValidation(header, "duplicate");
            Assert.Equal(HttpStatusCode.Unauthorized, (await _client.SendAsync(req)).StatusCode);
        }
        _client.DefaultRequestHeaders.Add("X-Forwarded-For", "spoof.invalid");
        _client.DefaultRequestHeaders.Add("X-Forwarded-User", "admin");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/admin/usage")).StatusCode);
        Options.AdminApiKeys.Clear();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/admin/usage", Writer)).StatusCode);
    }

    [Fact]
    public async Task InvalidFileAndConflictingRolesFailClosed()
    {
        Options.AdminApiKeys.Add(new AdminApiKeyEntry { Key = Reader });
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/admin/usage", Reader)).StatusCode);
        await File.WriteAllTextAsync(Options.AdminKeyFile!, " \n");
        Options.LoadAdminKeyFile();
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/admin/usage", Writer)).StatusCode);
    }

    [Fact]
    public async Task CompatibilityRequiresExplicitDestinationsAndMasksSecrets()
    {
        Options.SubscriptionOnly = false;
        var key = await Issue("compat");
        Assert.Equal(HttpStatusCode.OK, (await Send("/v1/models", key)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/v1/models", Upstream)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send("/v1/models", Upstream, key)).StatusCode);
        Task<HttpResponseMessage> Create(string url) => Send("/admin/providers", Writer, null, HttpMethod.Post,
            new { name = "fake", baseUrl = url, apiKey = "dummy-provider-secret", models = new[] { "test" } });
        Assert.Equal(HttpStatusCode.BadRequest, (await Create(Allowed)).StatusCode);
        Options.AllowedProviderBaseUrls.Add(Allowed);
        foreach (var url in new[] { "http://provider.invalid/v1", "https://other.invalid/v1", Allowed + "?key=fake",
                     "https://user@provider.invalid/v1", Allowed + "/../" })
            Assert.Equal(HttpStatusCode.BadRequest, (await Create(url)).StatusCode);
        var created = await Create(Allowed);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.DoesNotContain("cret", await created.Content.ReadAsStringAsync());
        using var scope = _app.Services.CreateScope();
        var router = scope.ServiceProvider.GetRequiredService<IProviderRouter>();
        Assert.NotNull(await router.GetProviderAsync("test"));
        Options.AllowedProviderBaseUrls.Clear();
        Assert.Null(await router.GetProviderAsync("test"));
        var listing = await Send("/admin/providers", Reader);
        var json = await listing.Content.ReadAsStringAsync();
        Assert.DoesNotContain("cret", json);
        Assert.DoesNotContain(Allowed, json);
    }

    private sealed class FakeFailure : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Content = new StringContent("fake-provider-secret"),
                Headers = { Location = new Uri("https://other.invalid/") }
            });
    }

    [Fact]
    public async Task ProviderRedirectDoesNotExposeBodyOrLocation()
    {
        using var client = new HttpClient(new ProviderErrorHandler { InnerHandler = new FakeFailure() });
        using var response = await client.GetAsync(Allowed);
        Assert.Equal(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.DoesNotContain("fake-provider-secret", await response.Content.ReadAsStringAsync());
    }
}
