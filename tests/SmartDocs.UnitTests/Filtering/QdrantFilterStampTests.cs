using System.Collections.Immutable;
using Qdrant.Client.Grpc;
using SmartDocs.Core.Authorization;
using SmartDocs.Core.Documents;
using SmartDocs.Core.Filtering;
using SmartDocs.Retrieval.Filtering;
using SmartDocs.Retrieval.VectorStores;

namespace SmartDocs.UnitTests.Filtering;

/// <summary>
/// The Qdrant cases of the second-edition row stamps: <see cref="RetrievalContext.ToFilter"/>
/// compiles to a native pre-filter on the payload keys that <see cref="QdrantVectorStore"/>
/// writes, with no generation clause (the generation is the physical collection).
/// </summary>
public sealed class QdrantFilterStampTests
{
    [Fact]
    public void Retrieval_context_filter_compiles_to_tenant_clearance_and_group_clauses()
    {
        var json = QdrantFilterCompiler.Compile(Context("hr-managers", "payroll").ToFilter());

        Assert.Contains("""{"key":"tenant_id","match":{"value":"tenant-a"}}""", json, StringComparison.Ordinal);
        Assert.Contains("""{"key":"confidentiality","match":{"any":["Public","Internal"]}}""", json, StringComparison.Ordinal);
        Assert.Contains("""{"should":[{"is_empty":{"key":"access_group"}},{"key":"access_group","match":{"any":["hr-managers","payroll"]}}]}""",
            json, StringComparison.Ordinal);
        Assert.DoesNotContain("index_generation", json, StringComparison.Ordinal);
    }

    [Fact]
    public void An_empty_group_set_admits_only_rows_without_an_access_group()
    {
        var json = QdrantFilterCompiler.Compile(Context().ToFilter());

        Assert.Contains("""{"is_empty":{"key":"access_group"}}""", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"any\":[\"hr", json, StringComparison.Ordinal);
    }

    [Fact]
    public void Retrieval_context_filter_compiles_to_a_grpc_filter_on_the_stamp_keys()
    {
        var grpc = QdrantFilterCompiler.ToGrpcFilter(Context("hr-managers").ToFilter());

        var keys = KeysOf(grpc).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("tenant_id", keys);
        Assert.Contains("confidentiality", keys);
        Assert.Contains("access_group", keys);
        Assert.DoesNotContain("index_generation", keys);
    }

    [Theory]
    [InlineData(nameof(DocumentMetadata.TenantId), "tenant_id")]
    [InlineData(nameof(DocumentMetadata.AccessGroup), "access_group")]
    [InlineData(nameof(DocumentMetadata.DocumentVersion), "document_version")]
    [InlineData(nameof(DocumentMetadata.IndexGeneration), "index_generation")]
    public void Every_stamp_compiles_to_the_key_the_store_writes(string property, string expectedKey)
    {
        var filter = property switch
        {
            nameof(DocumentMetadata.TenantId) => MetadataFilter.Where(m => m.TenantId == "x"),
            nameof(DocumentMetadata.AccessGroup) => MetadataFilter.Where(m => m.AccessGroup == "x"),
            nameof(DocumentMetadata.DocumentVersion) => MetadataFilter.Where(m => m.DocumentVersion == "x"),
            _ => MetadataFilter.Where(m => m.IndexGeneration == "x"),
        };

        var key = Assert.Single(KeysOf(QdrantFilterCompiler.ToGrpcFilter(filter)));

        Assert.Equal(expectedKey, key);
        Assert.True(StampedPoint().Payload.ContainsKey(key), $"QdrantVectorStore does not write the payload key '{key}'.");
    }

    private static RetrievalContext Context(params string[] groups) => new()
    {
        TenantId = "tenant-a",
        SubjectId = "user-1",
        Security = new SecurityContext("Internal"),
        Groups = groups.ToImmutableHashSet(StringComparer.Ordinal),
        AclPolicyVersion = "acl:test",
        IndexGeneration = "g-20261119-001",
        PhysicalIndexName = "smartdocs__g-20261119-001",
        RequestId = "req-1",
    };

    private static PointStruct StampedPoint()
    {
        var metadata = new DocumentMetadata("doc-1", "hr-policies", "HR", "Paris", "Internal", "Policy",
            2026, "author", new DateOnly(2026, 1, 1), "Remote work")
        {
            TenantId = "tenant-a",
            AccessGroup = "hr-managers",
            DocumentVersion = "sha-v1",
            IndexGeneration = "g-20261119-001",
        };
        var chunk = new DocumentChunk("doc-1#0", "doc-1", 0, "text", 0, 4, metadata);
        return QdrantVectorStore.BuildPoint(new EmbeddedChunk(chunk, new float[] { 1, 0 }, "test-model"));
    }

    private static IEnumerable<string> KeysOf(Filter filter) =>
        filter.Must.Concat(filter.Should).Concat(filter.MustNot).SelectMany(KeysOf);

    private static IEnumerable<string> KeysOf(Condition condition) => condition.ConditionOneOfCase switch
    {
        Condition.ConditionOneOfOneofCase.Field => [condition.Field.Key],
        Condition.ConditionOneOfOneofCase.IsEmpty => [condition.IsEmpty.Key],
        Condition.ConditionOneOfOneofCase.Filter => KeysOf(condition.Filter),
        _ => [],
    };
}
