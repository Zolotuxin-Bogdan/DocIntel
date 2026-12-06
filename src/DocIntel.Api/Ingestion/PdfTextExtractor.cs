using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace DocIntel.Api.Ingestion;

public sealed record PageText(int PageNumber, string Text);

/// <summary>A failure whose message is safe to show to the document owner.</summary>
public sealed class IngestionException(string message, Exception? inner = null) : Exception(message, inner);

public static class PdfTextExtractor
{
    public static IReadOnlyList<PageText> ExtractPages(byte[] pdf)
    {
        ArgumentNullException.ThrowIfNull(pdf);

        try
        {
            using var document = PdfDocument.Open(pdf);
            var pages = new List<PageText>(document.NumberOfPages);

            foreach (var page in document.GetPages())
            {
                // ContentOrderTextExtractor keeps reading order and line breaks; page.Text glues words together.
                pages.Add(new PageText(page.Number, ContentOrderTextExtractor.GetText(page)));
            }

            return pages;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // PdfPig throws several exception types for broken or encrypted files; the owner only needs to know
            // the file is unreadable, and the original exception stays in the logs via InnerException.
            throw new IngestionException("Could not read the PDF. It may be corrupted or password-protected.", ex);
        }
    }
}
