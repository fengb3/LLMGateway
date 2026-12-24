using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Reporting;

internal static partial class DeviceReporting
{
    private const int MaxBody = 4096;

    internal static void AddDeviceReporting(this IServiceCollection services, string databasePath)
    {
        services.AddSingleton(new ReportStore(Path.GetFullPath(databasePath) + ".reported.db"));
        services.AddHostedService(sp => sp.GetRequiredService<ReportStore>());
    }

    internal static void MapDeviceReporting(this WebApplication app)
    {
        app.MapPost("/device/usage", Receive);
        app.MapGet("/admin/usage/reported", (ReportStore store) =>
        {
            try
            {
                return Results.Json(store.Summary(), ReportJson.Default.ReportSummary);
            }
            catch (SqliteException)
            {
                return Results.StatusCode(503);
            }
        });
    }

    private static async Task<IResult> Receive(HttpContext context, ReportStore store)
    {
        if (context.Items["LLMGateway.ApiKeyId"] is not int deviceId || deviceId <= 0)
            return Results.Unauthorized();

        var request = context.Request;
        if (request.QueryString.HasValue || request.Headers.ContainsKey("X-Device-Id") ||
            request.Headers.ContainsKey("X-Api-Key-Id") || request.Headers.ContainsKey("X-Gateway-Device-Id"))
            return Results.BadRequest();
        if (request.ContentLength > MaxBody)
            return Results.StatusCode(413);
        if (!request.HasJsonContentType() || request.Headers.ContainsKey("Content-Encoding"))
            return Results.StatusCode(415);

        // Content-Length can be absent (e.g. chunked HTTP/1.1). Never buffer the entire input unbounded.
        var bytes = new byte[MaxBody + 1];
        var size = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, context.RequestAborted);
        if (size > MaxBody)
            return Results.StatusCode(413);

        try
        {
            using var json = JsonDocument.Parse(bytes.AsMemory(0, size), new JsonDocumentOptions { MaxDepth = 2 });
            if (Parse(json.RootElement, deviceId) is not { } report)
                return Results.BadRequest();
            return Results.StatusCode(store.Enqueue(report) ? 202 : 503);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return Results.BadRequest();
        }
    }

    // A finite set of model families/suffixes prevents arbitrary text from becoming a metric dimension.
    [GeneratedRegex(@"\A(?:gpt-(?:4o|[456](?:\.[0-9])?)(?:-codex)?(?:-mini|-nano|-max|-pro|-spark|-astra|-sol)?|o[134](?:-mini|-pro)?|codex-mini-latest)\z")]
    private static partial Regex PublicModel();

    private static Report? Parse(JsonElement root, int deviceId)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return null;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            if (!names.Add(property.Name) || names.Count > 8)
                return null;
        }

        var status = Text("status");
        if (names.Count != 8 || Text("eventId") is not { Length: 36 } id ||
            !Guid.TryParseExact(id, "D", out var guid) || guid.Version != 4 || (guid.Variant & 12) != 8 ||
            Text("model") is not { Length: <= 48 } model || !PublicModel().IsMatch(model) ||
            status is not ("completed" or "failed" or "cancelled" or "incomplete") ||
            !Number("durationMs", out var duration) || duration is null ||
            !Number("inputTokens", out var input) || !Number("outputTokens", out var output) ||
            !Number("cachedInputTokens", out var cached) || !Number("reasoningTokens", out var reasoning) ||
            cached > input || reasoning > output)
            return null;

        return new Report(deviceId, guid, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), model,
            status, duration.Value, input, output, cached, reasoning);

        string? Text(string name) => root.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;

        bool Number(string name, out int? number)
        {
            number = null;
            if (!root.TryGetProperty(name, out var value))
                return false;
            if (value.ValueKind == JsonValueKind.Null)
                return true;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var n) || n < 0)
                return false;
            number = n;
            return true;
        }
    }
}

internal sealed record Report(int DeviceId, Guid EventId, long Received, string Model, string Status,
    int DurationMs, int? Input, int? Output, int? Cached, int? Reasoning);

internal sealed record ReportRow(string DateUtc, int DeviceId, string Model, string Status, long Requests,
    long DurationMs, long? InputTokens, long? OutputTokens, long? CachedInputTokens, long? ReasoningTokens);

internal sealed record ReportSummary(string Source, bool Truncated, List<ReportRow> Rows);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ReportSummary))]
internal partial class ReportJson : JsonSerializerContext;
