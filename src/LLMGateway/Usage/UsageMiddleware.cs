using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Usage;

internal sealed class UsageMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context, UsageStore store)
    {
        var path = context.Request.Path;
        if (!HttpMethods.IsPost(context.Request.Method) ||
            !(path.Equals("/codex/responses") || path.Equals("/v1/responses") ||
              path.Equals("/v1/chat/completions") || path.Equals("/v1/messages") ||
              path.Equals("/codex/responses/") || path.Equals("/v1/chat/completions/") || path.Equals("/v1/messages/")) ||
            context.Items["LLMGateway.ApiKeyId"] is not int device || device <= 0)
        {
            await next(context);
            return;
        }

        var day = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var start = Stopwatch.GetTimestamp();
        var response = context.Response;
        var original = response.Body;
        var observer = new UsageObserver();
        var tap = new TapStream(original, response, observer);
        response.Body = tap;
        bool threw = true, cancelled = false;
        try
        {
            await next(context);
            threw = false;
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
            throw;
        }
        finally
        {
            response.Body = original;
            var outcome = observer.Finish(response.StatusCode, cancelled || context.RequestAborted.IsCancellationRequested, threw);
            store.Record(new(day, device, observer.Model), outcome, (long)Stopwatch.GetElapsedTime(start).TotalMilliseconds,
                observer.Usage, observer.Partial);
        }
    }

    private sealed class TapStream(Stream inner, HttpResponse response, UsageObserver observer) : Stream
    {
        private bool? _sse;
        private void Observe(ReadOnlySpan<byte> bytes) =>
            observer.Feed(bytes, _sse ??= response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true);

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            inner.Write(buffer);
            Observe(buffer);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
        {
            await inner.WriteAsync(buffer, ct);
            Observe(buffer.Span);
        }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken ct) => inner.FlushAsync(ct);
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}

internal static class UsageEndpoints
{
    public static void MapUsage(this IEndpointRouteBuilder app) =>
        app.MapGet("/admin/usage", Query);

    private static IResult Query(UsageStore store, string? from, string? to, int? deviceId,
        string? model, string groupBy = "day,device,model", int limit = 100, int offset = 0)
    {
        var end = DateOnly.FromDateTime(DateTime.UtcNow);
        if (to != null && !DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end))
            return Results.BadRequest();
        var start = end.AddDays(-Math.Min(29, end.DayNumber));
        if ((from != null && !DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start)) ||
            start > end || end.DayNumber - start.DayNumber > 365 || deviceId <= 0 ||
            (model != null && model != "unknown" && !UsageObserver.IsModel(model)) ||
            groupBy is not ("day,device,model" or "device,model" or "device" or "model") ||
            limit is < 1 or > 500 || offset is < 0 or > 1000000)
            return Results.BadRequest();
        try
        {
            var rows = store.Query(start, end, deviceId, model, groupBy, limit, offset);
            return Results.Json(new { from = start, to = end, groupBy, limit, offset, rows, health = store.Health });
        }
        catch (SqliteException)
        {
            return Results.Json(new { health = store.Health }, statusCode: 503);
        }
    }
}
