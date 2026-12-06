using System.Net;
using System.Net.Http.Json;
using DocIntel.Api.Data;
using DocIntel.Api.Documents;
using DocIntel.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocIntel.Api.Tests;

public sealed class DocumentsApiTests(DocIntelApiFactory factory) : IClassFixture<DocIntelApiFactory>
{
    [Fact]
    public async Task Upload_is_ingested_into_page_aware_chunks()
    {
        var client = await factory.CreateSignedInClientAsync("alice");
        var pdf = TestPdf.Create("Payment terms: net 30 days.", "Delivery address: Kyiv, Ukraine.");

        var upload = await client.UploadAsync(pdf, "contract.pdf");

        Assert.Equal(HttpStatusCode.Accepted, upload.StatusCode);
        var created = await upload.Content.ReadFromJsonAsync<DocumentResponse>(TestContext.Current.CancellationToken);
        Assert.NotNull(created);

        var ready = await client.WaitForFinalStatusAsync(created.Id);
        Assert.Equal("Ready", ready.Status);
        Assert.Equal(2, ready.PageCount);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var pages = await db.DocumentChunks
            .Where(c => c.DocumentId == created.Id)
            .Select(c => c.PageNumber)
            .ToListAsync(TestContext.Current.CancellationToken);

        Assert.Contains(1, pages);
        Assert.Contains(2, pages);
    }

    [Fact]
    public async Task Same_file_uploaded_twice_returns_the_existing_document()
    {
        var client = await factory.CreateSignedInClientAsync("bob");
        var pdf = TestPdf.Create("Idempotency check.");

        var first = await (await client.UploadAsync(pdf)).Content.ReadFromJsonAsync<DocumentResponse>(TestContext.Current.CancellationToken);
        var second = await client.UploadAsync(pdf);

        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var existing = await second.Content.ReadFromJsonAsync<DocumentResponse>(TestContext.Current.CancellationToken);
        Assert.Equal(first!.Id, existing!.Id);
    }

    [Fact]
    public async Task Non_pdf_is_rejected_even_with_pdf_extension()
    {
        var client = await factory.CreateSignedInClientAsync("carol");

        var response = await client.UploadAsync("just text"u8.ToArray(), "fake.pdf");

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
    }

    [Fact]
    public async Task Documents_are_isolated_between_users()
    {
        var owner = await factory.CreateSignedInClientAsync("dave");
        var stranger = await factory.CreateSignedInClientAsync("eve");
        var created = await (await owner.UploadAsync(TestPdf.Create("Private."))).Content
            .ReadFromJsonAsync<DocumentResponse>(TestContext.Current.CancellationToken);

        var read = await stranger.GetAsync($"/documents/{created!.Id}", TestContext.Current.CancellationToken);
        var delete = await stranger.DeleteAsync($"/documents/{created.Id}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, delete.StatusCode);
    }

    [Fact]
    public async Task Anonymous_requests_get_401_not_a_redirect()
    {
        var client = factory.CreateAnonymousClient();

        var response = await client.GetAsync("/documents", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
