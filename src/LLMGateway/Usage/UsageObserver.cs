using System.Text.Json;

namespace LLMGateway.Usage;

internal readonly record struct Tokens(long Input, long Output, long? Cached, long? Reasoning);
internal enum Outcome { Success, Failed, Incomplete, Cancelled }

internal sealed class UsageObserver
{
    internal const int MaxBytes = 128 * 1024;
    private readonly MemoryStream _buffer = new();
    private int _lineStart;
    private bool _firstLine = true;
    private bool _skip, _empty = true, _cr, _stream, _terminal;
    private string? _event;
    private Outcome _result;
    private long? _anthropicInput, _anthropicCache;

    public string Model { get; private set; } = "unknown";
    public Tokens? Usage { get; private set; }
    public bool Partial { get; private set; }

    public void Feed(ReadOnlySpan<byte> bytes, bool stream)
    {
        _stream = stream;
        if (!stream)
        {
            if (_skip || bytes.Length > MaxBytes - _buffer.Length)
                Partial = _skip = true;
            else
                _buffer.Write(bytes);
            return;
        }

        foreach (byte b in bytes)
        {
            if (b == '\n' && _cr)
            {
                _cr = false;
                continue;
            }
            _cr = b == '\r';
            if (_cr || b == '\n')
            {
                EndLine();
                continue;
            }
            _empty = false;
            if (_buffer.Length >= MaxBytes) Partial = _skip = true;
            if (!_skip) _buffer.WriteByte(b);
        }
    }

    // Compact data lines in place. An oversized event is discarded up to its blank line.
    private void EndLine()
    {
        if (_empty)
        {
            if (!_skip && _lineStart > 0)
                Parse(_buffer.GetBuffer().AsMemory(0, _lineStart - 1));
            _lineStart = 0;
            _event = null;
            _skip = false;
        }
        else if (!_skip)
        {
            var destination = _buffer.GetBuffer().AsSpan(_lineStart, (int)_buffer.Length - _lineStart);
            var line = _firstLine && destination.StartsWith("\uFEFF"u8) ? destination[3..] : destination;
            if (line.StartsWith("event:"u8) && line.Length <= 64)
                _event = System.Text.Encoding.UTF8.GetString(line[6..]).Trim();
            if (line.StartsWith("data:"u8))
            {
                var data = line[5..];
                if (data.StartsWith(" "u8)) data = data[1..];
                data.CopyTo(destination);
                destination[data.Length] = (byte)'\n';
                _lineStart += data.Length + 1;
            }
        }
        _buffer.SetLength(_lineStart);
        _firstLine = false;
        _empty = true;
    }

    public Outcome Finish(int status, bool cancelled, bool threw)
    {
        if (_stream)
        {
            if (!_empty) EndLine();
            EndLine();
        }
        else if (!_skip && _buffer.Length > 0)
            Parse(_buffer.GetBuffer().AsMemory(0, (int)_buffer.Length));

        if (cancelled) return Outcome.Cancelled;
        if (threw || status is < 200 or >= 300) return Outcome.Failed;
        if (_stream && !_terminal) return Outcome.Incomplete;
        return _result;
    }

    private static JsonElement Field(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string? Text(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long? Count(JsonElement obj, string key) =>
        Field(obj, key) is { ValueKind: JsonValueKind.Number } value &&
        value.TryGetInt64(out var n) && n is >= 0 and <= int.MaxValue ? n : null;

    internal static bool IsModel(string name) =>
        name.Length is > 0 and <= 80 &&
        (name.StartsWith("gpt-", StringComparison.Ordinal) ||
         name.StartsWith("claude-", StringComparison.Ordinal) ||
         name.StartsWith("codex-", StringComparison.Ordinal) ||
         name is ['o', >= '1' and <= '9', ..]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_');

    private void Parse(ReadOnlyMemory<byte> bytes)
    {
        if (_terminal || bytes.IsEmpty) return;
        if (bytes.Span.SequenceEqual("[DONE]"u8))
        {
            _terminal = true;
            return;
        }
        try
        {
            using var document = JsonDocument.Parse(bytes);
            var root = document.RootElement;
            var type = Text(root, "type") ?? _event;
            var obj = Field(root, "response");
            if (type == "message_start") obj = Field(root, "message");
            if (obj.ValueKind != JsonValueKind.Object) obj = root;
            if (Text(obj, "model") is { } model && IsModel(model)) Model = model;

            var usage = Field(obj, "usage");
            if (usage.ValueKind == JsonValueKind.Object)
                ReadUsage(usage, type is "message_start" or "message_delta" or "message" || _anthropicInput.HasValue);

            Outcome? terminal = type switch
            {
                "error" or "response.failed" => Outcome.Failed,
                "response.incomplete" => Outcome.Incomplete,
                "response.cancelled" or "response.canceled" => Outcome.Cancelled,
                "response.completed" or "message_stop" => Outcome.Success,
                _ => Text(obj, "status") switch
                {
                    "failed" => Outcome.Failed,
                    "incomplete" => Outcome.Incomplete,
                    "cancelled" or "canceled" => Outcome.Cancelled,
                    "completed" => Outcome.Success,
                    _ => Field(obj, "error").ValueKind == JsonValueKind.Object ? Outcome.Failed : null
                }
            };
            if (terminal.HasValue)
            {
                _terminal = true;
                _result = terminal.Value;
            }
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException)
        {
            Partial = true;
        }
    }

    private void ReadUsage(JsonElement u, bool anthropic)
    {
        var input = Count(u, "input_tokens") ?? Count(u, "prompt_tokens");
        var output = Count(u, "output_tokens") ?? Count(u, "completion_tokens");
        var cached = Count(Field(u, "input_tokens_details"), "cached_tokens")
                     ?? Count(Field(u, "prompt_tokens_details"), "cached_tokens");
        var reasoning = Count(Field(u, "output_tokens_details"), "reasoning_tokens")
                        ?? Count(Field(u, "completion_tokens_details"), "reasoning_tokens");
        if (anthropic)
        {
            _anthropicCache = Count(u, "cache_read_input_tokens") ?? _anthropicCache;
            cached = _anthropicCache;
            if (input.HasValue)
                _anthropicInput = input + (cached ?? 0) + (Count(u, "cache_creation_input_tokens") ?? 0);
            input = _anthropicInput;
        }
        if (input.HasValue && output.HasValue)
            Usage = new(input.Value, output.Value, cached > input ? null : cached, reasoning > output ? null : reasoning);
    }
}
