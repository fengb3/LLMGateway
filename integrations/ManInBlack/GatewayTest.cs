using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using ManInBlack.Sample;
using Microsoft.Extensions.AI;

internal static class GatewayTest
{
    private static void Verify(bool condition)
    {
        if (!condition)
            throw new Exception("Loopback assertion failed.");
    }

    internal static async Task RunAsync(string dll)
    {
        var admin = Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(dll))!,
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.ArgumentList.Add(Path.GetFullPath(dll));
        start.Environment.Clear();
        foreach (var name in new[] { "PATH", "SystemRoot", "TEMP", "TMP", "DOTNET_ROOT" })
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        start.Environment["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        start.Environment["Gateway__AdminApiKeys__0__Key"] = admin;
        start.Environment["Gateway__DatabasePath"] = "isolated.db";
        using var process = Process.Start(start)!;
        try
        {
            _ = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            const string prefix = "Now listening on: http://127.0.0.1:";
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                var index = line.IndexOf(prefix, StringComparison.Ordinal);
                if (index < 0)
                    continue;
                int port = int.Parse(line[(index + prefix.Length)..]);
                await ExerciseAsync(new Uri($"http://127.0.0.1:{port}"), admin);
                Console.WriteLine("PASS: loopback gateway, two devices, UUID retry, reported usage only.");
                return;
            }
            throw new Exception("Gateway did not start.");
        }
        finally
        {
            if (!process.HasExited)
                process.Kill();
            await process.WaitForExitAsync();
        }
    }

    private static SocketsHttpHandler LocalOnly() => new()
    {
        UseProxy = false, UseCookies = false, AllowAutoRedirect = false, ActivityHeadersPropagator = null
    };

    private static async Task ExerciseAsync(Uri origin, string admin)
    {
        using var management = new HttpClient(LocalOnly()) { BaseAddress = origin };
        management.DefaultRequestHeaders.Authorization = new("Bearer", admin);
        async Task<(int Id, string Key)> IssueAsync(string label)
        {
            using var response = await management.PostAsJsonAsync("/admin/apikeys", new { name = label });
            Verify(response.StatusCode == HttpStatusCode.Created);
            var device = await response.Content.ReadFromJsonAsync<JsonElement>();
            return (device.GetProperty("id").GetInt32(), device.GetProperty("key").GetString()!);
        }
        var a = await IssueAsync("fixture-a");
        var b = await IssueAsync("fixture-b");
        Verify(a.Id != b.Id && a.Key != b.Key);
        using var wire = new HttpClient(LocalOnly()) { BaseAddress = origin };
        using (var unauthenticated = await wire.PostAsJsonAsync("/device/usage", new { }))
            Verify(unauthenticated.StatusCode == HttpStatusCode.Unauthorized);

        var owner = new MockOwner();
        byte[]? first = null;
        int attempts = 0;
        var meter = new DeviceMeter(new("https://meter.invalid/device/usage"), a.Key,
            new Mock(async (request, ct) =>
            {
                Verify(request.Headers.Count() == 1 && request.Headers.GetValues("X-Gateway-Key").Single() == a.Key);
                Verify(request.RequestUri!.AbsoluteUri == "https://meter.invalid/device/usage");
                var bytes = await request.Content!.ReadAsByteArrayAsync(ct);
                var data = JsonSerializer.Deserialize<JsonElement>(bytes);
                Verify(data.EnumerateObject().Count() == 8 && data.GetProperty("eventId").GetGuid().Version == 4);
                first ??= bytes;
                Verify(bytes.SequenceEqual(first) && !Encoding.UTF8.GetString(bytes).Contains(owner.Secret));
                request.RequestUri = new(origin, "/device/usage");
                // Forward the original message, including its original headers, through a real socket.
                using var socket = new HttpMessageInvoker(LocalOnly());
                var accepted = await socket.SendAsync(request, ct);
                Verify(accepted.StatusCode == HttpStatusCode.Accepted);
                if (++attempts == 1)
                {
                    accepted.Dispose();
                    throw new HttpRequestException("Simulated loss after admission.");
                }
                return accepted;
            }));
        const string model = "gpt-6.1-sol";
        const string terminal = """
            data: {"type":"response.completed","response":{"usage":{"input_tokens":9,"output_tokens":5,"input_tokens_details":{"cached_tokens":2},"output_tokens_details":{"reasoning_tokens":1}}}}

            """;
        using IChatClient client = new PlanChatClient(owner, model, meter, new Mock((request, _) =>
        {
            Verify(request.Headers.Authorization?.Parameter == owner.Secret && !request.Headers.Contains("X-Gateway-Key"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(terminal + "\n\n", Encoding.UTF8, "text/event-stream")
            });
        }));
        await client.GetResponseAsync([new ChatMessage(ChatRole.User, "fixture")]);
        await meter.DisposeAsync();
        Verify(meter.Dropped == 0 && attempts == 2 && first != null);
        using var replay = new HttpRequestMessage(HttpMethod.Post, "/device/usage");
        replay.Headers.Add("X-Gateway-Key", b.Key);
        replay.Content = new ByteArrayContent(first!);
        replay.Content.Headers.ContentType = new("application/json");
        using var second = await wire.SendAsync(replay);
        Verify(second.StatusCode == HttpStatusCode.Accepted);

        var duration = JsonSerializer.Deserialize<JsonElement>(first!).GetProperty("durationMs").GetInt32();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            // The first asynchronous write creates the SQLite file before the schema commits.
            // Retry only that transient summary status within the existing ten-second deadline.
            JsonElement summary;
            try
            {
                summary = await management.GetFromJsonAsync<JsonElement>("/admin/usage/reported", deadline.Token);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                await Task.Delay(100, deadline.Token);
                continue;
            }
            Verify(summary.GetProperty("source").GetString() == "reported");
            var rows = summary.GetProperty("rows").EnumerateArray().ToArray();
            if (rows.Length < 2)
            {
                await Task.Delay(100, deadline.Token);
                continue;
            }
            Verify(rows.Length == 2);
            foreach (var id in new[] { a.Id, b.Id })
            {
                var row = rows.Single(r => r.GetProperty("deviceId").GetInt32() == id);
                Verify(row.GetProperty("requests").GetInt32() == 1 && row.GetProperty("model").GetString() == model &&
                    row.GetProperty("status").GetString() == "completed" && row.GetProperty("durationMs").GetInt32() == duration &&
                    row.GetProperty("inputTokens").GetInt32() == 9 && row.GetProperty("outputTokens").GetInt32() == 5 &&
                    row.GetProperty("cachedInputTokens").GetInt32() == 2 && row.GetProperty("reasoningTokens").GetInt32() == 1);
            }
            break;
        }
        var forwarded = await management.GetFromJsonAsync<JsonElement>("/admin/usage");
        Verify(forwarded.GetProperty("rows").GetArrayLength() == 0);
        var health = forwarded.GetProperty("health");
        foreach (var field in new[] { "pending", "dropped", "writeErrors", "batches" })
            Verify(health.GetProperty(field).GetInt64() == 0);
    }
}
