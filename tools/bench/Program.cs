using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;

const string header = "{\"model\":\"gpt-bench\",\"input\":\"";
const string footer = "\"}";
var sizes = new[] { 1024, 100_000_000, header.Length + 133_333_336 + footer.Length };
if (args is ["serve", var mode])
{
    await Server.Run(mode);
    return;
}

bool reverse = args is ["--full", "--reverse"];
bool full = reverse || args is ["--full"];
if (!full && args.Length != 0) throw new ArgumentException("Use --full [--reverse] or no arguments.");
Console.Error.WriteLine($"# {Environment.OSVersion} .NET {Environment.Version} CPU={Environment.ProcessorCount} ServerGC={System.Runtime.GCSettings.IsServerGC}");
Console.WriteLine("mode,kind,bytes,c,n,first50_ms,first95_ms,total50_ms,total95_ms,rps,MBps,startMiB,peakMiB,readB,writeB,batches,walFrames,requests,input,output" +
    (OperatingSystem.IsLinux() ? ",linuxReadBytes,linuxWriteBytes,linuxCancelledWriteBytes" : ""));
foreach (var (kind, size, concurrency) in new[]
{
    ("json", sizes[0], 1), ("json", sizes[0], 4),
    ("sse", sizes[0], 1), ("sse", sizes[0], 4),
    ("json", sizes[1], 1), ("json", sizes[2], 1),
    ("sse", sizes[1], 1), ("sse", sizes[2], 1)
})
{
    if (!full && (size > 1024 || concurrency == 1)) continue;
    int n = !full ? 132 : size == 1024 ? 1024 : 5;
    string[] paths = reverse ? ["on", "off", "direct"] : ["direct", "off", "on"];
    foreach (var path in paths)
        await Measure(path, kind, size, concurrency, n);
}
await Measure("on", "cancel", 1024, 1, 1);

static async Task Measure(string path, string kind, int bytes, int parallel, int n)
{
    using var child = Process.Start(new ProcessStartInfo("dotnet")
    {
        ArgumentList = { Assembly.GetExecutingAssembly().Location, "serve", path },
        RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false
    })!;
    async Task<string> Read() => await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60))
        ?? throw new InvalidOperationException("Server exited early");
    try
    {
        var url = new Uri(await Read());
        if (!url.IsLoopback) throw new InvalidOperationException();
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false, UseCookies = false, AllowAutoRedirect = false, MaxResponseDrainSize = 0
        }) { BaseAddress = url, Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Authorization = new("Bearer", "fake.bench");
        if (path != "direct") client.DefaultRequestHeaders.Add("X-Gateway-Key", Server.Key);
        var first = new double[n];
        var total = new double[n];
        async Task Send(int i)
        {
            var type = i < 0 ? "json" : kind;
            using var request = new HttpRequestMessage(HttpMethod.Post, "/codex/responses")
            {
                Content = new Payload(i < 0 ? 1024 : bytes)
            };
            request.Content.Headers.ContentType = new("application/json");
            request.Headers.Add("Originator", type);
            long start = Stopwatch.GetTimestamp();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var data = new byte[1024];
            int length = await stream.ReadAsync(data.AsMemory(0, 1), timeout.Token);
            if (length != 1) throw new InvalidDataException();
            if (i >= 0) first[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (type == "cancel") return; // dispose while upstream waits for RequestAborted
            int read;
            while ((read = await stream.ReadAsync(data.AsMemory(length), timeout.Token)) > 0) length += read;
            if (i >= 0) total[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (Encoding.UTF8.GetString(data, 0, length) != (type == "json" ? Server.Json : Server.Events))
                throw new InvalidDataException("Response mismatch");
        }

        for (int i = 0; i < 128; i++) await Send(-1);
        await child.StandardInput.WriteLineAsync("begin");
        if (await Read() != "ready") throw new InvalidDataException();
        long start = Stopwatch.GetTimestamp();
        await Parallel.ForAsync(0, n, new ParallelOptions { MaxDegreeOfParallelism = parallel },
            async (i, _) => await Send(i));
        double seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        await child.StandardInput.WriteLineAsync($"{kind} {n} {bytes}");
        var metrics = await Read();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        if (child.ExitCode != 0) throw new InvalidOperationException("Server failed");
        if (kind == "cancel")
        {
            Console.Error.WriteLine("# SSE abort propagated and counted once");
            return;
        }
        Array.Sort(first);
        Array.Sort(total);
        int median = (n - 1) / 2, p95 = (int)Math.Ceiling(n * .95) - 1;
        Console.WriteLine($"{path},{kind},{bytes},{parallel},{n},{first[median]:F3},{first[p95]:F3},{total[median]:F3},{total[p95]:F3},{n/seconds:F1},{bytes*n/seconds/1e6:F2},{metrics}");
    }
    finally
    {
        child.StandardInput.Close();
        if (!child.HasExited && !child.WaitForExit(5000)) child.Kill();
    }
}

sealed class Payload(int size) : HttpContent
{
    private static readonly byte[] Block = Encoding.ASCII.GetBytes(new string('A', 65536));
    protected override bool TryComputeLength(out long length)
    {
        length = size;
        return true;
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        var prefix = "{\"model\":\"gpt-bench\",\"input\":\""u8.ToArray();
        var suffix = size > 100_000_000 ? "==\"}"u8.ToArray() : "\"}"u8.ToArray();
        await stream.WriteAsync(prefix);
        for (int left = size - prefix.Length - suffix.Length; left > 0; left -= Block.Length)
            await stream.WriteAsync(Block.AsMemory(0, Math.Min(left, Block.Length)));
        await stream.WriteAsync(suffix);
    }
}
