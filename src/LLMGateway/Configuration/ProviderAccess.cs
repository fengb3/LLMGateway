using System.Net;
using LLMGateway.Services;
using Microsoft.Extensions.Options;

namespace LLMGateway.Configuration;

internal static class ProviderAccess
{
    internal static bool ValidProviderKey(this GatewayOptions settings, string key) =>
        GatewayOptions.ValidToken(key) && !key.StartsWith("sk-gw-", StringComparison.OrdinalIgnoreCase)
        && settings.FindAdmin(key) is null && key != "***";

    internal static bool Allows(this GatewayOptions settings, string url)
    {
        return !settings.SubscriptionOnly &&
            Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            uri.Scheme == Uri.UriSchemeHttps && uri.HostNameType == UriHostNameType.Dns &&
            !uri.IsLoopback && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            uri.IsWellFormedOriginalString() && !url.Contains('@') &&
            (settings.AllowedProviderBaseUrls.Contains(url, StringComparer.Ordinal) ||
             settings.Providers.Any(p => p.BaseUrl == url));
    }
}

// Check persisted records as well as admin writes, before URL logging or sending credentials.
internal sealed class RestrictedProviderRouter(ProviderRouter router, IOptions<GatewayOptions> options) : IProviderRouter
{
    public async Task<ProviderOptions?> GetProviderAsync(string modelName, CancellationToken ct = default)
    {
        var provider = await router.GetProviderAsync(modelName, ct);
        return provider is not null && options.Value.Allows(provider.BaseUrl) &&
               options.Value.ValidProviderKey(provider.ApiKey) ? provider : null;
    }

    public Task<IReadOnlyList<(string ModelName, string ProviderName)>> GetAllModelsAsync(CancellationToken ct = default)
        => router.GetAllModelsAsync(ct);
}

internal sealed class ProviderErrorHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
                return response;
            response.Dispose();
        }
        catch (HttpRequestException)
        {
            // Never relay upstream diagnostics, redirect locations or echoed credentials.
        }
        return new HttpResponseMessage(HttpStatusCode.BadGateway)
        {
            Content = new StringContent("""{"error":{"message":"Provider request failed.","type":"upstream_error"}}""",
                System.Text.Encoding.UTF8, "application/json")
        };
    }
}
