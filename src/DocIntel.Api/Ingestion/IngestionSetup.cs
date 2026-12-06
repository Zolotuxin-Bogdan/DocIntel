using System.ComponentModel.DataAnnotations;
using System.Threading.Channels;

namespace DocIntel.Api.Ingestion;

public sealed class IngestionOptions
{
    public const string SectionName = "Ingestion";
    public const long DefaultMaxFileSizeBytes = 10 * 1024 * 1024;

    [Range(1, 50L * 1024 * 1024)]
    public long MaxFileSizeBytes { get; init; } = DefaultMaxFileSizeBytes;

    /// <summary>Target chunk length in characters.</summary>
    [Range(TextChunker.MinChunkSize, 8000)]
    public int ChunkSize { get; init; } = 1000;

    /// <summary>Characters repeated between neighbouring chunks so a sentence cut at a boundary is still retrievable.</summary>
    [Range(0, 2000)]
    public int ChunkOverlap { get; init; } = 150;
}

/// <summary>
/// In-process work queue. It only wakes the worker up: the database (Status = Pending) is the source of truth,
/// and unfinished documents are re-queued on startup, so an unbounded channel cannot lose work on restart.
/// </summary>
public sealed class IngestionQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>(new UnboundedChannelOptions { SingleReader = true });

    public void Enqueue(Guid documentId)
    {
        if (!_channel.Writer.TryWrite(documentId))
        {
            throw new InvalidOperationException("Ingestion queue is closed.");
        }
    }

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

public static class IngestionSetup
{
    public static IServiceCollection AddIngestion(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<IngestionOptions>()
            .Bind(config.GetSection(IngestionOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate(o => o.ChunkOverlap < o.ChunkSize, "Ingestion:ChunkOverlap must be smaller than Ingestion:ChunkSize.")
            .ValidateOnStart();

        services.AddSingleton<IngestionQueue>();
        services.AddScoped<DocumentProcessor>();
        services.AddHostedService<IngestionWorker>();
        return services;
    }
}
