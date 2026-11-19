using System.Runtime.InteropServices;
using Microsoft.Extensions.AI;
using RagInDotNet.Tools.EvalRunner;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Offline;
using SmartDocs.Core.Tokens;
using SmartDocs.Generation;

namespace SmartDocs.EvalTests;

/// <summary>
/// The Core offline clients are copies of the eval runner's: until the runner switches
/// to them, they must produce byte-equal vectors and identical answers, so the
/// committed eval baseline does not move.
/// </summary>
public sealed class OfflineClientEquivalenceTests
{
    private static readonly PromptTemplateEngine Prompts = new(new TokenCounter());

    public static TheoryData<string> Questions => new()
    {
        "How many paid vacation days do I get?",
        "Can I work remotely from another country?",
        "What is the dress code at the office?",
        "How many public holidays are there?",
        "Who approves parental leave?",
        "What is the capital of Mars?",
    };

    [Fact]
    public async Task Hashing_generator_vectors_are_byte_equal_to_the_runner_bag_of_words()
    {
        var texts = EvalCorpus.BuildChunks().Select(c => c.Text)
            .Concat(["", "UPPER lower Mixed-Case words-with-dashes 2026", "café naïve über", "a b c"])
            .ToList();
        using var runner = new BagOfWordsEmbeddingGenerator();
        using var core = new HashingEmbeddingGenerator();

        var expected = await runner.GenerateAsync(texts);
        var actual = await core.GenerateAsync(texts);

        Assert.Equal(BagOfWordsEmbeddingGenerator.Dimensions, HashingEmbeddingGenerator.Dimensions);
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.Equal(
                MemoryMarshal.AsBytes(expected[i].Vector.Span).ToArray(),
                MemoryMarshal.AsBytes(actual[i].Vector.Span).ToArray());
            Assert.Equal(expected[i].ModelId, actual[i].ModelId);
        }
    }

    [Theory]
    [MemberData(nameof(Questions))]
    public async Task Extractive_client_answers_exactly_like_the_runner_generator(string question)
    {
        var chunks = EvalCorpus.BuildChunks();
        var sources = chunks.Take(5).Select((c, i) => new RetrievalResult(c, 1.0 - (i * 0.1))).ToList();
        var (prompt, _) = Prompts.Build(question, sources);
        var (empty, _) = Prompts.Build(question, []);

        Assert.Equal(OfflineExtractiveGenerator.Answer(prompt), OfflineExtractiveChatClient.Answer(prompt));
        Assert.Equal(OfflineExtractiveGenerator.Answer(empty), OfflineExtractiveChatClient.Answer(empty));

        using var client = new OfflineExtractiveChatClient();
        var response = await client.GetResponseAsync([new ChatMessage(ChatRole.User, prompt)]);
        Assert.Equal(OfflineExtractiveGenerator.Answer(prompt), response.Text);
    }

    [Fact]
    public void Both_clients_share_the_abstention_sentence_and_the_name()
    {
        Assert.Equal(EvalHarness.AbstentionMarker, OfflineExtractiveChatClient.AbstentionMarker);
        Assert.Equal(OfflineExtractiveGenerator.Name, OfflineExtractiveChatClient.Name);
    }
}
