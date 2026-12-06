using System.Security.Claims;
using DocIntel.Api.Auth;
using DocIntel.Api.Data;
using Microsoft.EntityFrameworkCore;

namespace DocIntel.Api.Questions;

/// <param name="Question">What to ask, in any language.</param>
/// <param name="DocumentIds">Optional: search only these documents. Omit to search all of your ready documents.</param>
public sealed record AskRequest(string? Question, IReadOnlyList<Guid>? DocumentIds);

/// <param name="Answer">Answer text with [n] markers that refer to <see cref="Citations"/> by <c>Source</c>.</param>
public sealed record AskResponse(string Answer, IReadOnlyList<CitationResponse> Citations);

/// <param name="Source">The n of the [n] marker in the answer.</param>
/// <param name="Excerpt">Beginning of the passage the answer was grounded on.</param>
public sealed record CitationResponse(int Source, Guid DocumentId, string FileName, int PageNumber, string Excerpt);

public static class QuestionEndpoints
{
    public const int MaxQuestionLength = 1000;
    private const int MaxDocumentIds = 50;

    public static IEndpointRouteBuilder MapQuestionEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/documents/ask", AskAsync)
            .WithTags("Questions")
            .RequireAuthorization();

        return app;
    }

    private static async Task<IResult> AskAsync(
        AskRequest request,
        ClaimsPrincipal user,
        AppDbContext db,
        QuestionAnswering qa,
        CancellationToken ct)
    {
        var question = request.Question?.Trim();
        if (string.IsNullOrEmpty(question) || question.Length > MaxQuestionLength)
        {
            return Results.Problem(
                $"Question must be between 1 and {MaxQuestionLength} characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var ownerId = user.GetUserId();
        var documentIds = request.DocumentIds?.Distinct().ToList();

        if (documentIds is not null)
        {
            if (documentIds.Count is 0 or > MaxDocumentIds)
            {
                return Results.Problem(
                    $"documentIds must contain between 1 and {MaxDocumentIds} ids, or be omitted.",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            var problem = await CheckDocumentsAsync(db, ownerId, documentIds, ct);
            if (problem is not null)
            {
                return problem;
            }
        }

        try
        {
            var answer = await qa.AskAsync(ownerId, question, documentIds, ct);

            return Results.Ok(new AskResponse(
                answer.Text,
                answer.CitedSources
                    .Select(s => new CitationResponse(s.Number, s.DocumentId, s.FileName, s.PageNumber, AnswerPrompt.Excerpt(s.Text)))
                    .ToList()));
        }
        catch (AiUnavailableException)
        {
            return Results.Problem(
                "The AI provider is temporarily unavailable. Please try again later.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    // Explicitly requested documents must all be usable; silently skipping some would make the answer
    // look complete when it is not.
    private static async Task<IResult?> CheckDocumentsAsync(
        AppDbContext db, Guid ownerId, IReadOnlyCollection<Guid> documentIds, CancellationToken ct)
    {
        var found = await db.Documents
            .AsNoTracking()
            .Where(d => d.OwnerId == ownerId && documentIds.Contains(d.Id))
            .Select(d => new { d.Id, d.Status })
            .ToListAsync(ct);

        // Someone else's id looks exactly like a missing one (no existence probing).
        if (found.Count != documentIds.Count)
        {
            return Results.Problem("One or more documents were not found.", statusCode: StatusCodes.Status404NotFound);
        }

        var notReady = found.Where(d => d.Status != DocumentStatus.Ready).Select(d => d.Id).ToList();
        if (notReady.Count > 0)
        {
            return Results.Problem(
                $"Documents are not ready for questions yet (still processing or failed): {string.Join(", ", notReady)}.",
                statusCode: StatusCodes.Status409Conflict);
        }

        return null;
    }
}
