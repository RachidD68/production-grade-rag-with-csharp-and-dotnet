using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartDocs.Core.Configuration;
using SmartDocs.Core.DependencyInjection;
using SmartDocs.Core.Offline;

namespace SmartDocs.UnitTests.Configuration;

/// <summary>
/// <see cref="LlmProvider.Offline"/>: the provider of the OfflineDemo composition. It maps
/// to the Core offline clients, so the API runs with no model, no key and no network.
/// </summary>
public sealed class OfflineProviderTests
{
    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddSmartDocsCore(configuration).BuildServiceProvider();
    }

    private const string Prompt = "[Source 1] Parental leave is sixteen weeks.\n\nQuestion: How long is parental leave?";

    [Fact]
    public async Task Offline_provider_maps_to_the_core_offline_clients()
    {
        using var sp = Build(new() { ["SmartDocs:Llm:Provider"] = "Offline" });

        var answer = await sp.GetRequiredService<IChatClient>().GetResponseAsync(Prompt);
        Assert.Equal(OfflineExtractiveChatClient.Answer(Prompt), answer.Text);
        Assert.IsType<HashingEmbeddingGenerator>(sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>());
    }

    [Fact]
    public async Task Offline_provider_embeds_and_answers_without_a_network()
    {
        using var sp = Build(new() { ["SmartDocs:Llm:Provider"] = "Offline" });

        var embeddings = await sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>()
            .GenerateAsync(["parental leave"]);
        var answer = await sp.GetRequiredService<IChatClient>().GetResponseAsync(
            "[Source 1] Parental leave is sixteen weeks.\n\nQuestion: How long is parental leave?");

        Assert.Equal(HashingEmbeddingGenerator.Dimensions, embeddings[0].Vector.Length);
        Assert.Contains("[Source 1]", answer.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Offline_provider_parses_case_insensitively_like_the_other_providers()
    {
        using var sp = Build(new() { ["SmartDocs:Llm:Provider"] = "offline" });

        Assert.IsType<HashingEmbeddingGenerator>(sp.GetRequiredService<IEmbeddingGenerator<string, Embedding<float>>>());
    }

    [Fact]
    public async Task Offline_provider_streams_the_same_answer_it_returns()
    {
        // The SSE endpoint streams; the offline client answers in one piece, so the
        // provider replays that answer as stream updates.
        using var sp = Build(new() { ["SmartDocs:Llm:Provider"] = "Offline" });
        var chat = sp.GetRequiredService<IChatClient>();
        const string prompt = "[Source 1] Parental leave is sixteen weeks.\n\nQuestion: How long is parental leave?";

        var whole = await chat.GetResponseAsync(prompt);
        var streamed = await chat.GetStreamingResponseAsync(prompt).ToChatResponseAsync();

        Assert.Equal(whole.Text, streamed.Text);
        Assert.Contains("[Source 1]", streamed.Text, StringComparison.Ordinal);
    }
}
