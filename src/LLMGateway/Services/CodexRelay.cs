using LLMGateway.Configuration;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;
using System.Net;

namespace LLMGateway.Services;

public static class CodexRegistration
{
    public static IServiceCollection AddCodexRelay(this IServiceCollection services)
    {
        services.AddHttpClient<CodexRelay>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .RemoveAllLoggers()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                UseProxy = false,
                MaxResponseDrainSize = 0,
                ConnectTimeout = TimeSpan.FromSeconds(30),
                ActivityHeadersPropagator = null
            });
        return services;
    }
}

public sealed class CodexRelayOptions
{
    public TimeSpan IdleTimeout { get; set; } = TimeSpan.FromMinutes(5);
}

public sealed class CodexRelay(HttpClient client, IOptions<CodexRelayOptions> options, IOptions<GatewayOptions> gateway)
{
    internal bool UsesServerLogin => gateway.Value.UsesServerLogin;
    internal const long MaxBytes = 200L * 1024 * 1024;
    private const string Origin = "https://chatgpt.com/backend-api/codex/";
    private static readonly string[] RequestHeaders =
    [
        "User-Agent", "Originator", "Version",
        "Accept", "OpenAI-Beta", "Session-Id", "Thread-Id", "Session_id", "Conversation_id",
        "X-Codex-Parent-Thread-Id", "X-OpenAI-Subagent",
        "X-Codex-Turn-State", "X-Codex-Turn-Metadata", "X-Codex-Beta-Features",
        "X-Codex-Window-Id", "X-Client-Request-Id", "If-None-Match"
    ];

