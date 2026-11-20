using System.ClientModel;
using System.ClientModel.Primitives;
using Microsoft.Extensions.AI;
using SmartDocs.Operations.Generations;

namespace SmartDocs.UnitTests.Operations;

/// <summary>
/// The keys of the hosted embedders come from the environment. A variable that is set
/// but blank (<c>AZURE_OPENAI_API_KEY=</c>, a common shell or pipeline default) is
/// treated as unset, so it neither disables Entra ID nor reaches the SDK as a key.
/// </summary>
public sealed class ReindexEmbeddersTests
{
    private static readonly ReindexHostOptions Azure = new()
    {
        Embedder = ReindexEmbedders.AzureOpenAI,
        Endpoint = "https://my-aoai.openai.azure.com",
    };

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_blank_azure_key_signs_in_with_the_credential(string blank)
    {
        var credential = new RefusingTokenProvider();

        using var generator = ReindexEmbedders.CreateGenerator(
            Azure, "text-embedding-3-large", name => name == ReindexEmbedders.AzureOpenAIKeyVariable ? blank : null, credential);

        // The credential is asked for a token before any request leaves the process.
        await Assert.ThrowsAsync<TokenRequestedException>(() => generator.GenerateAsync(["hello"]));
        Assert.True(credential.Asked);
    }

    [Fact]
    public void A_blank_azure_key_without_a_credential_is_refused_with_the_variable_to_set()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => ReindexEmbedders.CreateGenerator(
            Azure, "text-embedding-3-large", name => name == ReindexEmbedders.AzureOpenAIKeyVariable ? string.Empty : null));

        Assert.Contains(ReindexEmbedders.AzureOpenAIKeyVariable, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_blank_openai_key_is_refused_with_the_variable_to_set()
    {
        var host = new ReindexHostOptions { Embedder = ReindexEmbedders.OpenAI };

        var ex = Assert.Throws<InvalidOperationException>(() => ReindexEmbedders.CreateGenerator(
            host, "text-embedding-3-large", name => name == ReindexEmbedders.OpenAIKeyVariable ? " " : null));

        Assert.Contains(ReindexEmbedders.OpenAIKeyVariable, ex.Message, StringComparison.Ordinal);
    }

    private sealed class TokenRequestedException() : Exception("token requested");

    /// <summary>Records that a token was asked for, then fails the call so that nothing goes on the wire.</summary>
    private sealed class RefusingTokenProvider : AuthenticationTokenProvider
    {
        public bool Asked { get; private set; }

        public override GetTokenOptions? CreateTokenOptions(IReadOnlyDictionary<string, object> properties) => new(properties);

        public override AuthenticationToken GetToken(GetTokenOptions options, CancellationToken cancellationToken)
        {
            Asked = true;
            throw new TokenRequestedException();
        }

        public override ValueTask<AuthenticationToken> GetTokenAsync(GetTokenOptions options, CancellationToken cancellationToken)
        {
            Asked = true;
            throw new TokenRequestedException();
        }
    }
}
