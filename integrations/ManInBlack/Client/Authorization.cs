using System.Security.Cryptography;
using System.Text;

namespace ManInBlack.Sample;

// One attempt, held only in the local UI process. Never log URLs or callback data.
internal sealed class SignIn(Guid persistedHost, int port, string? registration = null)
{
    private const string Resource = "https://api.openai.com/v1";
    private readonly string state = RandomValue();
    private readonly string verifier = RandomValue();
    private readonly string redirect = $"http://127.0.0.1:{port}/auth/callback";
    private int consumed;
    internal string Nonce { get; } = RandomValue();
    private static string RandomValue() => Encode(RandomNumberGenerator.GetBytes(32));
    private static string Encode(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    internal Uri BrowserUri()
    {
        if (persistedHost.Version != 4 || (persistedHost.Variant & 12) != 8 || port is < 1 or > 65535)
            throw new InvalidOperationException();
        var values = new Dictionary<string, string>
        {
            ["client_id"] = registration ?? "dynamic_agent_client",
            ["ext_agent_host_id"] = $"urn:uuid:{persistedHost:D}",
            ["response_type"] = "code",
            ["redirect_uri"] = redirect,
            ["resource"] = Resource,
            ["scope"] = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct",
            ["state"] = state,
            ["nonce"] = Nonce,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))
        };
        if (registration is null)
            values.Add("agent_name_hint", "ManInBlack");
        return new Uri("https://auth.openai.com/api/accounts/authorize?" +
            string.Join('&', values.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value))));
    }

    // Listener must enforce exact callback and reject duplicate query parameters.
    internal HttpRequestMessage Exchange(string? returnedState, string? error, string? code, string? issued)
    {
        if (Interlocked.Exchange(ref consumed, 1) != 0 || returnedState != state || error != null ||
            string.IsNullOrWhiteSpace(code) || (issued != null && registration != null && issued != registration) ||
            string.IsNullOrWhiteSpace(issued ?? registration) || (issued ?? registration) == "dynamic_agent_client")
            throw new InvalidOperationException("Authorization rejected.");

        return new(HttpMethod.Post, "https://auth.openai.com/api/accounts/oauth/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["client_id"] = (issued ?? registration)!,
                ["code"] = code, ["code_verifier"] = verifier, ["redirect_uri"] = redirect, ["resource"] = Resource
            })
        };
    }
}

// Trusted local host only. Bind one instance to one verified registration and user.
// Check the foreground action, eligibility, OIDC identity and expiry before issuing each grant.
public interface IOwnerSession
{
    Task<Grant> AuthorizeAsync(Turn action, CancellationToken ct);
}

public sealed class Grant(string access, DateTimeOffset expiry, string grantedScope,
    IReadOnlyCollection<string> listedModels)
{
    internal void Apply(HttpRequestMessage request, string model)
    {
        if (expiry <= DateTimeOffset.UtcNow || string.IsNullOrWhiteSpace(access) ||
            !grantedScope.Split(' ').Contains("chatgpt.tokens.use.direct") ||
            !listedModels.Contains(model, StringComparer.Ordinal))
            throw new UnauthorizedAccessException();
        request.Headers.Authorization = new("Bearer", access);
    }
}