    internal async Task ForwardAsync(HttpContext context, bool post, string query, bool v1)
    {
        var request = context.Request;
        var response = context.Response;
        // One deadline shared by upload, header wait and response streaming. Never
        // impose a total lifetime on a healthy transfer.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var idleTimeout = options.Value.IdleTimeout;
        void Progress() => deadline.CancelAfter(idleTimeout);
        Progress();
        var cancel = deadline.Token;
        if (!post && UsesServerLogin && query.Length == 0) query = "?client_version=0.180.0";
        using var outgoing = new HttpRequestMessage(post ? HttpMethod.Post : HttpMethod.Get,
            Origin + (post ? "responses" : "models" + query));
        foreach (var name in RequestHeaders)
            if (request.Headers.TryGetValue(name, out var values))
                outgoing.Headers.TryAddWithoutValidation(name, values.ToArray());

        var socket = gateway.Value.CodexSessionSocket;
        if (socket is null)
        {
            outgoing.Headers.TryAddWithoutValidation("Authorization", request.Headers.Authorization.ToArray());
            if (request.Headers.TryGetValue("ChatGPT-Account-ID", out var account))
                outgoing.Headers.TryAddWithoutValidation("ChatGPT-Account-ID", account.ToArray());
        }
        else if (!await CodexSession.AuthorizeAsync(socket, outgoing, cancel))
        {
            if (!cancel.IsCancellationRequested) await LoginUnavailable(response, cancel);
            return;
        }

        try
        {
            var aggregate = false;
            if (post)
            {
                if (v1 && !ResponsesAdapter.NativeUpload(request))
                {
                    var converted = await ResponsesAdapter.PrepareAsync(request, Progress, cancel);
                    outgoing.Content = converted.Content;
                    aggregate = !converted.Stream;
                    outgoing.Headers.Accept.Clear();
                    outgoing.Headers.Accept.Add(new("text/event-stream"));
                }
                else outgoing.Content = new Upload(request.Body, request.ContentLength, Progress);
                outgoing.Content.Headers.ContentType = new("application/json");
            }
            using var upstream = await client.SendAsync(outgoing, HttpCompletionOption.ResponseHeadersRead, cancel);
            Progress();
            var status = (int)upstream.StatusCode;
            if (socket is not null && status == 401)
            {
                // Never retry a POST or confuse an upstream session problem with a bad device key.
                await CodexSession.InvalidateAsync(socket, outgoing, cancel);
                await LoginUnavailable(response, cancel);
                return;
            }
            if ((status is >= 300 and < 400 && status != 304) || status < 200)
            {
                response.StatusCode = 502;
                return;
            }

            response.StatusCode = status;
            if (upstream.Headers.RetryAfter is { } retry)
                response.Headers.RetryAfter = retry.ToString();
            if (status >= 400)
            {
                // Never mirror upstream error text (it can quote input or credentials).
                response.ContentType = "application/json";
                await response.WriteAsync("{\"error\":{\"message\":\"Codex upstream rejected request\"}}", cancel);
                return;
            }

            foreach (var name in new[] { "ETag", "X-Codex-Turn-State", "X-Models-Etag", "X-Request-Id" })
                if (upstream.Headers.TryGetValues(name, out var values))
                    response.Headers[name] = values.ToArray();
            if (status is 204 or 304)
                return;

            response.ContentType = upstream.Content.Headers.ContentType?.MediaType?.ToLowerInvariant() switch
            {
                "text/event-stream" => "text/event-stream",
                "application/json" => "application/json",
                _ => "application/octet-stream"
            };
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
            response.Headers["X-Accel-Buffering"] = "no";
            await using var stream = await upstream.Content.ReadAsStreamAsync(cancel);
            if (v1 && (!post || aggregate))
            {
                await ResponsesAdapter.WriteResultAsync(response, stream, post, Progress, cancel);
                return;
            }
            var buffer = new byte[64 * 1024];
            var checkPrefix = post && response.ContentType == "application/octet-stream";
            int count;
            while ((count = await stream.ReadAsync(buffer, cancel)) != 0)
            {
                Progress();
                // Some Codex responses carry SSE without a usable Content-Type. Decide before
                // the first write so the client and the usage observer see the same framing.
                if (checkPrefix)
                {
                    checkPrefix = false;
                    bool? isSse;
                    while ((isSse = IsEventStream(buffer.AsSpan(0, count))) is null)
                    {
                        int more = await stream.ReadAsync(buffer.AsMemory(count), cancel);
                        if (more == 0) break;
                        count += more;
                        Progress();
                    }
                    if (isSse == true) response.ContentType = "text/event-stream";
                }
                await response.Body.WriteAsync(buffer.AsMemory(0, count), cancel);
                await response.Body.FlushAsync(cancel);
                Progress();
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
        {
            if (response.HasStarted || context.RequestAborted.IsCancellationRequested)
            {
                context.Abort();
                return;
            }

            response.Clear();
            response.Headers.CacheControl = "no-store";
            response.StatusCode = cancel.IsCancellationRequested ? 504 : ex.GetBaseException() switch
            {
                BadHttpRequestException bad => bad.StatusCode,
                TimeoutException => 504,
                _ => 502
            };
        }
    }

    private static Task LoginUnavailable(HttpResponse response, CancellationToken token)
    {
        response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        response.ContentType = "application/json";
        response.Headers.CacheControl = "no-store";
        return response.WriteAsync("""{"error":{"code":"server_login_unavailable","message":"Server login unavailable."}}""", token);
    }

    // null means a fragmented field prefix. At most nine bytes (BOM + "event:") are needed.
    private static bool? IsEventStream(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith("\uFEFF"u8)) bytes = bytes[3..];
        else if ("\uFEFF"u8.StartsWith(bytes)) return null;
        if (bytes.IsEmpty) return null;
        ReadOnlySpan<byte> field = bytes[0] switch
        {
            (byte)'e' => "event:"u8,
            (byte)'d' => "data:"u8,
            (byte)'i' => "id:"u8,
            (byte)'r' => "retry:"u8,
            (byte)':' => ":"u8,
            _ => default
        };
        if (field.IsEmpty) return false;
        if (field.StartsWith(bytes) && bytes.Length < field.Length) return null;
        return bytes.StartsWith(field);
    }

    // The request stream belongs to Kestrel. Bound chunked bodies even on other hosts.
    private sealed class Upload(Stream input, long? length, Action progress) : HttpContent
    {
        protected override bool TryComputeLength(out long size)
        {
            size = length.GetValueOrDefault();
            return length.HasValue;
        }

        protected override Task SerializeToStreamAsync(Stream target, TransportContext? context) =>
            SerializeToStreamAsync(target, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream target, TransportContext? context, CancellationToken token)
        {
            var buffer = new byte[64 * 1024];
            long total = 0;
            int count;
            while ((count = await input.ReadAsync(buffer, token)) != 0)
            {
                if ((total += count) > MaxBytes)
                    throw new BadHttpRequestException("Request too large", 413);
                progress();
                await target.WriteAsync(buffer.AsMemory(0, count), token);
                progress();
            }
        }
    }
}
