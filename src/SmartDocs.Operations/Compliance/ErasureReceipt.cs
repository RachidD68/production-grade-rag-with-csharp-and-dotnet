using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartDocs.Operations.Compliance;

/// <summary>
/// Per-store breakdown line on an erasure receipt. Exactly one of
/// <see cref="RecordsErased"/> / <see cref="RecordsRedacted"/> is set, depending
/// on whether the store hard-deletes (vector, graph) or redacts in place
/// (audit-log PII).
/// </summary>
public sealed record ErasureStoreResult(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("recordsErased")] int? RecordsErased,
    [property: JsonPropertyName("recordsRedacted")] int? RecordsRedacted,
    [property: JsonPropertyName("completedAt")] DateTimeOffset CompletedAt);

/// <summary>
/// The signed receipt a subject (or regulator) gets back after a GDPR Article 17
/// erasure. Composes the Ch 22 <see cref="GdprDeletionPipeline"/> output (the
/// per-store record counts) with an ECDSA P-256 signature (<c>ES256</c>) over the
/// receipt's canonical bytes. Anyone holding the public key published under
/// <see cref="KeyId"/> can check that the receipt is unchanged since the
/// controller signed it (see <see cref="ErasureReceiptVerifier"/>); only the
/// private-key holder can produce one. JSON shape:
/// <c>{ requestId, subjectId, receivedAt, dueAt, extended, extensionReason?, completedAt, slaMet, stores[], keyId, algorithm, signature }</c>.
/// <see cref="DueAt"/> is the response deadline the injected
/// <see cref="IErasureDeadlinePolicy"/> computed, <see cref="Extended"/> says
/// whether an extension notice moved it (with <see cref="ExtensionReason"/>), and <see cref="SlaMet"/> compares
/// completion against that applicable date.
/// </summary>
public sealed record ErasureReceipt(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("subjectId")] string SubjectId,
    [property: JsonPropertyName("receivedAt")] DateTimeOffset ReceivedAt,
    [property: JsonPropertyName("dueAt")] DateTimeOffset DueAt,
    [property: JsonPropertyName("extended")] bool Extended,
    [property: JsonPropertyName("extensionReason")] string? ExtensionReason,
    [property: JsonPropertyName("completedAt")] DateTimeOffset CompletedAt,
    [property: JsonPropertyName("slaMet")] bool SlaMet,
    [property: JsonPropertyName("stores")] IReadOnlyList<ErasureStoreResult> Stores,
    [property: JsonPropertyName("keyId")] string KeyId,
    [property: JsonPropertyName("algorithm")] string Algorithm,
    [property: JsonPropertyName("signature")] string Signature);

/// <summary>
/// Builds and signs an <see cref="ErasureReceipt"/> from a completed
/// <see cref="DeletionAuditEntry"/>. The signature is ECDSA P-256 over SHA-256,
/// encoded base64url (no padding) and computed by an injected
/// <see cref="IErasureReceiptSigner"/> over
/// <see cref="CanonicalBytes"/>: the receipt serialized as compact UTF-8 JSON in
/// declaration order with <c>signature</c> set to the empty string (the key id and
/// algorithm are covered). The deadline comes from an injected
/// <see cref="IErasureDeadlinePolicy"/> (default
/// <see cref="CalendarMonthDeadlinePolicy"/>: one calendar month, three when an
/// extension notice was sent in time); the SLA is met when completion lands on
/// or before that date.
/// </summary>
public sealed class ErasureReceiptGenerator
{
    private static readonly JsonSerializerOptions CanonicalJson = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly IErasureReceiptSigner _signer;
    private readonly IErasureDeadlinePolicy _deadlinePolicy;

