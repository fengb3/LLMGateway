using System.Net;
using System.Net.Sockets;
using System.Text;
using LLMGateway.Endpoints;
using LLMGateway.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LLMGateway.Tests.Services;

public sealed class CodexRelayTests : IAsyncLifetime
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private readonly HttpClient client = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false, MaxResponseDrainSize = 0 });
    private WebApplication gateway = null!;
    private WebApplication upstream = null!;
    private bool authenticated = true;
    private bool leaveDeviceHeader;
    private int deviceId = 42;
    private TimeSpan idle = TimeSpan.FromMinutes(5);
    private int calls;
    private RequestDelegate serve = _ => Task.CompletedTask;

    private WebApplicationBuilder Builder()
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = root.FullName });
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Loopback, 0);
            k.Limits.MaxRequestBodySize = null;
        });
        builder.Logging.ClearProviders();
        return builder;
    }

    private sealed class LocalOnlyHandler(Uri local) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Assert.Equal("https://chatgpt.com", request.RequestUri!.GetLeftPart(UriPartial.Authority));
            Assert.StartsWith("/backend-api/codex/", request.RequestUri.AbsolutePath);
            request.RequestUri = new Uri(local, request.RequestUri.PathAndQuery);
            return base.SendAsync(request, token);
        }
    }

    public async Task InitializeAsync()
    {
        upstream = Builder().Build();
        upstream.Run(ctx =>
        {
            Interlocked.Increment(ref calls);
            return serve(ctx);
        });
        await upstream.StartAsync();
        var builder = Builder();
        builder.Services.AddCodexRelay();
        builder.Services.Configure<CodexRelayOptions>(o => o.IdleTimeout = idle);
        builder.Services.AddHttpClient<CodexRelay>()
            .AddHttpMessageHandler(() => new LocalOnlyHandler(new Uri(upstream.Urls.Single())));
        gateway = builder.Build();
        gateway.Use(async (context, next) =>
        {
            var headers = context.Request.Headers;
            if (authenticated && headers["X-Gateway-Key"].Count == 1 &&
                headers["X-Gateway-Key"][0] == "device" && headers.Authorization != "Bearer device")
            {
                context.Items["LLMGateway.ApiKeyId"] = deviceId;
                if (!leaveDeviceHeader)
                    headers.Remove("X-Gateway-Key");
            }
            await next();
        });
        gateway.MapCodexEndpoints();
        await gateway.StartAsync();
        client.BaseAddress = new Uri(gateway.Urls.Single());
        client.DefaultRequestHeaders.Add("X-Gateway-Key", "device");
        client.DefaultRequestHeaders.Add("Authorization", "Bearer fake.token");
        client.DefaultRequestHeaders.Add("ChatGPT-Account-ID", "fake-account");
    }

    public async Task DisposeAsync()
    {
        client.Dispose();
        await gateway.DisposeAsync();
        await upstream.DisposeAsync();
        root.Delete(true);
    }

    [Fact]
    public async Task OnlyAuthenticatedAndUnambiguous()
    {
        authenticated = false;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/codex/models")).StatusCode);
        authenticated = true;
        deviceId = 0;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/codex/models")).StatusCode);
        deviceId = 42;
        leaveDeviceHeader = true;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/codex/models")).StatusCode);
        leaveDeviceHeader = false;
        foreach (var name in new[] { "Authorization", "X-Gateway-Key", "ChatGPT-Account-ID", "X-Api-Key", "X-Inference-Authorization" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/codex/models");
            req.Headers.TryAddWithoutValidation(name, new[] { "a", "b" });
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(req)).StatusCode);
        }
        foreach (var url in new[] { "/codex/models?url=https://example.invalid", "/codex/models?client_version=secret", "/codex/models/", "/codex/proxy", "/codex/responses" })
            Assert.False((await client.GetAsync(url)).IsSuccessStatusCode);
        client.DefaultRequestHeaders.Remove("Authorization");
        foreach (var auth in new[] { "", "Bearer device", "Bearer sk-fake", "Basic abc", "Bearer x,y" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/codex/models");
            if (auth.Length != 0)
                req.Headers.TryAddWithoutValidation("Authorization", auth);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(req)).StatusCode);
        }
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task RejectMissingDeviceKeyAndEncodedBody()
    {
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");
        body.Headers.ContentEncoding.Add("zstd");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await client.PostAsync("/codex/responses", body)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-Gateway-Key");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/codex/models")).StatusCode);
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task ModelsPreservesIdentityAndStripsLocalHeaders()
    {
        serve = async ctx =>
        {
            Assert.Equal("/backend-api/codex/models?client_version=1.2.3", ctx.Request.Path + ctx.Request.QueryString);
            var headers = ctx.Request.Headers;
            Assert.Equal("Bearer fake.token", headers.Authorization.ToString());
            Assert.Equal("fake-account", headers["ChatGPT-Account-ID"].ToString());
            foreach (var name in new[] { "Cookie", "X-Gateway-Key", "X-Forwarded-For", "X-Upstream" })
                Assert.False(headers.ContainsKey(name));
            ctx.Response.Headers.SetCookie = "secret=value";
            ctx.Response.Headers.ETag = "\"catalog\"";
            await ctx.Response.WriteAsync("{}");
        };
        client.DefaultRequestHeaders.Add("Cookie", "test=1");
        client.DefaultRequestHeaders.Add("X-Upstream", "https://example.invalid");
        client.DefaultRequestHeaders.Add("X-Forwarded-For", "ignored");
        using var result = await client.GetAsync("/codex/models?client_version=1.2.3");
        Assert.Equal("{}", await result.Content.ReadAsStringAsync());
        Assert.False(result.Headers.Contains("Set-Cookie"));
        Assert.Equal("\"catalog\"", result.Headers.ETag?.Tag);
    }

    [Theory]
    [InlineData(307, 502)]
    [InlineData(401, 401)]
    [InlineData(429, 429)]
    [InlineData(503, 503)]
    public async Task ErrorsAndRedirects(int code, int expected)
    {
        serve = async ctx =>
        {
            ctx.Response.StatusCode = code;
            ctx.Response.Headers.Location = "/private";
            ctx.Response.Headers.RetryAfter = "17";
            await ctx.Response.WriteAsync("sensitive");
        };
        using var result = await client.GetAsync("/codex/models");
        Assert.Equal(expected, (int)result.StatusCode);
        Assert.Null(result.Headers.Location);
        if (code == 429)
            Assert.Equal(TimeSpan.FromSeconds(17), result.Headers.RetryAfter?.Delta);
        Assert.DoesNotContain("sensitive", await result.Content.ReadAsStringAsync());
        Assert.Equal(1, calls);
    }

    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(15);

    [Theory]
    [InlineData("headers")]
    [InlineData("body")]
    [InlineData("sse")]
    public async Task IdleUpstreamIsDisconnected(string phase)
    {
        idle = TimeSpan.FromSeconds(1);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        serve = async ctx =>
        {
            using var registration = ctx.RequestAborted.Register(() => disconnected.TrySetResult());
            if (phase != "headers")
            {
                ctx.Response.ContentType = "text/event-stream";
                await ctx.Response.StartAsync();
                if (phase == "sse")
                    await ctx.Response.WriteAsync("data: first\n\n");
                await ctx.Response.Body.FlushAsync();
            }
            await disconnected.Task.WaitAsync(Deadline);
        };
        using var result = await client.GetAsync("/codex/models", HttpCompletionOption.ResponseHeadersRead).WaitAsync(Deadline);
        if (phase == "sse")
        {
            using var reader = new StreamReader(await result.Content.ReadAsStreamAsync());
            Assert.Equal("data: first", await reader.ReadLineAsync());
            await Assert.ThrowsAnyAsync<IOException>(() => reader.ReadToEndAsync().WaitAsync(Deadline));
        }
        else
        {
            Assert.Equal(HttpStatusCode.GatewayTimeout, result.StatusCode);
            Assert.Empty(await result.Content.ReadAsStringAsync());
        }
        await disconnected.Task.WaitAsync(Deadline);
    }

    [Fact]
    public async Task IdleUploadReturns504BeforeClientFinishes()
    {
        idle = TimeSpan.FromSeconds(1);
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, client.BaseAddress!.Port);
        using var stream = socket.GetStream();
        var header = $"POST /codex/responses HTTP/1.1\r\nHost: {client.BaseAddress.Authority}\r\n" +
            "X-Gateway-Key: device\r\nAuthorization: Bearer fake.token\r\n" +
            "Content-Type: application/json\r\nContent-Length: 100000\r\n\r\n";
        serve = async ctx => await ctx.Request.Body.CopyToAsync(Stream.Null, ctx.RequestAborted);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(header + new string(' ', 16384)));
        using var reader = new StreamReader(stream);
        Assert.StartsWith("HTTP/1.1 504", await reader.ReadLineAsync().WaitAsync(Deadline));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task ActiveUploadAndSseOutliveIdleWindow()
    {
        idle = TimeSpan.FromSeconds(2);
        serve = async ctx =>
        {
            Assert.Equal("/backend-api/codex/responses", ctx.Request.Path.Value);
            Assert.Equal("thread", ctx.Request.Headers["thread-id"].ToString());
            Assert.Equal("session", ctx.Request.Headers["session-id"].ToString());
            Assert.Equal("thread", ctx.Request.Headers["x-client-request-id"].ToString());
            Assert.Equal("text/event-stream", ctx.Request.Headers.Accept.ToString());
            Assert.False(ctx.Request.Headers.ContainsKey("Content-Encoding"));
            await ctx.Request.Body.CopyToAsync(Stream.Null);
            ctx.Response.ContentType = "text/event-stream";
            for (var i = 0; i < 6; i++)
            {
                await ctx.Response.WriteAsync(": heartbeat\n\n");
                await Task.Delay(450, ctx.RequestAborted);
            }
            await ctx.Response.WriteAsync("event: response.completed\n\n");
        };
        client.DefaultRequestHeaders.Add("session-id", "session");
        client.DefaultRequestHeaders.Add("thread-id", "thread");
        client.DefaultRequestHeaders.Add("x-client-request-id", "thread");
        client.DefaultRequestHeaders.Add("Accept", "text/event-stream");
        using var body = new SlowUpload();
        body.Headers.ContentType = new("application/json");
        using var result = await client.PostAsync("/codex/responses", body).WaitAsync(Deadline);
        Assert.Equal(HttpStatusCode.OK, result.StatusCode);
        Assert.EndsWith("event: response.completed\n\n", await result.Content.ReadAsStringAsync());
    }

    private sealed class SlowUpload : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var spaces = Encoding.ASCII.GetBytes(new string(' ', 16384));
            for (var i = 0; i < 6; i++)
            {
                await stream.WriteAsync(spaces);
                await Task.Delay(450);
            }
            await stream.WriteAsync("{}"u8.ToArray());
        }
    }

    [Theory]
    [InlineData("eve")]
    [InlineData("data without a colon")]
    [InlineData("binary payload")]
    public async Task UnknownPayloadIsPreservedEvenAtEarlyEof(string payload)
    {
        serve = async ctx =>
        {
            await ctx.Request.Body.CopyToAsync(Stream.Null);
            ctx.Response.ContentType = "application/octet-stream";
            await ctx.Response.WriteAsync(payload);
        };
        using var body = new StringContent("{}", Encoding.UTF8, "application/json");
        using var result = await client.PostAsync("/codex/responses", body).WaitAsync(Deadline);
        Assert.Equal("application/octet-stream", result.Content.Headers.ContentType?.MediaType);
        Assert.Equal(payload, await result.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("completed", "application/octet-stream")]
    [InlineData("failed")]
    [InlineData("abort")]
    [InlineData("cancel")]
    public async Task LiveStream(string end, string media = "text/event-stream")
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        serve = async ctx =>
        {
            Assert.Equal("/backend-api/codex/responses", ctx.Request.Path.Value);
            await ctx.Request.Body.CopyToAsync(Stream.Null);
            ctx.Response.ContentType = media;
            await ctx.Response.WriteAsync("data: first\n\n");
            await ctx.Response.Body.FlushAsync();
            using var registration = ctx.RequestAborted.Register(() => cancelled.TrySetResult());
            await release.Task.WaitAsync(Deadline);
            if (end == "abort")
                ctx.Abort();
            else if (end != "cancel")
                await ctx.Response.WriteAsync($"event: response.{end}\n\n");
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, "/codex/responses")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        using var result = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).WaitAsync(Deadline);
        Assert.Equal("text/event-stream", result.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await result.Content.ReadAsStreamAsync());
        Assert.Equal("data: first", await reader.ReadLineAsync().WaitAsync(Deadline));
        Assert.Equal("", await reader.ReadLineAsync());
        if (end == "cancel")
        {
            result.Dispose();
            await cancelled.Task.WaitAsync(Deadline);
        }
        release.SetResult();
        if (end == "abort")
            await Assert.ThrowsAnyAsync<IOException>(() => reader.ReadToEndAsync());
        else if (end != "cancel")
            Assert.Equal($"event: response.{end}\n\n", await reader.ReadToEndAsync());
    }

    private sealed class ImageBody(long size, bool known, Task first) : HttpContent
    {
        protected override bool TryComputeLength(out long length)
        {
            length = size;
            return known;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var block = Encoding.ASCII.GetBytes(new string('A', 65536));
            await stream.WriteAsync("{\"image\":\""u8.ToArray());
            long left = size - 12;
            while (left > 0)
            {
                var n = (int)Math.Min(left, block.Length);
                await stream.WriteAsync(block.AsMemory(0, n));
                await first.WaitAsync(Deadline);
                left -= n;
            }
            await stream.WriteAsync("\"}"u8.ToArray());
        }
    }

    [Theory]
    [InlineData(139810148, true, 200)]
    [InlineData(209715213, false, 413)]
    [InlineData(209715213, true, 413)]
    public async Task LargeUpload(long size, bool known, int status)
    {
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        long received = 0;
        serve = async ctx =>
        {
            var buffer = new byte[65536];
            int n;
            while ((n = await ctx.Request.Body.ReadAsync(buffer)) != 0)
            {
                received += n;
                first.TrySetResult();
            }
        };
        using var body = new ImageBody(size, known, first.Task);
        body.Headers.ContentType = new("application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/codex/responses") { Content = body };
        request.Headers.ExpectContinue = true;
        using var result = await client.SendAsync(request);
        Assert.Equal(status, (int)result.StatusCode);
        if (status == 200)
            Assert.Equal(size, received);
        else if (known)
            Assert.Equal(0, calls);
        else
            Assert.InRange(received, 1, CodexRelay.MaxBytes);
    }
}
