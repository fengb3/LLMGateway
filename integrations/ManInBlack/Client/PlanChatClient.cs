using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace ManInBlack.Sample;

/// <summary>Single foreground turn in the connected local application. The host owns the meter.</summary>
public sealed class PlanChatClient : IChatClient
{
    private readonly PlanClient plan;
    private readonly string model;

    public PlanChatClient(IOwnerSession owner, string model, DeviceMeter? meter = null)
        : this(owner, model, meter, null) { }

    internal PlanChatClient(IOwnerSession owner, string model, DeviceMeter? meter, HttpMessageHandler? mock)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        this.model = model;
        plan = new(owner, meter, mock);
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey == null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() => plan.Dispose();

    public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages,
        ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var turn = Parse(messages, options);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var chunks = Channel.CreateBounded<string>(8);
        async Task<Result> ProduceAsync()
        {
            try
            {
                return await plan.StreamAsync(turn, delta => chunks.Writer.WriteAsync(delta, stop.Token), stop.Token);
            }
            finally { chunks.Writer.TryComplete(); }
        }

        var producer = ProduceAsync();
        try
        {
            await foreach (var delta in chunks.Reader.ReadAllAsync(stop.Token))
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return new ChatResponseUpdate(ChatRole.Assistant, delta) { ModelId = model };
            }
            var result = await producer;
            if (result.Status == "cancelled")
                throw new OperationCanceledException("Response cancelled.");
            if (result.Status != "completed")
                throw new InvalidOperationException(result.Paused ? "Plan paused." : $"Response {result.Status}.");

            var usage = result.Usage;
            yield return new ChatResponseUpdate
            {
                ModelId = model,
                Role = ChatRole.Assistant,
                FinishReason = ChatFinishReason.Stop,
                Contents = [new UsageContent(new UsageDetails
                {
                    InputTokenCount = usage.Input, OutputTokenCount = usage.Output,
                    TotalTokenCount = (long?)usage.Input + usage.Output,
                    CachedInputTokenCount = usage.Cached, ReasoningTokenCount = usage.Reasoning
                })]
            };
        }
        finally
        {
            await stop.CancelAsync();
            // Breaking enumeration must release a producer blocked by backpressure.
            try { await producer; }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private Turn Parse(IEnumerable<ChatMessage> messages, ChatOptions? options)
    {
        if (options is not null && (options.GetType() != typeof(ChatOptions) ||
            options.ModelId != null && options.ModelId != model ||
            options.ConversationId != null || options.Instructions != null || options.Temperature != null ||
            options.MaxOutputTokens != null || options.TopP != null || options.TopK != null ||
            options.FrequencyPenalty != null || options.PresencePenalty != null || options.Seed != null ||
            options.Reasoning != null || options.ResponseFormat != null || options.StopSequences != null ||
            options.AllowMultipleToolCalls != null || options.ToolMode != null || options.Tools != null ||
#pragma warning disable MEAI001 // Reject both experimental options rather than silently ignoring them.
            options.AllowBackgroundResponses != null || options.ContinuationToken != null ||
#pragma warning restore MEAI001
            options.RawRepresentationFactory != null || options.AdditionalProperties != null))
            throw new NotSupportedException("Only the configured model and default options are supported.");

        var batch = messages.Take(2).ToArray();
        if (batch.Length != 1 || batch[0].Role != ChatRole.User || batch[0].AuthorName != null ||
            batch[0].AdditionalProperties != null || batch[0].RawRepresentation != null)
            throw new NotSupportedException("Expected one local user message.");
        var parts = batch[0].Contents;
        if (parts.Count is < 1 or > 2 || parts[0] is not TextContent text || string.IsNullOrWhiteSpace(text.Text))
            throw new NotSupportedException("Expected text and optionally one inline PNG.");
        if (parts.Count == 1)
            return new(model, text.Text);
        if (parts[1] is not DataContent data || data.MediaType != "image/png" || data.Data.IsEmpty)
            throw new NotSupportedException("Expected inline PNG.");
        return new(model, text.Text, data.Data.ToArray());
    }
}
