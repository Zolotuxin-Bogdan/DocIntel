using System.Security.Claims;
using System.Security.Cryptography;
using DocIntel.Api.Auth;
using DocIntel.Api.Data;
using DocIntel.Api.Ingestion;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DocIntel.Api.Documents;

public sealed record DocumentResponse(
    Guid Id,
    string FileName,
    long SizeBytes,
    string Status,
    string? Error,
    int? PageCount,
    DateTimeOffset UploadedAt,
    DateTimeOffset? ProcessedAt)
{
    public static DocumentResponse From(Document d) =>
        new(d.Id, d.FileName, d.SizeBytes, d.Status.ToString(), d.Error, d.PageCount, d.UploadedAt, d.ProcessedAt);
}

public static class DocumentEndpoints
{
    private const int MaxListSize = 100;
    private const string GetDocumentRoute = "GetDocument";

    public static IEndpointRouteBuilder MapDocumentEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/documents").WithTags("Documents").RequireAuthorization();

        // Antiforgery is disabled because auth is a SameSite=Lax cookie (see AuthSetup): browsers do not send it
        // on cross-site POSTs, so a forged upload from another site arrives unauthenticated and gets 401.
        group.MapPost("/", UploadAsync).DisableAntiforgery();
        group.MapGet("/", ListAsync);
        group.MapGet("/{id:guid}", GetAsync).WithName(GetDocumentRoute);
        group.MapDelete("/{id:guid}", DeleteAsync);

        return app;
    }

    private static async Task<IResult> UploadAsync(
        IFormFile? file,
        ClaimsPrincipal user,
        AppDbContext db,
        IngestionQueue queue,
        IOptions<IngestionOptions> options,
        CancellationToken ct)
    {
        if (file is null || file.Length == 0)
        {
            return Results.Problem("Attach a non-empty PDF as the 'file' form field.", statusCode: StatusCodes.Status400BadRequest);
        }

        var maxBytes = options.Value.MaxFileSizeBytes;
        if (file.Length > maxBytes)
        {
            return Results.Problem(
                $"File is larger than the {maxBytes / (1024 * 1024)} MB limit.",
                statusCode: StatusCodes.Status413PayloadTooLarge);
        }

        var data = await ReadAllBytesAsync(file, ct);

        // Content-Type and the file extension are client-controlled; the magic bytes are what PdfPig will actually see.
        if (!data.AsSpan().StartsWith("%PDF-"u8))
        {
            return Results.Problem("Only PDF files are supported.", statusCode: StatusCodes.Status415UnsupportedMediaType);
        }

        var ownerId = user.GetUserId();
        var hash = Convert.ToHexString(SHA256.HashData(data));

        // Idempotent upload: the same file from the same owner returns the existing document instead of re-embedding it.
        var existing = await FindByHashAsync(db, ownerId, hash, ct);
        if (existing is not null)
        {
            return Results.Ok(DocumentResponse.From(existing));
        }

        var document = new Document
        {
            OwnerId = ownerId,
            FileName = SanitizeFileName(file.FileName),
            SizeBytes = data.Length,
            ContentHash = hash
        };
        document.Content = new DocumentContent { DocumentId = document.Id, Data = data };
        db.Documents.Add(document);

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation())
        {
            // A concurrent request stored the same file a moment earlier.
            db.ChangeTracker.Clear();
            var winner = await FindByHashAsync(db, ownerId, hash, ct)
                ?? throw new InvalidOperationException("Unique violation on upload but no matching document found.", ex);
            return Results.Ok(DocumentResponse.From(winner));
        }

        queue.Enqueue(document.Id);
        return Results.AcceptedAtRoute(GetDocumentRoute, new { id = document.Id }, DocumentResponse.From(document));
    }

    private static async Task<IResult> ListAsync(ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var ownerId = user.GetUserId();

        // No paging yet: capped list is enough for a demo; add cursor paging before real multi-tenant use.
        var documents = await db.Documents
            .AsNoTracking()
            .Where(d => d.OwnerId == ownerId)
            .OrderByDescending(d => d.UploadedAt)
            .Take(MaxListSize)
            .ToListAsync(ct);

        return Results.Ok(documents.Select(DocumentResponse.From));
    }

    private static async Task<IResult> GetAsync(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var ownerId = user.GetUserId();
        var document = await db.Documents
            .AsNoTracking()
            .SingleOrDefaultAsync(d => d.Id == id && d.OwnerId == ownerId, ct);

        // Someone else's document is reported as missing, so ids cannot be probed for existence.
        return document is null ? Results.NotFound() : Results.Ok(DocumentResponse.From(document));
    }

    private static async Task<IResult> DeleteAsync(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var ownerId = user.GetUserId();

        // Content and chunks go with it through ON DELETE CASCADE in the database.
        var deleted = await db.Documents
            .Where(d => d.Id == id && d.OwnerId == ownerId)
            .ExecuteDeleteAsync(ct);

        return deleted == 0 ? Results.NotFound() : Results.NoContent();
    }

    private static Task<Document?> FindByHashAsync(AppDbContext db, Guid ownerId, string hash, CancellationToken ct) =>
        db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.OwnerId == ownerId && d.ContentHash == hash, ct);

    private static async Task<byte[]> ReadAllBytesAsync(IFormFile file, CancellationToken ct)
    {
        await using var stream = file.OpenReadStream();
        using var buffer = new MemoryStream(capacity: (int)file.Length);
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private static string SanitizeFileName(string? fileName)
    {
        // Browsers may send a full client path; keep only the name and cap it to the column length.
        var name = Path.GetFileName(fileName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return "document.pdf";
        }

        return name.Length <= 255 ? name : name[..255];
    }
}
