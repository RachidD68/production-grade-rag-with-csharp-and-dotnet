using System.Text.Json.Serialization;

namespace SmartDocs.Retrieval.VectorStores;

/// <summary>
/// The flat document shape persisted to Azure AI Search by
/// <see cref="AzureAiSearchVectorStore"/>. Field names are carried by
/// <see cref="JsonPropertyNameAttribute"/> so they line up with the index
/// schema built in <see cref="AzureAiSearchVectorStore.BuildIndex"/>; the
/// index fields are defined explicitly (not via <c>FieldBuilder</c>), so no
/// SDK field attributes are needed here.
/// </summary>
/// <remarks>
/// The <c>id</c> key is the URL-safe encoding of
/// <see cref="SmartDocs.Core.Documents.StorageKey.ToPointKey"/>, so two tenants, or two
/// versions of one chunk, are two documents. The stamps are nullable: a row written
/// before the second edition carries none and keeps its first-edition key.
/// </remarks>
public sealed class SearchDocumentRecord
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("vector")]
    public IReadOnlyList<float> Vector { get; set; } = [];

    [JsonPropertyName("chunk_id")]
    public string ChunkId { get; set; } = string.Empty;

    [JsonPropertyName("document_id")]
    public string DocumentId { get; set; } = string.Empty;

    [JsonPropertyName("chunk_index")]
    public int ChunkIndex { get; set; }

    [JsonPropertyName("text")]
    public string Text { get; set; } = string.Empty;

    [JsonPropertyName("start_offset")]
    public int StartOffset { get; set; }

    [JsonPropertyName("end_offset")]
    public int EndOffset { get; set; }

    [JsonPropertyName("silo")]
    public string Silo { get; set; } = string.Empty;

    [JsonPropertyName("department")]
    public string Department { get; set; } = string.Empty;

    [JsonPropertyName("office")]
    public string Office { get; set; } = string.Empty;

    [JsonPropertyName("confidentiality")]
    public string Confidentiality { get; set; } = string.Empty;

    [JsonPropertyName("document_type")]
    public string DocumentType { get; set; } = string.Empty;

    [JsonPropertyName("fiscal_year")]
    public int FiscalYear { get; set; }

    [JsonPropertyName("author")]
    public string Author { get; set; } = string.Empty;

    [JsonPropertyName("last_modified")]
    public string LastModified { get; set; } = string.Empty;

    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    // ----- Second edition: row stamps (DocumentMetadata init properties) -----

    [JsonPropertyName("tenant_id")]
    public string? TenantId { get; set; }

    [JsonPropertyName("access_group")]
    public string? AccessGroup { get; set; }

    [JsonPropertyName("document_version")]
    public string? DocumentVersion { get; set; }

    [JsonPropertyName("index_generation")]
    public string? IndexGeneration { get; set; }

    // ----- Second edition: evidence locator (DocumentChunk.Locator) -----
    // All null when the chunk has no locator; the offsets are then the record's own.

    [JsonPropertyName("locator_start_offset")]
    public int? LocatorStartOffset { get; set; }

    [JsonPropertyName("locator_end_offset")]
    public int? LocatorEndOffset { get; set; }

    [JsonPropertyName("page_number")]
    public int? PageNumber { get; set; }

    [JsonPropertyName("region_x")]
    public double? RegionX { get; set; }

    [JsonPropertyName("region_y")]
    public double? RegionY { get; set; }

    [JsonPropertyName("region_width")]
    public double? RegionWidth { get; set; }

    [JsonPropertyName("region_height")]
    public double? RegionHeight { get; set; }

    [JsonPropertyName("section_path")]
    public string? SectionPath { get; set; }
}
