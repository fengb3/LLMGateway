using Microsoft.Data.Sqlite;

namespace LLMGateway.Usage;

internal readonly record struct Bucket(string Day, int Device, string Model);

internal sealed class UsageStore(string databasePath, ILogger<UsageStore> logger) : BackgroundService
{
    private static readonly string[] Columns =
    [
        "requests", "success", "failed", "incomplete", "cancelled", "durationMs",
        "unknown", "inputTokens", "outputTokens", "cachedTokens", "reasoningTokens",
        "unknownCached", "unknownReasoning", "partial"
    ];
    internal const int Threshold = 128;
    private const int Capacity = 4096;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _signal = new(0, 1);
    private Dictionary<Bucket, long[]> _pending = [];
    private int _queued, _writing;
    private long _dropped, _errors, _batches;
    private FileStream? _lease;
    private SqliteConnection? _anchor;
    private readonly string _path = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(databasePath))!, "usage.sqlite");

    internal object Health
    {
        get
        {
            lock (_gate)
                return new { pending = _queued + _writing, dropped = _dropped, writeErrors = _errors, batches = _batches };
        }
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (string.Equals(_path, Path.GetFullPath(databasePath), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Gateway and usage databases must have distinct paths.");
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        _lease = new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // Keep WAL open across batches to avoid a checkpoint on every last close.
            _anchor = Open();
            using var cmd = _anchor.CreateCommand();
            cmd.CommandText = $"""
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS daily (
                    day TEXT NOT NULL, device INTEGER NOT NULL, model TEXT NOT NULL,
                    {string.Join(", ", Columns.Select(c => c + " INTEGER NOT NULL"))},
                    PRIMARY KEY(day,device,model)
                ) WITHOUT ROWID;
                CREATE TABLE IF NOT EXISTS checkpoint (id INTEGER PRIMARY KEY, batch TEXT NOT NULL);
                """;
            cmd.ExecuteNonQuery();
            return base.StartAsync(cancellationToken);
        }
        catch
        {
            _anchor?.Dispose();
            _lease.Dispose();
            throw;
        }
    }

    private SqliteConnection Open(bool readOnly = false)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _path, Pooling = false, DefaultTimeout = 1,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWriteCreate
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    internal void Record(Bucket key, Outcome outcome, long elapsed, Tokens? usage, bool partial)
    {
        lock (_gate)
        {
            if (_queued >= Capacity)
            {
                _dropped++;
                return;
            }
            if (!_pending.TryGetValue(key, out var row))
                _pending.Add(key, row = new long[Columns.Length]);
            row[0]++;
            row[1 + (int)outcome]++;
            row[5] += elapsed;
            if (usage is { } tokens)
            {
                row[7] += tokens.Input;
                row[8] += tokens.Output;
                row[9] += tokens.Cached ?? 0;
                row[10] += tokens.Reasoning ?? 0;
            }
            else row[6]++;
            if (usage?.Cached is null) row[11]++;
            if (usage?.Reasoning is null) row[12]++;
            if (partial) row[13]++;
            if (++_queued == Threshold && _signal.CurrentCount == 0) _signal.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _signal.WaitAsync(TimeSpan.FromSeconds(10), stoppingToken);
                await FlushAsync();
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // BackgroundService can be cancelled before ExecuteAsync is even entered.
        await base.StopAsync(cancellationToken);
        if (ExecuteTask?.IsCompleted == true) await FlushAsync();
    }

    private async Task FlushAsync()
    {
        Dictionary<Bucket, long[]> rows;
        lock (_gate)
        {
            if (_queued == 0) return;
            rows = _pending;
            _pending = [];
            _writing = _queued;
            _queued = 0;
        }

        var batch = Guid.NewGuid().ToString("N");
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                Persist(rows, batch);
                lock (_gate)
                {
                    _batches++;
                    _writing = 0;
                }
                return;
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                lock (_gate) _errors++;
                logger.LogWarning("Usage write attempt {Attempt} failed ({Kind})", attempt, ex.GetType().Name);
                if (attempt < 3) await Task.Delay(200 * attempt);
            }
        }
        lock (_gate)
        {
            _dropped += _writing;
            logger.LogError("Usage batch unconfirmed after retries, discarding {Count} requests", _writing);
            _writing = 0;
        }
    }

    // One writer, one outstanding batch. A committed marker covers an ambiguous Commit failure.
    internal void Persist(Dictionary<Bucket, long[]> rows, string batch)
    {
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO checkpoint VALUES (1, $batch)
            ON CONFLICT(id) DO UPDATE SET batch=excluded.batch WHERE batch<>excluded.batch;
            """;
        cmd.Parameters.AddWithValue("$batch", batch);
        if (cmd.ExecuteNonQuery() == 0) return;

        cmd.Parameters.Clear();
        cmd.CommandText = $"""
            INSERT INTO daily VALUES ($day,$device,$model,{string.Join(",", Columns.Select(c => "$" + c))})
            ON CONFLICT(day,device,model) DO UPDATE SET
            {string.Join(",", Columns.Select(c => $"{c}={c}+excluded.{c}"))};
            """;
        cmd.Parameters.Add("$day", SqliteType.Text);
        cmd.Parameters.Add("$device", SqliteType.Integer);
        cmd.Parameters.Add("$model", SqliteType.Text);
        foreach (var column in Columns) cmd.Parameters.Add("$" + column, SqliteType.Integer);
        foreach (var (key, row) in rows)
        {
            cmd.Parameters[0].Value = key.Day;
            cmd.Parameters[1].Value = key.Device;
            cmd.Parameters[2].Value = key.Model;
            for (var i = 0; i < Columns.Length; i++) cmd.Parameters[i + 3].Value = row[i];
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    internal List<Dictionary<string, object?>> Query(DateOnly from, DateOnly to, int? deviceId,
        string? model, string groupBy, int limit, int offset)
    {
        var keys = groupBy switch
        {
            "device" => new[] { "device" },
            "model" => ["model"],
            "device,model" => ["device", "model"],
            _ => ["day", "device", "model"]
        };
        var groups = string.Join(",", keys);
        using var db = Open(true);
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT {groups},{string.Join(",", Columns.Select(c => $"sum({c})"))}
            FROM daily WHERE day >= $from AND day <= $to
            AND ($device IS NULL OR device=$device) AND ($model IS NULL OR model=$model)
            GROUP BY {groups} ORDER BY {groups} LIMIT $limit OFFSET $offset;
            """;
        cmd.Parameters.AddWithValue("$from", from.ToString("O"));
        cmd.Parameters.AddWithValue("$to", to.ToString("O"));
        cmd.Parameters.AddWithValue("$device", (object?)deviceId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$model", (object?)model ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$limit", limit);
        cmd.Parameters.AddWithValue("$offset", offset);
        using var reader = cmd.ExecuteReader();
        var result = new List<Dictionary<string, object?>>();
        while (reader.Read())
        {
            var row = new Dictionary<string, object?>();
            for (int i = 0; i < keys.Length; i++)
                row[keys[i] == "device" ? "deviceId" : keys[i]] = reader.GetValue(i);
            for (int i = 0; i < Columns.Length; i++)
                row[Columns[i]] = reader.GetInt64(keys.Length + i);
            if (Equals(row["requests"], row["unknown"])) row["inputTokens"] = row["outputTokens"] = null;
            if (Equals(row["requests"], row["unknownCached"])) row["cachedTokens"] = null;
            if (Equals(row["requests"], row["unknownReasoning"])) row["reasoningTokens"] = null;
            result.Add(row);
        }
        return result;
    }

    public override void Dispose()
    {
        base.Dispose();
        _anchor?.Dispose();
        _lease?.Dispose();
    }
}
