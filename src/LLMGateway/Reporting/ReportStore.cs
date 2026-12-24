using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Reporting;

internal sealed class ReportStore(string path) : IHostedService
{
    internal const int Capacity = 1024;
    internal const int BatchSize = 128;
    internal const int WindowSeconds = 7 * 86400;
    private const int SummaryLimit = 500;
    private readonly Channel<Report> _queue = Channel.CreateBounded<Report>(
        new BoundedChannelOptions(Capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? _worker;
    private volatile bool _unavailable;
    internal bool IsUnavailable => _unavailable;

    internal bool Enqueue(Report report) => !_unavailable && _queue.Writer.TryWrite(report);

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _worker = Task.Run(DrainAsync);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _queue.Writer.TryComplete();
        _stopping.TrySetResult();
        if (_worker is not null)
            await _worker.WaitAsync(cancellationToken);
    }

    private SqliteConnection Open(SqliteOpenMode mode)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = mode, Pooling = false, DefaultTimeout = 1
        }.ToString());
        db.Open();
        return db;
    }

    private async Task DrainAsync()
    {
        var batch = new List<Report>(BatchSize);
        while (await _queue.Reader.WaitToReadAsync())
        {
            if (_queue.Reader.Count < BatchSize && !_stopping.Task.IsCompleted)
                await Task.WhenAny(Task.Delay(250), _stopping.Task);
            while (batch.Count < BatchSize && _queue.Reader.TryRead(out var report))
                batch.Add(report);
            while (true)
            {
                try
                {
                    Write(batch);
                    _unavailable = false;
                    batch.Clear();
                    break;
                }
                catch (SqliteException)
                {
                    // Keep this bounded batch and apply backpressure until storage recovers.
                    _unavailable = true;
                    if (_stopping.Task.IsCompleted)
                        return;
                    await Task.WhenAny(Task.Delay(1000), _stopping.Task);
                }
            }
        }
    }

    private void Write(List<Report> batch)
    {
        using var db = Open(SqliteOpenMode.ReadWriteCreate);
        using var tx = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS Reports (
                Id INTEGER PRIMARY KEY, Device INTEGER NOT NULL, Event BLOB NOT NULL,
                Received INTEGER NOT NULL, Model TEXT NOT NULL, Status TEXT NOT NULL,
                Duration INTEGER NOT NULL, Input INTEGER, Output INTEGER, Cached INTEGER, Reasoning INTEGER,
                UNIQUE(Device, Event)
            );
            CREATE INDEX IF NOT EXISTS IX_Reports_Received ON Reports(Received);
            """;
        command.ExecuteNonQuery();
        command.CommandText = """
            INSERT OR REPLACE INTO Reports(Device, Event, Received, Model, Status, Duration, Input, Output, Cached, Reasoning)
            SELECT $device, $event, $received, $model, $status, $duration, $input, $output, $cached, $reasoning
            WHERE NOT EXISTS (SELECT 1 FROM Reports WHERE Device=$device AND Event=$event AND Received > $cutoff)
            """;
        var device = command.Parameters.Add("$device", SqliteType.Integer);
        var id = command.Parameters.Add("$event", SqliteType.Blob);
        var received = command.Parameters.Add("$received", SqliteType.Integer);
        var model = command.Parameters.Add("$model", SqliteType.Text);
        var status = command.Parameters.Add("$status", SqliteType.Text);
        var duration = command.Parameters.Add("$duration", SqliteType.Integer);
        var input = command.Parameters.Add("$input", SqliteType.Integer);
        var output = command.Parameters.Add("$output", SqliteType.Integer);
        var cached = command.Parameters.Add("$cached", SqliteType.Integer);
        var reasoning = command.Parameters.Add("$reasoning", SqliteType.Integer);
        var cutoff = command.Parameters.Add("$cutoff", SqliteType.Integer);
        command.Prepare();
        foreach (var report in batch)
        {
            device.Value = report.DeviceId;
            id.Value = report.EventId.ToByteArray();
            received.Value = report.Received;
            model.Value = report.Model;
            status.Value = report.Status;
            duration.Value = report.DurationMs;
            input.Value = (object?)report.Input ?? DBNull.Value;
            output.Value = (object?)report.Output ?? DBNull.Value;
            cached.Value = (object?)report.Cached ?? DBNull.Value;
            reasoning.Value = (object?)report.Reasoning ?? DBNull.Value;
            cutoff.Value = report.Received - WindowSeconds;
            command.ExecuteNonQuery();
        }

        command.Parameters.Clear();
        command.CommandText = """
            DELETE FROM Reports WHERE Id <= (SELECT MAX(Id) - 100000 FROM Reports);
            DELETE FROM Reports WHERE Id IN (
                SELECT Id FROM Reports WHERE Received <= $expired ORDER BY Received LIMIT 128
            );
            """;
        command.Parameters.AddWithValue("$expired", DateTimeOffset.UtcNow.ToUnixTimeSeconds() - WindowSeconds);
        command.ExecuteNonQuery();
        tx.Commit();
    }

    internal ReportSummary Summary()
    {
        var rows = new List<ReportRow>();
        if (!File.Exists(path))
            return new("reported", false, rows);

        using var db = Open(SqliteOpenMode.ReadOnly);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT date(Received, 'unixepoch') AS DayUtc, Device, Model, Status, count(*), sum(Duration),
                   sum(Input), sum(Output), sum(Cached), sum(Reasoning)
            FROM Reports WHERE Received > $cutoff
            GROUP BY DayUtc, Device, Model, Status
            ORDER BY DayUtc DESC, Device, Model, Status LIMIT $limit
            """;
        command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.ToUnixTimeSeconds() - WindowSeconds);
        command.Parameters.AddWithValue("$limit", SummaryLimit + 1);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (rows.Count == SummaryLimit)
                return new("reported", true, rows);
            rows.Add(new ReportRow(reader.GetString(0), reader.GetInt32(1), reader.GetString(2),
                reader.GetString(3), reader.GetInt64(4), reader.GetInt64(5), Sum(6), Sum(7), Sum(8), Sum(9)));
        }
        return new("reported", false, rows);

        long? Sum(int index) => reader.IsDBNull(index) ? null : reader.GetInt64(index);
    }
}
