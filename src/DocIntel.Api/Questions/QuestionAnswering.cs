using System.ClientModel;
using System.ComponentModel.DataAnnotations;
using DocIntel.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace DocIntel.Api.Questions;

public sealed class QaOptions
{
    public const string SectionName = "Qa";

    /// <summary>Chunks passed to the model as sources. More gives better recall but a longer, costlier prompt.</summary>
    [Range(1, 20)]
    public int TopK { get; init; } = 6;

    /// <summary>Whole-request deadline for the AI calls (including SDK retries): someone is waiting for the answer.</summary>
    [Range(5, 300)]
    public int TimeoutSeconds { get; init; } = 45;
}

public sealed record Answer(string Text, IReadOnlyList<Source> CitedSources);

/// <summary>The AI provider failed or timed out; the request may succeed if retried later.</summary>
public sealed class AiUnavailableException(Exception inner)
    : Exception("The AI provider is unavailable.", inner);

/// <summary>Retrieval-augmented answering: question → embedding → nearest chunks → grounded answer with citations.</summary>
public sealed class QuestionAnswering(
    AppDbContext db,
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IChatClient chatClient,
    IOptions<QaOptions> options,
    ILogger<QuestionAnswering> logger)
{
    /// <param name="documentIds">Restrict the search to these documents; null searches all of the owner's documents.</param>
    public async Task<Answer> AskAsync(Guid ownerId, string question, IReadOnlyCollection<Guid>? documentIds, CancellationToken ct)
    {
        // Skip the paid calls entirely when there is nothing to search.
        var hasReadyDocuments = await ReadyDocuments(ownerId, documentIds).AnyAsync(ct);
        if (!hasReadyDocuments)
        {
            return new Answer(AnswerPrompt.NotFoundAnswer, []);
        }

        // Provider calls get their own deadline; hitting it is reported as "AI unavailable", not as a client abort.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(options.Value.TimeoutSeconds));

        var queryVector = await EmbedAsync(question, deadline.Token, ct);
        var sources = await RetrieveAsync(ownerId, documentIds, queryVector, ct);
        if (sources.Count == 0)
        {
            return new Answer(AnswerPrompt.NotFoundAnswer, []);
        }

        var response = await CallAiAsync(
            () => chatClient.GetResponseAsync(
                AnswerPrompt.Build(question, sources), new ChatOptions { Temperature = 0 }, deadline.Token),
            ct);

        var text = response.Text.Trim();
        var cited = AnswerPrompt.ParseCitedNumbers(text, sources.Count)
            .Select(n => sources[n - 1])
            .ToList();

        logger.LogInformation(
            "Answered a question for user {UserId}: {SourceCount} sources retrieved, {CitedCount} cited",
            ownerId, sources.Count, cited.Count);

        return new Answer(text.Length == 0 ? AnswerPrompt.NotFoundAnswer : text, cited);
    }

    private async Task<Vector> EmbedAsync(string question, CancellationToken aiDeadline, CancellationToken ct)
    {
        // Same model and size as ingestion, otherwise distances between question and chunks are meaningless.
        var embeddings = await CallAiAsync(
            () => embeddingGenerator.GenerateAsync(
                [question],
                new EmbeddingGenerationOptions { Dimensions = DocumentChunk.EmbeddingDimensions },
                aiDeadline),
            ct);

        var vector = embeddings[0].Vector;
        if (vector.Length != DocumentChunk.EmbeddingDimensions)
        {
            throw new InvalidOperationException(
                $"Embedding model returned {vector.Length} dimensions, expected {DocumentChunk.EmbeddingDimensions}.");
        }

        return new Vector(vector);
    }

    private async Task<IReadOnlyList<Source>> RetrieveAsync(
        Guid ownerId, IReadOnlyCollection<Guid>? documentIds, Vector queryVector, CancellationToken ct)
    {
        // Owner filter and vector ordering run in one SQL query, so another user's chunks are never even read.
        var rows = await (
                from chunk in db.DocumentChunks
                join document in ReadyDocuments(ownerId, documentIds) on chunk.DocumentId equals document.Id
                orderby chunk.Embedding.CosineDistance(queryVector)
                select new { document.Id, document.FileName, chunk.PageNumber, chunk.Text })
            .Take(options.Value.TopK)
            .ToListAsync(ct);

        return rows.Select((r, i) => new Source(i + 1, r.Id, r.FileName, r.PageNumber, r.Text)).ToList();
    }

    private IQueryable<Document> ReadyDocuments(Guid ownerId, IReadOnlyCollection<Guid>? documentIds)
    {
        var query = db.Documents.AsNoTracking().Where(d => d.OwnerId == ownerId && d.Status == DocumentStatus.Ready);
        return documentIds is null ? query : query.Where(d => documentIds.Contains(d.Id));
    }

    /// <param name="ct">The caller's token: a cancellation caused by it is a client abort, not a provider failure.</param>
    private async Task<T> CallAiAsync<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try
        {
            return await call();
        }
        catch (Exception ex) when (IsProviderFailure(ex, ct))
        {
            logger.LogWarning(ex, "AI provider call failed");
            throw new AiUnavailableException(ex);
        }
    }

    // Provider errors (429, 5xx), network errors and timeouts — including the AggregateException the SDK throws
    // when all retries failed. Anything else is a bug and should stay a 500.
    private static bool IsProviderFailure(Exception ex, CancellationToken ct) => ex switch
    {
        ClientResultException or HttpRequestException => true,
        OperationCanceledException => !ct.IsCancellationRequested,
        AggregateException aggregate => aggregate.InnerExceptions.All(inner => IsProviderFailure(inner, ct)),
        _ => false
    };
}

public static class QuestionsSetup
{
    public static IServiceCollection AddQuestionAnswering(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<QaOptions>()
            .Bind(config.GetSection(QaOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddScoped<QuestionAnswering>();
        return services;
    }
}
