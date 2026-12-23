using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Configuration;
using LLMGateway.Data.Repositories;
using LLMGateway.Models.OpenAI;
using Microsoft.Extensions.Options;

namespace LLMGateway.Middleware;

public sealed class ApiKeyMiddleware(RequestDelegate next)
{
    private const string DeviceHeader = "X-Gateway-Key";
    private const string LegacyHeader = "x-api-key";
    private const int MaxActiveDevices = 1024;
    private readonly Dictionary<int, int> _active = new();

    public async Task InvokeAsync(HttpContext context, IOptions<GatewayOptions> options, IApiKeyRepository repo)
    {
        var request = context.Request;
        var path = request.Path;
        if (path == "/health" && HttpMethods.IsGet(request.Method))
        {
            await next(context);
            return;
        }

        var settings = options.Value;
        var admin = path.StartsWithSegments("/admin");
        var codex = path.StartsWithSegments("/codex") ||
            (settings.UsesServerLogin && (path == "/v1/models" || path == "/v1/responses"));
        var report = path == "/device/usage" && HttpMethods.IsPost(request.Method);
        if (!admin && !codex && !report && !path.StartsWithSegments("/v1"))
        {
            context.Response.StatusCode = 404;
            return;
        }

        if (admin)
            context.Response.Headers.CacheControl = "no-store";
        if (settings.SubscriptionOnly && !codex && (path.StartsWithSegments("/v1") || path.StartsWithSegments("/admin/providers")))
        {
            context.Response.StatusCode = 403;
            return;
        }

        var headers = request.Headers;
        // Forwarded metadata never authenticates callers or partitions device limits.
        headers.Remove("Forwarded");
        headers.Remove("X-Forwarded-For");
        headers.Remove("X-Real-IP");
        headers.Remove("X-Forwarded-User");
        if (report)
        {
            var device = Single(headers, DeviceHeader);
            if (device is null || headers.ContainsKey("Authorization") || headers.ContainsKey(LegacyHeader))
            {
                await Unauthorized(context);
                return;
            }
            await AuthenticateDevice(context, repo, device, settings);
            return;
        }

        var bearer = Bearer(headers);
        if (codex)
        {
            if (settings.UsesServerLogin)
            {
                // The Bearer in this mode is a device key. Reject ambiguous credentials,
                // including a caller-selected account, before acquiring a device slot.
                var headerKey = headers.ContainsKey(DeviceHeader);
                var supplied = headerKey ? Single(headers, DeviceHeader) : bearer;
                if (headerKey == headers.ContainsKey("Authorization") || supplied is null ||
                    headers.ContainsKey(LegacyHeader) || headers.ContainsKey("ChatGPT-Account-ID") ||
                    headers.ContainsKey("X-Inference-Authorization") || headers.ContainsKey("Proxy-Authorization") ||
                    headers.ContainsKey("X-Gateway-Token"))
                {
                    await Unauthorized(context);
                    return;
                }
                await AuthenticateDevice(context, repo, supplied, settings);
                return;
            }
            var device = Single(headers, DeviceHeader);
            if (headers.ContainsKey(LegacyHeader) || device is null || bearer is null ||
                bearer.StartsWith("sk-gw-", StringComparison.OrdinalIgnoreCase) ||
                bearer == device || settings.FindAdmin(bearer) is not null)
            {
                await Unauthorized(context);
                return;
            }
            await AuthenticateDevice(context, repo, device, settings);
            return;
        }

        var hasBearer = headers.ContainsKey("Authorization");
        var key = hasBearer ? bearer : Single(headers, LegacyHeader);
        if (headers.ContainsKey(DeviceHeader) || hasBearer == headers.ContainsKey(LegacyHeader) || key is null)
        {
            await Unauthorized(context);
            return;
        }

        if (!admin)
        {
            await AuthenticateDevice(context, repo, key, settings);
            return;
        }

        var identity = settings.FindAdmin(key);
        if (identity is not { IsActive: true } || key.StartsWith("sk-gw-", StringComparison.OrdinalIgnoreCase))
        {
            await Unauthorized(context);
            return;
        }
        if (identity.ReadOnly && !HttpMethods.IsGet(request.Method))
        {
            context.Response.StatusCode = 403;
            return;
        }
        headers.Remove("Authorization");
        headers.Remove(LegacyHeader);
        try
        {
            await next(context);
        }
        catch (JsonException) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = 400;
        }
        catch (Exception) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            // Never return exception details or the submitted admin payload.
            context.Response.StatusCode = 500;
        }
    }

    private async Task AuthenticateDevice(HttpContext context, IApiKeyRepository repo, string key, GatewayOptions settings)
    {
        if (!key.StartsWith("sk-gw-", StringComparison.Ordinal))
        {
            await Unauthorized(context);
            return;
        }
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        var device = await repo.GetByKeyHashAsync(hash, context.RequestAborted);
        if (device is not { Id: > 0, IsActive: true } || device.ExpiresAt <= DateTime.UtcNow)
        {
            await Unauthorized(context);
            return;
        }

        lock (_active)
        {
            var current = _active.GetValueOrDefault(device.Id);
            if (current >= settings.MaxConcurrentRequestsPerDevice || (current == 0 && _active.Count >= MaxActiveDevices))
            {
                context.Response.StatusCode = 429;
                return;
            }
            _active[device.Id] = current + 1;
        }
        try
        {
            context.Items["LLMGateway.ApiKeyId"] = device.Id;
            var headers = context.Request.Headers;
            if (!headers.Remove(DeviceHeader))
                headers.Remove("Authorization");
            headers.Remove(LegacyHeader);
            await next(context);
        }
        finally
        {
            lock (_active)
            {
                if (--_active[device.Id] == 0)
                    _active.Remove(device.Id);
            }
        }
    }

    private static string? Single(IHeaderDictionary headers, string name)
    {
        var values = headers[name];
        return values.Count == 1 && GatewayOptions.ValidToken(values[0]) ? values[0] : null;
    }

    private static string? Bearer(IHeaderDictionary headers)
    {
        var values = headers.Authorization;
        if (values.Count != 1 || values[0] is not { } value ||
            !value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            return null;
        var token = value[7..];
        return GatewayOptions.ValidToken(token) ? token : null;
    }

    private static Task Unauthorized(HttpContext context)
    {
        context.Response.StatusCode = 401;
        return context.Response.WriteAsJsonAsync(new ErrorResponse
        {
            Error = new ErrorDetail
            {
                Message = "Missing or invalid credentials.",
                Type = "auth_error",
                Code = context.Request.Headers.ContainsKey("Authorization") ? "invalid_api_key" : "missing_api_key"
            }
        }, AppJsonSerializerContext.Default.ErrorResponse);
    }
}
