using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Testcontainers.PostgreSql;

namespace DocIntel.Api.Tests.Infrastructure;

/// <summary>
/// Real API + real Postgres with pgvector (Docker required). Only the AI provider (embeddings and chat) is faked,
/// so tests are free, offline and deterministic.
/// </summary>
public sealed class DocIntelApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("pgvector/pgvector:pg17").Build();

    /// <summary>The chat model the app talks to; set <see cref="FakeChatClient.Reply"/> per test.</summary>
    public FakeChatClient ChatClient { get; } = new();

    public async ValueTask InitializeAsync() => await _postgres.StartAsync();

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    /// <summary>Client signed in through the dev login as <paramref name="userName"/>.</summary>
    public async Task<HttpClient> CreateSignedInClientAsync(string userName = "tester")
    {
        // The auth cookie is Secure, so the in-memory client must talk "https" for the cookie to be sent back.
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var response = await client.PostAsync($"/auth/dev-login?user={Uri.EscapeDataString(userName)}", content: null);
        response.EnsureSuccessStatusCode();
        return client;
    }

    public HttpClient CreateAnonymousClient() =>
        CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Postgres", _postgres.GetConnectionString());

        // AiOptions are validated on start; the values only need to be present because the provider is faked.
        builder.UseSetting("Ai:Endpoint", "https://ai.invalid/");
        builder.UseSetting("Ai:ApiKey", "test-key");
        builder.UseSetting("Ai:ChatModel", "test-chat");
        builder.UseSetting("Ai:EmbeddingModel", "test-embedding");
        builder.UseSetting("Qa:TimeoutSeconds", "5"); // the minimum, so the stuck-provider test stays short

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IEmbeddingGenerator<string, Embedding<float>>>();
            services.AddSingleton<IEmbeddingGenerator<string, Embedding<float>>, FakeEmbeddingGenerator>();
            services.RemoveAll<IChatClient>();
            services.AddSingleton<IChatClient>(ChatClient);
        });
    }
}
