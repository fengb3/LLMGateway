using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Data;
using LLMGateway.Data.Repositories;
using LLMGateway.Endpoints;
using LLMGateway.Middleware;
using LLMGateway.Services;
using LLMGateway.Usage;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

static class Server
{
    public const string Key = "sk-gw-fake-bench";
    public const string Json = """{"model":"gpt-bench","status":"completed","usage":{"input_tokens":7,"output_tokens":3}}""";
    private const string Delta = "data: {\"type\":\"response.output_text.delta\",\"delta\":\"x\"}\n\n";
    private const string End = "data: {\"type\":\"response.completed\",\"response\":" + Json + "}\n\n";
    public const string Events = Delta + End;

    private sealed class Local(Uri target) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (!target.IsLoopback || request.RequestUri?.AbsoluteUri != "https://chatgpt.com/backend-api/codex/responses")
                throw new InvalidOperationException();
            request.RequestUri = new Uri(target, "/codex/responses");
            return base.SendAsync(request, token);
        }
    }

    public static async Task Run(string mode)
    {
        var root = Directory.CreateTempSubdirectory("gw-bench-");
        try { await Serve(mode, root.FullName); }
        finally
        {
            SqliteConnection.ClearAllPools();
            root.Delete(true);
        }
    }

    private static async Task Serve(string mode, string root)
    {
        WebApplicationBuilder Builder()
        {
            var builder = WebApplication.CreateEmptyBuilder(new() { ContentRootPath = root });
            builder.WebHost.UseKestrelCore().ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0)).UseSockets();
            builder.Services.AddRouting();
            return builder;
        }
        long received = 0, calls = 0;
        var aborted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = Builder();
        fake.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 200 * 1024 * 1024);
        await using var upstream = fake.Build();
        upstream.MapPost("/codex/responses", async (HttpContext ctx) =>
        {
            if (ctx.Request.Headers.ContainsKey("X-Gateway-Key") || ctx.Request.Headers.Authorization != "Bearer fake.bench")
                throw new InvalidDataException();
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            long bytes = 0;
            try
            {
                int read;
                while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0) bytes += read;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            if (bytes != ctx.Request.ContentLength) throw new InvalidDataException();
            Interlocked.Add(ref received, bytes);
            Interlocked.Increment(ref calls);
            string kind = ctx.Request.Headers["Originator"].ToString();
            if (kind == "json")
            {
                ctx.Response.ContentType = "application/json";
                await ctx.Response.WriteAsync(Json);
                return;
            }
            ctx.Response.ContentType = "text/event-stream";
            await ctx.Response.WriteAsync(Delta);
            await ctx.Response.Body.FlushAsync();
            if (kind == "cancel")
            {
                using var registration = ctx.RequestAborted.Register(() => aborted.TrySetResult());
                await aborted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return;
            }
            await Task.Yield();
            await ctx.Response.WriteAsync(End);
        });
        await upstream.StartAsync();
        var local = new Uri(upstream.Urls.Single());
        var target = local;
        string dbPath = Path.Combine(root, "gateway.db");
        var builder = Builder();
        builder.Services.AddDbContext<AppDbContext>(o => o.UseSqlite(new SqliteConnectionStringBuilder { DataSource = dbPath }.ToString()));
        builder.Services.AddScoped<IApiKeyRepository, SqliteApiKeyRepository>();
        builder.Services.AddCodexRelay();
        builder.Services.AddHttpClient<CodexRelay>().AddHttpMessageHandler(() => new Local(local));
        if (mode == "on")
        {
            builder.Services.AddSingleton(sp => new UsageStore(dbPath, sp.GetRequiredService<ILogger<UsageStore>>()));
            builder.Services.AddHostedService(sp => sp.GetRequiredService<UsageStore>());
        }
        await using var gateway = builder.Build();
        if (mode != "direct")
        {
            using var scope = gateway.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.MigrateAsync();
            db.ApiKeys.Add(new() { KeyHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Key))), KeyPrefix = "fake", Name = "bench" });
            await db.SaveChangesAsync();
            gateway.UseMiddleware<ApiKeyMiddleware>();
            if (mode == "on") gateway.UseMiddleware<UsageMiddleware>();
            gateway.MapCodexEndpoints();
            await gateway.StartAsync();
            target = new Uri(gateway.Urls.Single());
        }
        var store = gateway.Services.GetService<UsageStore>();
        long Health(string key) => JsonSerializer.SerializeToElement(store!.Health).GetProperty(key).GetInt64();
        int Checkpoint(string action)
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(root, "usage.sqlite"), Pooling = false }.ToString());
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = $"PRAGMA wal_checkpoint({action})";
            using var reader = command.ExecuteReader();
            if (!reader.Read() || reader.GetInt32(0) != 0) throw new InvalidDataException();
            return reader.GetInt32(1);
        }
        Console.WriteLine(target);
        if (Console.ReadLine() != "begin") return;
        long baseline = 0;
        if (store != null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (Health("pending") != 0 || Health("batches") == 0) await Task.Delay(10, timeout.Token);
            baseline = Health("batches");
            if (Checkpoint("TRUNCATE") != 0) throw new InvalidDataException("WAL not empty");
        }
        using var process = Process.GetCurrentProcess();
        double start = process.WorkingSet64 / 1048576d;
        var before = Io();
        Console.WriteLine("ready");
        if (Console.ReadLine()?.Split(' ') is not [var kind, var count, var size]) return;
        int n = int.Parse(count);
        bool cancel = kind == "cancel";
        if (cancel) await aborted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        if (mode != "direct") await gateway.StopAsync();
        // Include graceful flush. Keep validation and explicit checkpoint outside the IO window.
        var after = Io();
        process.Refresh();
        double peak = process.PeakWorkingSet64 / 1048576d;
        if (calls != 128 + n || received != 128 * 1024 + n * long.Parse(size)) throw new InvalidDataException("Upload mismatch");
        long batches = 0, frames = 0, requests = 0, input = 0, output = 0;
        if (store != null)
        {
            frames = Checkpoint("PASSIVE");
            batches = Health("batches") - baseline;
            var rows = store.Query(DateOnly.MinValue, DateOnly.MaxValue, 1, null, "device", 10, 0).Single();
            long Value(string key) => (long)rows[key]!;
            requests = Value("requests") - 128;
            input = Value("inputTokens") - 128 * 7;
            output = Value("outputTokens") - 128 * 3;
            int success = cancel ? 0 : n;
            if (requests != n || input != success * 7 || output != success * 3 ||
                Value("success") != 128 + success || Value("cancelled") != n - success ||
                Health("pending") + Health("dropped") + Health("writeErrors") != 0 ||
                batches < 1 || (n >= 128 && batches >= n) || frames < 1)
                throw new InvalidDataException(JsonSerializer.Serialize(new { rows, store.Health }));
        }
        string linux = OperatingSystem.IsLinux()
            ? $",{after.StorageRead-before.StorageRead},{after.StorageWrite-before.StorageWrite},{after.Cancelled-before.Cancelled}"
            : "";
        Console.WriteLine($"{start:F1},{peak:F1},{after.Read-before.Read},{after.Write-before.Write},{batches},{frames},{requests},{input},{output}{linux}");
        await upstream.StopAsync();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Counters
    {
        // The first six fields match Windows IO_COUNTERS. The remaining fields are Linux-only.
        public ulong Reads, Writes, Others, Read, Write, Other;
        public ulong StorageRead, StorageWrite, Cancelled;
    }
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(IntPtr handle, out Counters counters);
    private static Counters Io()
    {
        if (OperatingSystem.IsWindows())
        {
            if (!GetProcessIoCounters(new IntPtr(-1), out var counters)) throw new System.ComponentModel.Win32Exception();
            return counters;
        }
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException();
        var fields = File.ReadLines("/proc/self/io").Select(line => line.Split(": ")).ToDictionary(x => x[0], x => ulong.Parse(x[1]));
        return new Counters
        {
            Read = fields["rchar"], Write = fields["wchar"],
            StorageRead = fields["read_bytes"], StorageWrite = fields["write_bytes"],
            Cancelled = fields["cancelled_write_bytes"]
        };
    }
}
