using Pgvector;

namespace DocIntel.Api.Data;

public sealed class AppUser
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>External identity provider: "google", "microsoft" or "dev".</summary>
    public required string Provider { get; init; }

    /// <summary>The user's id at the provider (the NameIdentifier claim).</summary>
    public required string ProviderKey { get; init; }

    // Microsoft personal accounts may not expose an email, so it stays optional.
    public string? Email { get; set; }
    public string? DisplayName { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
}

public enum DocumentStatus
{
    Pending,
    Processing,
    Ready,
    Failed
}

public sealed class Document
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid OwnerId { get; init; }
    public required string FileName { get; init; }
    public required long SizeBytes { get; init; }

    /// <summary>SHA-256 of the file, hex. Used to make uploads idempotent per owner.</summary>
    public required string ContentHash { get; init; }

    public DocumentStatus Status { get; set; } = DocumentStatus.Pending;

    /// <summary>User-facing failure reason. Never holds raw exception text.</summary>
    public string? Error { get; set; }

    public int? PageCount { get; set; }
    public DateTimeOffset UploadedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ProcessedAt { get; set; }

    public DocumentContent? Content { get; set; }
    public List<DocumentChunk> Chunks { get; init; } = [];
}

/// <summary>
/// File bytes live in their own table so that listing and status queries never load them.
/// Postgres is good enough for a 10 MB limit and keeps the demo to a single dependency;
/// move to blob storage before raising the limit.
/// </summary>
public sealed class DocumentContent
{
    public required Guid DocumentId { get; init; }
    public required byte[] Data { get; init; }
}

public sealed class DocumentChunk
{
    // Fixed at compile time on purpose: the vector(N) column and its HNSW index come from the migration.
    // Changing it means a new migration plus re-embedding every chunk, so it must not be a config value.
    public const int EmbeddingDimensions = 768;

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required Guid DocumentId { get; init; }

    /// <summary>Position of the chunk within the whole document, starting at 0.</summary>
    public required int ChunkIndex { get; init; }

    /// <summary>1-based page number. Chunks never span pages, so answers can cite a single page.</summary>
    public required int PageNumber { get; init; }

    public required string Text { get; init; }
    public required Vector Embedding { get; init; }
}
