using System.Net;
using System.Net.Http.Json;
using DocIntel.Api.Data;
using DocIntel.Api.Questions;
using DocIntel.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace DocIntel.Api.Tests;

public sealed class QuestionsApiTests : IClassFixture<DocIntelApiFactory>
{
    private readonly DocIntelApiFactory _factory;

    public QuestionsApiTests(DocIntelApiFactory factory)
    {
        _factory = factory;
        _factory.ChatClient.Reset(); // xUnit creates the class per test; the fixture (and the fake) is shared
    }

    [Fact]
    public async Task Answer_cites_the_document_and_page_the_fact_came_from()
    {
        var client = await _factory.CreateSignedInClientAsync("alice");
        var document = await client.UploadReadyAsync(
            TestPdf.Create("Payment terms: net 30 days.", "Delivery address: Kyiv, Ukraine."), "contract.pdf");
        _factory.ChatClient.Reply = "Goods are delivered to Kyiv [1].";

        // The fake embeddings map equal texts to equal vectors, so asking with the page-2 chunk text
        // makes that chunk the nearest one: source [1].
        var question = await ChunkTextAsync(document.Id, pageNumber: 2);
        var answer = await AskAsync(client, question);

        Assert.Equal("Goods are delivered to Kyiv [1].", answer.Answer);
        var citation = Assert.Single(answer.Citations);
        Assert.Equal(1, citation.Source);
        Assert.Equal(document.Id, citation.DocumentId);
        Assert.Equal("contract.pdf", citation.FileName);
        Assert.Equal(2, citation.PageNumber);
        Assert.Contains("Kyiv", citation.Excerpt);

        var prompt = UserPrompt(Assert.Single(_factory.ChatClient.Calls));
        Assert.Contains("<source id=\"1\" file=\"contract.pdf\" page=\"2\">", prompt);
        Assert.Contains("Question: " + question, prompt);
    }

    [Fact]
    public async Task Citation_numbers_that_match_no_source_are_dropped()
    {
        var client = await _factory.CreateSignedInClientAsync("frank");
        await client.UploadReadyAsync(TestPdf.Create("The warranty lasts 24 months."));
        _factory.ChatClient.Reply = "The warranty lasts 24 months [1][7].";

        var answer = await AskAsync(client, "How long is the warranty?");

        Assert.Equal(1, Assert.Single(answer.Citations).Source);
    }

    [Fact]
    public async Task Question_without_ready_documents_is_answered_without_calling_the_model()
    {
        var client = await _factory.CreateSignedInClientAsync("grace");

        var answer = await AskAsync(client, "What are the payment terms?");

        Assert.Equal(AnswerPrompt.NotFoundAnswer, answer.Answer);
        Assert.Empty(answer.Citations);
        Assert.Empty(_factory.ChatClient.Calls);
    }

    [Fact]
    public async Task Another_users_documents_are_never_used_as_sources()
    {
        var owner = await _factory.CreateSignedInClientAsync("heidi");
        var stranger = await _factory.CreateSignedInClientAsync("ivan");
        var document = await owner.UploadReadyAsync(TestPdf.Create("Heidi's salary is confidential."));

        var targeted = await stranger.PostAsJsonAsync(
            "/documents/ask", new AskRequest("What is the salary?", [document.Id]), TestContext.Current.CancellationToken);
        var broad = await AskAsync(stranger, "What is the salary?");

        Assert.Equal(HttpStatusCode.NotFound, targeted.StatusCode);
        Assert.Equal(AnswerPrompt.NotFoundAnswer, broad.Answer);
        Assert.Empty(_factory.ChatClient.Calls);
    }

    [Fact]
    public async Task Sources_are_limited_to_the_requested_documents()
    {
        var client = await _factory.CreateSignedInClientAsync("judy");
        await client.UploadReadyAsync(TestPdf.Create("Invoice A: total 100 EUR."), "a.pdf");
        var invoiceB = await client.UploadReadyAsync(TestPdf.Create("Invoice B: total 250 EUR."), "b.pdf");
        _factory.ChatClient.Reply = "The total is 250 EUR [1].";

        var answer = await AskAsync(client, "What is the total?", [invoiceB.Id]);

        Assert.Equal(invoiceB.Id, Assert.Single(answer.Citations).DocumentId);
        var prompt = UserPrompt(Assert.Single(_factory.ChatClient.Calls));
        Assert.Contains("b.pdf", prompt);
        Assert.DoesNotContain("a.pdf", prompt);
    }

    [Fact]
    public async Task Provider_failure_after_retries_returns_503()
    {
        var client = await _factory.CreateSignedInClientAsync("liam");
        await client.UploadReadyAsync(TestPdf.Create("Retention period: 5 years."));
        // Shape of what the OpenAI SDK throws when every retry failed.
        _factory.ChatClient.Failure = new AggregateException(
            new TaskCanceledException("Timed out"), new HttpRequestException("Connection reset"));

        var response = await PostQuestionAsync(client, "How long is data retained?");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Stuck_provider_returns_503_after_the_deadline()
    {
        var client = await _factory.CreateSignedInClientAsync("mia");
        await client.UploadReadyAsync(TestPdf.Create("Notice period: 90 days."));
        _factory.ChatClient.Hang = true;

        var response = await PostQuestionAsync(client, "What is the notice period?");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Blank_question_is_rejected(string question)
    {
        var client = await _factory.CreateSignedInClientAsync("karl");

        var response = await client.PostAsJsonAsync(
            "/documents/ask", new AskRequest(question, null), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Anonymous_question_gets_401()
    {
        var client = _factory.CreateAnonymousClient();

        var response = await client.PostAsJsonAsync(
            "/documents/ask", new AskRequest("Anything?", null), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static Task<HttpResponseMessage> PostQuestionAsync(HttpClient client, string question, IReadOnlyList<Guid>? documentIds = null) =>
        client.PostAsJsonAsync("/documents/ask", new AskRequest(question, documentIds), TestContext.Current.CancellationToken);

    private static async Task<AskResponse> AskAsync(HttpClient client, string question, IReadOnlyList<Guid>? documentIds = null)
    {
        var response = await PostQuestionAsync(client, question, documentIds);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AskResponse>(TestContext.Current.CancellationToken))!;
    }

    private async Task<string> ChunkTextAsync(Guid documentId, int pageNumber)
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.DocumentChunks
            .Where(c => c.DocumentId == documentId && c.PageNumber == pageNumber)
            .Select(c => c.Text)
            .SingleAsync(TestContext.Current.CancellationToken);
    }

    private static string UserPrompt(IReadOnlyList<ChatMessage> messages) =>
        messages.Single(m => m.Role == ChatRole.User).Text;
}
