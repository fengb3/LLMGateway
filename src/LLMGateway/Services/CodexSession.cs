using System.Buffers;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Configuration;

namespace LLMGateway.Services;

// Only the restricted host socket sees the CLI's login state. The socket cannot select
// a destination or provide arbitrary headers. No database, HttpContext or token cache.
internal static class CodexSession
{
    private const int Limit = 24 * 1024;

    internal static async Task<bool> AuthorizeAsync(string path, HttpRequestMessage request, CancellationToken cancel)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var buffer = ArrayPool<byte>.Shared.Rent(Limit);
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token);
            using var stream = new NetworkStream(socket);
            await stream.WriteAsync("session\n"u8.ToArray(), timeout.Token);
            int used = 0, count;
            while (used < Limit &&
                (count = await stream.ReadAsync(buffer.AsMemory(used, Limit - used), timeout.Token)) > 0)
                used += count;
            if (used == 0 || used >= Limit) return false;
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, used));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("access", out var credential) || credential.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("account", out var account) || account.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("expires", out var expires) || expires.ValueKind != JsonValueKind.Number ||
                !expires.TryGetInt64(out var exp) || exp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 5)
                return false;
            var token = credential.GetString()!;
            var id = account.GetString()!;
            if (!GatewayOptions.ValidToken(token) || token.StartsWith("sk-", StringComparison.OrdinalIgnoreCase) ||
                !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_') ||
                id.Length is < 1 or > 256 || !id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return false;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("ChatGPT-Account-ID", id);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException
            or ArgumentException or JsonException or NotSupportedException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer.AsSpan(0, Limit));
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    internal static async Task InvalidateAsync(string path, HttpRequestMessage request, CancellationToken cancel)
    {
        if (request.Headers.Authorization?.Parameter is not { } token) return;
        // A late 401 for an old request cannot invalidate a newer session.
        var stamp = Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromSeconds(1));
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), timeout.Token);
            using var stream = new NetworkStream(socket);
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"rejected {stamp}\n"), timeout.Token);
        }
        catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException
            or ArgumentException or NotSupportedException or UnauthorizedAccessException)
        {
            // The client still receives a generic 503.
        }
    }
}
