using DocIntel.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Ingestion;

/// <summary>
/// Processes documents one at a time. Sequential on purpose: free-tier embedding APIs have low
/// requests-per-minute limits, and parallelism would mostly buy 429 responses.
/// </summary>
public sealed class IngestionWorker(
    IngestionQueue queue,
    IServiceScopeFactory scopeFactory,
    ILogger<IngestionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RequeueUnfinishedAsync(stoppingToken);

        await foreach (var documentId in queue.ReadAllAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<DocumentProcessor>();
                await processor.ProcessAsync(documentId, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                // Shutdown mid-document: it stays Processing and is picked up again on the next start.
                break;
            }
            catch (Exception ex)
            {
                // DocumentProcessor already marks documents Failed; this only keeps the loop alive
                // if even that fails (e.g. the database is down).
                logger.LogError(ex, "Unhandled error while ingesting document {DocumentId}", documentId);
            }
        }
    }

    private async Task RequeueUnfinishedAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

            var unfinished = await db.Documents
                .Where(d => d.Status == DocumentStatus.Pending || d.Status == DocumentStatus.Processing)
                .OrderBy(d => d.UploadedAt)
                .Select(d => d.Id)
                .ToListAsync(ct);

            foreach (var id in unfinished)
            {
                queue.Enqueue(id);
            }

            if (unfinished.Count > 0)
            {
                logger.LogInformation("Re-queued {Count} unfinished documents", unfinished.Count);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // New uploads must still be processed even if recovery fails; the stuck documents can be
            // re-queued by restarting once the database is reachable.
            logger.LogError(ex, "Could not re-queue unfinished documents on startup");
        }
    }
}
