using System.Text.RegularExpressions;

namespace DocIntel.Api.Ingestion;

public sealed record TextChunk(int PageNumber, int Index, string Text);

public static partial class TextChunker
{
    public const int MinChunkSize = 200;

    /// <summary>
    /// Splits text into overlapping chunks. Chunks never cross page boundaries so every answer can cite one page;
    /// within a page, cuts prefer line and sentence ends over the middle of a word.
    /// </summary>
    public static IReadOnlyList<TextChunk> Chunk(IEnumerable<PageText> pages, int chunkSize, int overlap)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, MinChunkSize);
        ArgumentOutOfRangeException.ThrowIfNegative(overlap);
        if (overlap >= chunkSize)
        {
            throw new ArgumentException("Overlap must be smaller than chunk size.", nameof(overlap));
        }

        var chunks = new List<TextChunk>();

        foreach (var page in pages)
        {
            var text = Normalize(page.Text);
            var start = 0;

            while (start < text.Length)
            {
                var end = Math.Min(start + chunkSize, text.Length);
                if (end < text.Length)
                {
                    end = FindBreak(text, start, end, chunkSize);
                }

                var piece = text[start..end].Trim();
                if (piece.Length > 0)
                {
                    chunks.Add(new TextChunk(page.PageNumber, chunks.Count, piece));
                }

                if (end >= text.Length)
                {
                    break;
                }

                // Max() guarantees progress even if a break point lands inside the overlap window.
                start = Math.Max(end - overlap, start + 1);
            }
        }

        return chunks;
    }

    private static int FindBreak(string text, int start, int end, int chunkSize)
    {
        // Never cut earlier than half a chunk, otherwise a single early newline would produce tiny chunks.
        var minEnd = start + chunkSize / 2;

        for (var i = end - 1; i >= minEnd; i--)
        {
            if (text[i] == '\n')
            {
                return i + 1;
            }

            // i + 1 is in range: end < text.Length here, so i + 1 <= end - 1 + 1 < text.Length.
            if ((text[i] is '.' or '!' or '?') && char.IsWhiteSpace(text[i + 1]))
            {
                return i + 1;
            }
        }

        var lastSpace = text.LastIndexOf(' ', end - 1, end - minEnd);
        return lastSpace > minEnd ? lastSpace + 1 : end;
    }

    private static string Normalize(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        text = HorizontalWhitespace().Replace(text, " ");
        text = SpacesAroundNewline().Replace(text, "\n");
        text = ExtraNewlines().Replace(text, "\n\n");
        return text.Trim();
    }

    [GeneratedRegex(@"[ \t\f\v ]+")]
    private static partial Regex HorizontalWhitespace();

    [GeneratedRegex(@" ?\n ?")]
    private static partial Regex SpacesAroundNewline();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ExtraNewlines();
}
