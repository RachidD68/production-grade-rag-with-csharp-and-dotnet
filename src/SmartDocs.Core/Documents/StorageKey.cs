using SmartDocs.Core.Hashing;

namespace SmartDocs.Core.Documents;

/// <summary>
/// The identity of one stored row: the owning tenant, the chunk id and the document
/// version. Two tenants can both own <c>doc-1#0</c>, and two versions of one chunk
/// coexist between publish and collect, so the chunk id alone is not a row identity.
/// </summary>
/// <remarks>
/// Value equality over the three components. A key is never parsed back from a
/// string: <see cref="ToString"/> is for display only, and <see cref="ToPointKey"/>
/// is the input a store derives its point id from. A row with no tenant and no
/// version is <em>unstamped</em> (a row written before second-edition stamping); its
/// point key is the chunk id itself, so existing point ids are unchanged. A tenant or
/// version is either <see langword="null"/> or non-blank: an empty or whitespace stamp
/// throws <see cref="ArgumentException"/>, because it would digest like a missing one.
/// </remarks>
/// <param name="TenantId">The owning tenant; <see langword="null"/> for an unstamped row.</param>
/// <param name="ChunkId">The chunk id, <c>{DocumentId}#{ChunkIndex}</c> or a representation id.</param>
/// <param name="Version">The document version of the row; <see langword="null"/> when unversioned.</param>
public readonly record struct StorageKey(string? TenantId, string ChunkId, string? Version)
{
    /// <summary>The owning tenant; <see langword="null"/> or a non-blank id, never empty or whitespace.</summary>
    /// <exception cref="ArgumentException">The value is empty or whitespace.</exception>
    public string? TenantId { get; init => field = NullOrNonBlank(value, nameof(TenantId)); } = NullOrNonBlank(TenantId, nameof(TenantId));

    /// <summary>The chunk id; never null.</summary>
    public string ChunkId { get; init; } = ChunkId ?? throw new ArgumentNullException(nameof(ChunkId));

    /// <summary>The document version; <see langword="null"/> or a non-blank stamp, never empty or whitespace.</summary>
    /// <exception cref="ArgumentException">The value is empty or whitespace.</exception>
    public string? Version { get; init => field = NullOrNonBlank(value, nameof(Version)); } = NullOrNonBlank(Version, nameof(Version));

    /// <summary>True when the row carries a tenant or a version stamp.</summary>
    public bool IsStamped => TenantId is not null || Version is not null;

    /// <summary>
    /// The input to a store's point id. An unstamped key returns <see cref="ChunkId"/>
    /// unchanged. A stamped key returns
    /// <c>KeyDigest.Of(TenantId ?? "", ChunkId, Version ?? "")</c>, which stays
    /// unambiguous when the chunk id itself contains <c>/</c>, <c>@</c> or <c>#</c>
    /// (memory chunk ids embed user ids).
    /// </summary>
    public string ToPointKey() =>
        IsStamped ? KeyDigest.Of(TenantId ?? string.Empty, ChunkId, Version ?? string.Empty) : ChunkId;

    /// <summary>Display form <c>{tenant}/{chunkId}@{version}</c>, each missing part omitted. Not an identity.</summary>
    public override string ToString() =>
        (TenantId is null ? string.Empty : TenantId + "/") + ChunkId + (Version is null ? string.Empty : "@" + Version);

    // A blank stamp would digest exactly like a missing one (ToPointKey maps null to ""),
    // so ("", c, v) and (null, c, v) would share a point while comparing unequal.
    private static string? NullOrNonBlank(string? value, string name) =>
        value is null || !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new ArgumentException("A stamp must be null or non-blank; an empty or whitespace value would alias the unstamped point key.", name);

    /// <summary>The key of a row with no tenant and no version stamp.</summary>
    public static StorageKey Unstamped(string chunkId)
    {
        ArgumentException.ThrowIfNullOrEmpty(chunkId);
        return new StorageKey(null, chunkId, null);
    }
}
