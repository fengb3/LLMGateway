using LLMGateway.Services;
using Microsoft.AspNetCore.Http.Features;
using System.Text.RegularExpressions;

namespace LLMGateway.Endpoints;

public static partial class CodexEndpoints
{
    public static void MapCodexEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/codex/models", (HttpContext context, CodexRelay relay) => Handle(context, relay, false));
        routes.MapPost("/codex/responses", (HttpContext context, CodexRelay relay) => Handle(context, relay, true));
    }

    [GeneratedRegex(@"^\?client_version=[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}(-[a-zA-Z0-9.-]{1,32})?\z")]
    private static partial Regex ModelQuery();

    private static Task Handle(HttpContext context, CodexRelay relay, bool post)
    {
        var request = context.Request;
        var headers = request.Headers;
        var response = context.Response;
        response.Headers.CacheControl = "no-store";
        var query = request.QueryString.Value ?? "";
        var path = post ? "/codex/responses" : "/codex/models";
        var raw = context.Features.Get<IHttpRequestFeature>()?.RawTarget;

        if (context.Items["LLMGateway.ApiKeyId"] is not int id || id <= 0 ||
            headers.ContainsKey("X-Gateway-Key") ||
            headers.Authorization.Count != 1 || headers.Authorization[0] is not { } auth ||
            !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !BearerToken().IsMatch(auth[7..]) ||
            auth[7..].StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
            headers.ContainsKey("X-Api-Key") || headers.ContainsKey("X-Inference-Authorization") ||
            headers.ContainsKey("Proxy-Authorization") || headers.ContainsKey("X-Gateway-Token") ||
            (headers.ContainsKey("ChatGPT-Account-ID") && !Single(headers["ChatGPT-Account-ID"])))
            return Reject(response, 401);

        if (request.Path.Value != path || (!string.IsNullOrEmpty(raw) && raw != path + query) ||
            (query.Length != 0 && (post || !ModelQuery().IsMatch(query))) ||
            headers.ContainsKey("Upgrade") ||
            (!post && (request.ContentLength > 0 || headers.ContainsKey("Transfer-Encoding"))))
            return Reject(response, 400);

        if (post)
        {
            if (!request.HasJsonContentType() || headers.ContentType.Count != 1 || headers.ContainsKey("Content-Encoding"))
                return Reject(response, 415);
            if (request.ContentLength > CodexRelay.MaxBytes)
                return Reject(response, 413);
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = CodexRelay.MaxBytes;
        }

        return relay.ForwardAsync(context, post, query);
    }

    [GeneratedRegex(@"\A[A-Za-z0-9._~+/-]+=*\z")]
    private static partial Regex BearerToken();

    private static bool Single(Microsoft.Extensions.Primitives.StringValues values)
    {
        var value = values.Count == 1 ? values[0] ?? "" : "";
        return value.Length > 0 && value.All(c => c is >= '!' and <= '~' and not ',');
    }

    private static Task Reject(HttpResponse response, int status)
    {
        response.StatusCode = status;
        return Task.CompletedTask;
    }
}
