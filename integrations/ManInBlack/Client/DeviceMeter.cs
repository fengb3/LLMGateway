using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;

namespace ManInBlack.Sample;

internal readonly record struct Usage(int? Input, int? Output, int? Cached, int? Reasoning);

public sealed partial class DeviceMeter : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Channel<byte[]> queue = Channel.CreateBounded<byte[]>(64);
    private readonly HttpClient client;
    private readonly Task pump;
    private int dropped;
    public int Dropped => Volatile.Read(ref dropped);

    public DeviceMeter(Uri endpoint, string key) : this(endpoint, key, null) { }

    // Supply a dedicated device credential from local secure storage.
    internal DeviceMeter(Uri endpoint, string key, HttpMessageHandler? mock)
    {
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme != "https" || endpoint.UserInfo != "" ||
            endpoint.PathAndQuery != "/device/usage" || endpoint.Fragment != "" ||
            string.IsNullOrEmpty(key) || key.Any(c => c < '!' || c > '~' || c == ','))
            throw new ArgumentException("Invalid reporting configuration.");

        client = Transport.Create(mock);
        client.Timeout = TimeSpan.FromSeconds(3);
        client.DefaultRequestHeaders.Add("X-Gateway-Key", key);
        using (ExecutionContext.SuppressFlow())
            pump = Task.Run(() => DrainAsync(endpoint));
    }

    [GeneratedRegex(@"\A(?:gpt-(?:4o|[456](?:\.[0-9])?)(?:-codex)?(?:-mini|-nano|-max|-pro|-spark|-astra|-sol)?|o[134](?:-mini|-pro)?|codex-mini-latest)\z")]
    private static partial Regex PublicModel();

    internal void Record(string model, string status, TimeSpan duration, Usage usage)
    {
        if (model.Length > 48 || !PublicModel().IsMatch(model) ||
            status is not ("completed" or "failed" or "incomplete" or "cancelled"))
        {
            Interlocked.Increment(ref dropped);
            return;
        }

        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            eventId = Guid.NewGuid().ToString("D"),
            model,
            status,
            durationMs = (int)Math.Clamp(duration.TotalMilliseconds, 0, int.MaxValue),
            inputTokens = usage.Input,
            outputTokens = usage.Output,
            cachedInputTokens = usage.Cached > usage.Input ? null : usage.Cached,
            reasoningTokens = usage.Reasoning > usage.Output ? null : usage.Reasoning
        });
        if (bytes.Length > 4096 || !queue.Writer.TryWrite(bytes))
            Interlocked.Increment(ref dropped);
    }

    private async Task DrainAsync(Uri endpoint)
    {
        await foreach (var bytes in queue.Reader.ReadAllAsync())
        {
            if (stop.IsCancellationRequested || !await DeliverAsync(endpoint, bytes))
                Interlocked.Increment(ref dropped);
        }
    }

    private async Task<bool> DeliverAsync(Uri endpoint, byte[] bytes)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                if (attempt > 0)
                    await Task.Delay(200, stop.Token);
                using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.ContentType = new("application/json");
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stop.Token);
                if (response.StatusCode is not (HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable))
                    return response.StatusCode == HttpStatusCode.Accepted;
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
            {
                if (stop.IsCancellationRequested)
                    return false;
            }
        }
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        if (!queue.Writer.TryComplete())
        {
            await pump;
            return;
        }
        stop.CancelAfter(TimeSpan.FromSeconds(2));
        await pump;
        client.Dispose();
        stop.Dispose();
    }
}

internal static class Transport
{
    internal static HttpClient Create(HttpMessageHandler? mock) => new(mock ?? new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ActivityHeadersPropagator = null
    });
}
