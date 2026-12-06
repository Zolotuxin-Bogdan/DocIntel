using DocIntel.Api.Ingestion;

namespace DocIntel.Api.Tests;

public sealed class TextChunkerTests
{
    private const int ChunkSize = 200;
    private const int Overlap = 40;

    [Fact]
    public void Empty_and_whitespace_pages_produce_no_chunks()
    {
        var chunks = TextChunker.Chunk([new PageText(1, ""), new PageText(2, "   \n\t ")], ChunkSize, Overlap);

        Assert.Empty(chunks);
    }

    [Fact]
    public void Short_page_becomes_a_single_chunk_with_normalized_whitespace()
    {
        var chunks = TextChunker.Chunk([new PageText(3, "  Invoice   total:\t\t1 200 EUR  ")], ChunkSize, Overlap);

        var chunk = Assert.Single(chunks);
        Assert.Equal(3, chunk.PageNumber);
        Assert.Equal(0, chunk.Index);
        Assert.Equal("Invoice total: 1 200 EUR", chunk.Text);
    }

    [Fact]
    public void Chunks_never_cross_pages_and_indexes_are_global()
    {
        var page = string.Join(' ', Enumerable.Repeat("word", 120)); // ~600 chars -> several chunks per page

        var chunks = TextChunker.Chunk([new PageText(1, page), new PageText(2, page)], ChunkSize, Overlap);

        Assert.Contains(chunks, c => c.PageNumber == 1);
        Assert.Contains(chunks, c => c.PageNumber == 2);
        Assert.Equal(Enumerable.Range(0, chunks.Count), chunks.Select(c => c.Index));
        Assert.All(chunks, c => Assert.True(c.Text.Length <= ChunkSize));
    }

    [Fact]
    public void Prefers_sentence_boundaries_over_cutting_words()
    {
        var sentence = "This sentence is exactly about sixty characters long, fine. ";
        var text = string.Concat(Enumerable.Repeat(sentence, 10));

        var chunks = TextChunker.Chunk([new PageText(1, text)], ChunkSize, Overlap);

        Assert.All(chunks.SkipLast(1), c => Assert.EndsWith(".", c.Text));
    }

    [Fact]
    public void Text_without_spaces_is_hard_cut_and_still_terminates()
    {
        var text = new string('x', 1000);

        var chunks = TextChunker.Chunk([new PageText(1, text)], ChunkSize, Overlap);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.True(c.Text.Length <= ChunkSize));
    }

    [Theory]
    [InlineData(199, 0)]   // below minimum chunk size
    [InlineData(200, -1)]  // negative overlap
    [InlineData(200, 200)] // overlap must be smaller than chunk size
    public void Rejects_invalid_settings(int chunkSize, int overlap)
    {
        Assert.ThrowsAny<ArgumentException>(() => TextChunker.Chunk([new PageText(1, "text")], chunkSize, overlap));
    }
}
