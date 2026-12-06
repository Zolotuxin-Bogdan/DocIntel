using System.ClientModel;
using System.ClientModel.Primitives;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using OpenAI;

namespace DocIntel.Api.Ai;

public sealed class AiOptions
{
    public const string SectionName = "Ai";

    /// <summary>Any OpenAI-compatible endpoint: Gemini, OpenAI, Azure OpenAI (v1 API), Ollama, etc.</summary>
    [Required, Url]
    public string Endpoint { get; init; } = "";

    [Required]
    public string ApiKey { get; init; } = "";

    [Required]
    public string ChatModel { get; init; } = "";

    [Required]
    public string EmbeddingModel { get; init; } = "";

    /// <summary>Texts per embeddings request. Lower it if the provider rejects large batches or you hit rate limits.</summary>
    [Range(1, 100)]
    public int EmbeddingBatchSize { get; init; } = 32;

    /// <summary>Per HTTP attempt. The SDK default (100 s) lets a stuck provider hold a request for minutes across retries.</summary>
    [Range(5, 300)]
    public int TimeoutSeconds { get; init; } = 30;
}

public static class AiSetup
{
    /// <summary>
    /// Registers provider-agnostic IChatClient and IEmbeddingGenerator. The rest of the app depends only on
    /// Microsoft.Extensions.AI abstractions, so switching from Gemini to OpenAI or Ollama is a config change.
    /// </summary>
    public static IServiceCollection AddAppAi(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<AiOptions>()
            .Bind(config.GetSection(AiOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();

        // One OpenAIClient for both chat and embeddings: it owns the HTTP pipeline, including retries on 429/5xx.
        services.AddSingleton(sp =>
        {
            var options = sp.GetRequiredService<IOptions<AiOptions>>().Value;
            return new OpenAIClient(
                new ApiKeyCredential(options.ApiKey),
                new OpenAIClientOptions
                {
                    Endpoint = new Uri(options.Endpoint),
                    NetworkTimeout = TimeSpan.FromSeconds(options.TimeoutSeconds),
                    // Logs every attempt with status code and duration (category System.ClientModel), which is
                    // the only way to tell a 429 from a slow model. The Authorization header is redacted by the SDK.
                    ClientLoggingOptions = new ClientLoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() }
                });
        });

        services.AddEmbeddingGenerator(sp =>
            sp.GetRequiredService<OpenAIClient>()
                .GetEmbeddingClient(sp.GetRequiredService<IOptions<AiOptions>>().Value.EmbeddingModel)
                .AsIEmbeddingGenerator());

        services.AddChatClient(sp =>
            sp.GetRequiredService<OpenAIClient>()
                .GetChatClient(sp.GetRequiredService<IOptions<AiOptions>>().Value.ChatModel)
                .AsIChatClient());

        return services;
    }
}
