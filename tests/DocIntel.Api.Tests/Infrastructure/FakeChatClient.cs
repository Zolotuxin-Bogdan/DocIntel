using Microsoft.Extensions.AI;

namespace DocIntel.Api.Tests.Infrastructure;

/// <summary>Scripted chat model: returns <see cref="Reply"/> and records what the app sent, so tests can check the prompt.</summary>
public sealed class FakeChatClient : IChatClient
{
    private readonly Lock _gate = new();
    private readonly List<IReadOnlyList<ChatMessage>> _calls = [];

    public string Reply { get; set; } = "";

    /// <summary>When set, every call throws it (provider error).</summary>
    public Exception? Failure { get; set; }

    /// <summary>When true, calls never complete until cancelled (stuck provider).</summary>
    public bool Hang { get; set; }

    public IReadOnlyList<IReadOnlyList<ChatMessage>> Calls
    {
        get { lock (_gate) { return [.. _calls]; } }
    }

    public void Reset()
    {
        lock (_gate) { _calls.Clear(); }
        Reply = "";
        Failure = null;
        Hang = false;
    }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        lock (_gate) { _calls.Add(messages.ToList()); }

        if (Failure is not null)
        {
            throw Failure;
        }

        if (Hang)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, Reply));
    }

    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The app does not stream answers.");

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }
}