    /// <summary>Create a generator.</summary>
    /// <param name="signer">Asymmetric signer whose public key is published under its key id.</param>
    /// <param name="deadlinePolicy">
    /// Deadline rule; defaults to <see cref="CalendarMonthDeadlinePolicy"/>.
    /// </param>
    public ErasureReceiptGenerator(IErasureReceiptSigner signer, IErasureDeadlinePolicy? deadlinePolicy = null)
    {
        ArgumentNullException.ThrowIfNull(signer);
        _signer = signer;
        _deadlinePolicy = deadlinePolicy ?? CalendarMonthDeadlinePolicy.Instance;
    }

    /// <summary>
    /// Build a signed receipt from the pipeline's <paramref name="deletion"/>
    /// result. <paramref name="requestId"/> ties back to the inbound erasure
    /// request; <paramref name="receivedAt"/> is when the request arrived (used
    /// for the SLA check). <paramref name="redactedAuditRecords"/> optionally adds
    /// an audit-log redaction line for PII scrubbed rather than hard-deleted.
    /// <paramref name="extension"/> is the extension notice sent to the subject,
    /// with its reason (null when there was none).
    /// </summary>
    public ErasureReceipt Build(
        string requestId,
        DateTimeOffset receivedAt,
        DeletionAuditEntry deletion,
        int redactedAuditRecords = 0,
        ErasureExtension? extension = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestId);
        ArgumentNullException.ThrowIfNull(deletion);

        var stores = new List<ErasureStoreResult>
        {
            new("vector-store", RecordsErased: deletion.ChunkIds.Count, RecordsRedacted: null, deletion.CompletedUtc),
            new("graph-store", RecordsErased: deletion.GraphEntityIds.Count, RecordsRedacted: null, deletion.CompletedUtc),
        };
        if (redactedAuditRecords > 0)
        {
            stores.Add(new("audit-log", RecordsErased: null, RecordsRedacted: redactedAuditRecords, deletion.CompletedUtc));
        }

        var deadline = _deadlinePolicy.Compute(receivedAt, extension);
        var slaMet = deletion.CompletedUtc <= deadline.DueAt;

        // Sign the receipt with an empty signature placeholder so the signed
        // bytes are deterministic and independent of the signature itself.
        var unsigned = new ErasureReceipt(
            RequestId: requestId,
            SubjectId: deletion.SubjectId,
            ReceivedAt: receivedAt,
            DueAt: deadline.DueAt,
            Extended: deadline.Extended,
            ExtensionReason: deadline.ExtensionReason,
            CompletedAt: deletion.CompletedUtc,
            SlaMet: slaMet,
            Stores: stores,
            KeyId: _signer.KeyId,
            Algorithm: _signer.Algorithm,
            Signature: string.Empty);

        var signature = _signer.Sign(CanonicalBytes(unsigned));
        return unsigned with { Signature = Base64Url.EncodeToString(signature) };
    }

    /// <summary>
    /// Verify a receipt with this generator's own public key. A third party uses
    /// <see cref="ErasureReceiptVerifier"/> with the published key instead.
    /// </summary>
    public bool Verify(ErasureReceipt receipt) =>
        ErasureReceiptVerifier.Verify(receipt, _signer.ExportPublicKeyPem());

    /// <summary>
    /// The bytes the signature covers: compact UTF-8 JSON of
    /// <paramref name="receipt"/> with its <c>signature</c> set to the empty string.
    /// </summary>
    public static byte[] CanonicalBytes(ErasureReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return JsonSerializer.SerializeToUtf8Bytes(receipt with { Signature = string.Empty }, CanonicalJson);
    }

    /// <summary>Serialize a receipt to the chapter's pretty JSON shape.</summary>
    public static string ToJson(ErasureReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        return JsonSerializer.Serialize(receipt, PrettyJson);
    }

    /// <summary>Parse a receipt from its JSON form (as handed to the subject).</summary>
    /// <exception cref="JsonException">The text is not a receipt.</exception>
    public static ErasureReceipt FromJson(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        return JsonSerializer.Deserialize<ErasureReceipt>(json, PrettyJson)
            ?? throw new JsonException("The JSON does not contain an erasure receipt.");
    }
}
