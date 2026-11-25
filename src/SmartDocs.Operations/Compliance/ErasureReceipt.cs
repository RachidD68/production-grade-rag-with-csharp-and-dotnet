using System.Buffers.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SmartDocs.Operations.Compliance;

/// <summary>
/// Per-store result of an erasure, as recorded by <see cref="GdprDeletionPipeline"/>
/// and printed on the receipt. Exactly one of <see cref="RecordsErased"/> /
/// <see cref="RecordsRedacted"/> is set, depending on whether the store deletes
/// or redacts in place (audit-log PII); the count is what the store reported as
/// actually present and removed, not the number of ids requested.
/// <see cref="Remaining"/> is the verification count read back after the erasure
/// and <see cref="Verified"/> is <see langword="true"/> only when it is zero.
/// </summary>
/// <param name="Name">The store name.</param>
/// <param name="Stage">The processing stage (<see cref="ErasureStage"/>).</param>
/// <param name="RecordsErased">Records deleted, for a deleting store.</param>
/// <param name="RecordsRedacted">Records redacted, for a redacting store.</param>
/// <param name="Remaining">Records still served after the erasure; null when the store failed.</param>
/// <param name="Verified">Whether <paramref name="Remaining"/> is zero.</param>
/// <param name="CompletedAt">When the store was processed.</param>
public sealed record ErasureStoreResult(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("stage"), JsonConverter(typeof(JsonStringEnumConverter<ErasureStage>))] ErasureStage Stage,
    [property: JsonPropertyName("recordsErased")] int? RecordsErased,
    [property: JsonPropertyName("recordsRedacted")] int? RecordsRedacted,
    [property: JsonPropertyName("remaining")] int? Remaining,
    [property: JsonPropertyName("verified")] bool Verified,
    [property: JsonPropertyName("completedAt")] DateTimeOffset CompletedAt)
{
    /// <summary>
    /// The failure that left the store unverified, if any. Kept in the audit log;
    /// never present on a receipt, which is only issued for a complete erasure.
    /// </summary>
    [JsonPropertyName("error")]
    public string? Error { get; init; }

    /// <summary>
    /// Per index generation, the rows the store erased (set by an
    /// <see cref="IReceiptAwareErasureStore"/> such as <see cref="GenerationAwareErasureStore"/>);
    /// null, and absent from the receipt JSON, for every other store.
    /// </summary>
    [JsonPropertyName("generations")]
    public IReadOnlyList<GenerationErasureCount>? Generations { get; init; }

    /// <summary>Build the result line for <paramref name="store"/>.</summary>
    public static ErasureStoreResult For(IErasureStore store, int affected, int? remaining, DateTimeOffset completedAt)
    {
        ArgumentNullException.ThrowIfNull(store);
        var redacts = store.Effect == ErasureEffect.Redacted;
        return new ErasureStoreResult(
            Name: store.Name,
            Stage: store.Stage,
            RecordsErased: redacts ? null : affected,
            RecordsRedacted: redacts ? affected : null,
            Remaining: remaining,
            Verified: remaining == 0,
            CompletedAt: completedAt);
    }
}

/// <summary>
/// The signed receipt a subject (or regulator) gets back after a GDPR Article 17
/// erasure. Composes the Ch 22 <see cref="GdprDeletionPipeline"/> output (per
/// store: what was erased or redacted and verified) with an ECDSA P-256 signature
/// (<c>ES256</c>) over the receipt's canonical bytes. Anyone holding the public key
/// published under <see cref="KeyId"/> can check that the receipt is unchanged
/// since the controller signed it (see <see cref="ErasureReceiptVerifier"/>); only
/// the private-key holder can produce one. JSON shape:
/// <c>{ requestId, subjectId, receivedAt, dueAt, extended, extensionReason?, completedAt, slaMet, stores[], outOfScope[], keyId, algorithm, signature }</c>.
/// <see cref="DueAt"/> is the response deadline the injected
/// <see cref="IErasureDeadlinePolicy"/> computed, <see cref="Extended"/> says
/// whether an extension notice moved it (with <see cref="ExtensionReason"/>), and <see cref="SlaMet"/> compares
/// completion against that applicable date.
/// </summary>
/// <remarks>
/// The receipt attests to what the system recorded and verified in the stores of
/// its inventory. It does not claim the erasure was exhaustive or legally
/// sufficient; <see cref="OutOfScope"/> lists what it does not cover.
/// </remarks>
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
    [property: JsonPropertyName("outOfScope")] IReadOnlyList<string> OutOfScope,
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
    /// What every receipt states it does not cover, unless the caller passes its
    /// own list to <see cref="Build"/>.
    /// </summary>
    public static IReadOnlyList<string> DefaultOutOfScope { get; } =
    [
        "Backups and snapshots: not erased by this run; the erasure is re-applied from the erasure log after any restore.",
        "Physical purge: verified as no longer served; stores that delete logically (for example Qdrant, until its optimizer rewrites the segment and its WAL rolls over) remove the bytes later.",
        "Stores and copies outside the inventory listed in stores[].",
    ];

    /// <summary>
    /// Build a signed receipt from a complete pipeline run. The store lines are the
    /// pipeline's verified per-store results; the deadline is computed from the
    /// request's receipt time and extension notice.
    /// </summary>
    /// <param name="deletion">A run whose <see cref="DeletionAuditEntry.Complete"/> is true.</param>
    /// <param name="outOfScope">What the receipt does not cover; defaults to <see cref="DefaultOutOfScope"/>.</param>
    /// <exception cref="InvalidOperationException">
    /// The run is not complete: a receipt is never issued for an unverified erasure.
    /// </exception>
    public ErasureReceipt Build(DeletionAuditEntry deletion, IReadOnlyList<string>? outOfScope = null)
    {
        ArgumentNullException.ThrowIfNull(deletion);
        if (!deletion.Complete || deletion.Stores.Any(s => !s.Verified) || deletion.Status != ErasureCompletion.Complete)
        {
            throw new InvalidOperationException(
                $"Erasure request '{deletion.RequestId}' is not complete and verified in every store ({deletion.Describe()}); resume it before issuing a receipt.");
        }

        var deadline = _deadlinePolicy.Compute(deletion.ReceivedAt, deletion.Extension);
        var slaMet = deletion.CompletedUtc <= deadline.DueAt;

        // Sign the receipt with an empty signature placeholder so the signed
        // bytes are deterministic and independent of the signature itself.
        var unsigned = new ErasureReceipt(
            RequestId: deletion.RequestId,
            SubjectId: deletion.SubjectId,
            ReceivedAt: deletion.ReceivedAt,
            DueAt: deadline.DueAt,
            Extended: deadline.Extended,
            ExtensionReason: deadline.ExtensionReason,
            CompletedAt: deletion.CompletedUtc,
            SlaMet: slaMet,
            Stores: [.. deletion.Stores],
            OutOfScope: [.. outOfScope ?? DefaultOutOfScope],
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
