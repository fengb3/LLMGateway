using System.Security.Cryptography;
using System.Text;

namespace LLMGateway.Configuration;

public class GatewayOptions
{
    public bool SubscriptionOnly { get; set; } = true;
    public int MaxConcurrentRequestsPerDevice { get; set; } = 4;
    public string? AdminKeyFile { get; set; }
    // Opt in only on the owner's private host. Never accept a session source from HTTP.
    public string? CodexSessionSocket { get; set; }
    internal bool UsesServerLogin => CodexSessionSocket is not null;
    public List<string> AllowedProviderBaseUrls { get; set; } = [];

    internal static bool ValidToken(string? value) =>
        value is { Length: > 0 and <= 16384 } && value.All(c => c is >= '!' and <= '~' and not ',');

    internal void LoadAdminKeyFile()
    {
        if (AdminKeyFile is null)
            return;

        try
        {
            using var stream = File.OpenRead(AdminKeyFile);
            if (stream.Length is > 0 and <= 4096)
            {
                using var reader = new StreamReader(stream);
                var key = reader.ReadToEnd();
                if (key.EndsWith('\n'))
                    key = key.EndsWith("\r\n", StringComparison.Ordinal) ? key[..^2] : key[..^1];
                if (ValidToken(key) && !key.StartsWith("sk-gw-", StringComparison.OrdinalIgnoreCase))
                {
                    AdminApiKeys.Add(new AdminApiKeyEntry { Key = key });
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Do not log paths, file contents or exception details.
        }
        foreach (var entry in AdminApiKeys)
            entry.IsActive = false;
    }

    internal AdminApiKeyEntry? FindAdmin(string token)
    {
        var supplied = Encoding.UTF8.GetBytes(token);
        AdminApiKeyEntry? match = null;
        foreach (var entry in AdminApiKeys)
        {
            if (!ValidToken(entry.Key) || !CryptographicOperations.FixedTimeEquals(supplied, Encoding.UTF8.GetBytes(entry.Key)))
                continue;
            // Ambiguous assignments must never elevate a read-only identity.
            if (match is not null)
                return new AdminApiKeyEntry { IsActive = false };
            match = entry;
        }
        return match;
    }

    public const string SectionName = "Gateway";

    /// <summary>
    /// List of configured upstream LLM providers (used for initial DB seeding).
    /// </summary>
    public List<ProviderOptions> Providers { get; set; } = [];

    /// <summary>
    /// Admin API keys used to access /admin endpoints (configured in appsettings).
    /// </summary>
    public List<AdminApiKeyEntry> AdminApiKeys { get; set; } = [];
}

public class AdminApiKeyEntry
{
    /// <summary>
    /// The API key value (e.g. "sk-admin-abc123").
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// Human-readable name / owner of this key.
    /// </summary>
    public string Name { get; set; } = string.Empty;

    public bool ReadOnly { get; set; }
    public bool IsActive { get; set; } = true;
}
