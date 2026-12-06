using DocIntel.Api.Ai;
using DocIntel.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Pgvector;

namespace DocIntel.Api.Ingestion;

/// <summary>PDF → page text → chunks → embeddings → pgvector, for a single document.</summary>
public sealed class DocumentProcessor(
    AppDbContext db,
    IEmbeddingGenerator<string, Embedding<float>> embeddingGenerator,
    IOptions<IngestionOptions> ingestionOptions,
    IOptions<AiOptions> aiOptions,
    TimeProvider time,
    ILogger<DocumentProcessor> logger)
{
    public async Task ProcessAsync(Guid documentId, CancellationToken ct)
    {
        var document = await db.Documents
            .Include(d => d.Content)
            .SingleOrDefaultAsync(d => d.Id == documentId, ct);

        if (document is null)
        {
            logger.LogInformation("Document {DocumentId} was deleted before ingestion, skipping", documentId);
            return;
        }

        // The same id can be queued twice (startup recovery + upload); finished documents are left alone.
        if (document.Status is DocumentStatus.Ready or DocumentStatus.Failed)
        {
            return;
        }

        if (document.Content is null)
        {
            await MarkFailedAsync(documentId, "File content is missing. Please upload the document again.", ct);
            return;
        }

        document.Status = DocumentStatus.Processing;
        document.Error = null;
        await db.SaveChangesAsync(ct);

        try
        {
            // A previous attempt may have crashed after writing some chunks; re-runs must not duplicate them.
            await db.DocumentChunks.Where(c => c.DocumentId == documentId).ExecuteDeleteAsync(ct);

            var pages = PdfTextExtractor.ExtractPages(document.Content.Data);
            var options = ingestionOptions.Value;
            var chunks = TextChunker.Chunk(pages, options.ChunkSize, options.ChunkOverlap);

            if (chunks.Count == 0)
            {
                throw new IngestionException("No extractable text found. Scanned PDFs need OCR, which is not supported yet.");
            }

            await AddEmbeddedChunksAsync(documentId, chunks, ct);

            document.PageCount = pages.Count;
            document.Status = DocumentStatus.Ready;
            document.ProcessedAt = time.GetUtcNow();

            // Chunks and the Ready status are saved together: a document is never Ready with half its chunks.
            await db.SaveChangesAsync(ct);

            logger.LogInformation(
                "Ingested document {DocumentId}: {PageCount} pages, {ChunkCount} chunks",
                documentId, pages.Count, chunks.Count);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Not filtered by exception type on purpose: HTTP timeouts surface as TaskCanceledException
            // without our token being cancelled, and they must fail the document, not crash the worker.
            logger.LogError(ex, "Ingestion failed for document {DocumentId}", documentId);

            var userMessage = ex is IngestionException
                ? ex.Message
                : "Processing failed because of a server error. Please try again later.";

            db.ChangeTracker.Clear(); // drop chunks added before the failure
            await MarkFailedAsync(documentId, userMessage, ct);
        }
    }

    private async Task AddEmbeddedChunksAsync(Guid documentId, IReadOnlyList<TextChunk> chunks, CancellationToken ct)
    {
        var embeddingOptions = new EmbeddingGenerationOptions { Dimensions = DocumentChunk.EmbeddingDimensions };

        foreach (var batch in chunks.Chunk(aiOptions.Value.EmbeddingBatchSize))
        {
            var embeddings = await embeddingGenerator.GenerateAsync(batch.Select(c => c.Text), embeddingOptions, ct);

            if (embeddings.Count != batch.Length)
            {
                throw new InvalidOperationException(
                    $"Embedding provider returned {embeddings.Count} vectors for {batch.Length} inputs.");
            }

            for (var i = 0; i < batch.Length; i++)
            {
                var vector = embeddings[i].Vector;

                // Fail loudly instead of corrupting the index: a provider that ignores the requested size
                // would otherwise only break later, on the first similarity query.
                if (vector.Length != DocumentChunk.EmbeddingDimensions)
                {
                    throw new InvalidOperationException(
                        $"Embedding model returned {vector.Length} dimensions, expected {DocumentChunk.EmbeddingDimensions}. " +
                        "Use a model that supports custom output dimensions or change DocumentChunk.EmbeddingDimensions and add a migration.");
                }

                db.DocumentChunks.Add(new DocumentChunk
                {
                    DocumentId = documentId,
                    ChunkIndex = batch[i].Index,
                    PageNumber = batch[i].PageNumber,
                    Text = batch[i].Text,
                    Embedding = new Vector(vector)
                });
            }
        }
    }

    private async Task MarkFailedAsync(Guid documentId, string userMessage, CancellationToken ct)
    {
        var document = await db.Documents.SingleOrDefaultAsync(d => d.Id == documentId, ct);
        if (document is null)
        {
            return; // deleted while processing
        }

        document.Status = DocumentStatus.Failed;
        document.Error = userMessage;
        document.ProcessedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }
}
