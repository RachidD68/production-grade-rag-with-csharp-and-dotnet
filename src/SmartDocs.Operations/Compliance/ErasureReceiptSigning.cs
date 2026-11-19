using System.Buffers.Text;
using System.Security.Cryptography;

namespace SmartDocs.Operations.Compliance;

/// <summary>
/// Signs erasure receipts with an asymmetric key. The private key stays with the
/// controller; the public key is published under <see cref="KeyId"/> so a data
/// subject, a regulator or an auditor can verify a receipt without holding any
/// secret, and without being able to forge one.
/// </summary>
/// <remarks>
/// A production implementation keeps the private key in a key-management service
/// (for example an Azure Key Vault EC P-256 key, which signs a SHA-256 digest with
/// ES256 and returns the same IEEE P1363 <c>r||s</c> encoding this repo uses) and
/// publishes the matching public key and key id. Rotate by issuing a new key id;
/// keep publishing retired public keys for as long as receipts signed with them
/// must stay verifiable.
/// </remarks>
public interface IErasureReceiptSigner
{
    /// <summary>The published identifier of the signing key, recorded on every receipt.</summary>
    string KeyId { get; }

    /// <summary>The JOSE algorithm name of the signature (<c>ES256</c>).</summary>
    string Algorithm { get; }

    /// <summary>
    /// Sign <paramref name="data"/> and return the raw signature bytes
    /// (ECDSA P-256 over SHA-256, IEEE P1363 fixed-length <c>r||s</c>, 64 bytes).
    /// </summary>
    byte[] Sign(byte[] data);

    /// <summary>The public key as a SubjectPublicKeyInfo PEM block, for publication.</summary>
    string ExportPublicKeyPem();
}

/// <summary>
/// In-process ECDSA P-256 / SHA-256 (<c>ES256</c>) receipt signer built on
/// <see cref="ECDsa"/>. Suitable for samples, tests and hosts that load the key
/// from a secret store; a key-management-service signer implements
/// <see cref="IErasureReceiptSigner"/> the same way without the private key ever
/// entering the process.
/// </summary>
public sealed class EcdsaErasureReceiptSigner : IErasureReceiptSigner, IDisposable
{
    /// <summary>The algorithm name this signer emits.</summary>
    public const string Es256 = "ES256";

    private readonly ECDsa _key;
    private readonly bool _ownsKey;

    /// <summary>
    /// Wrap an existing P-256 private key. The caller keeps ownership of
    /// <paramref name="privateKey"/> and disposes it.
    /// </summary>
    /// <param name="privateKey">An ECDSA key on the NIST P-256 curve, with its private part.</param>
    /// <param name="keyId">The published key id recorded on each receipt.</param>
    /// <exception cref="ArgumentException">The key is not a P-256 key.</exception>
    public EcdsaErasureReceiptSigner(ECDsa privateKey, string keyId)
        : this(privateKey, keyId, ownsKey: false)
    {
    }

    private EcdsaErasureReceiptSigner(ECDsa privateKey, string keyId, bool ownsKey)
    {
        ArgumentNullException.ThrowIfNull(privateKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        if (privateKey.KeySize != 256)
        {
            throw new ArgumentException("Erasure receipts are signed with ECDSA P-256 (ES256).", nameof(privateKey));
        }
        _key = privateKey;
        _ownsKey = ownsKey;
        KeyId = keyId;
    }

    /// <summary>Generate a fresh P-256 key pair owned (and disposed) by the signer.</summary>
    /// <param name="keyId">The key id to publish the public key under.</param>
    public static EcdsaErasureReceiptSigner Create(string keyId) =>
        new(ECDsa.Create(ECCurve.NamedCurves.nistP256), keyId, ownsKey: true);

    /// <inheritdoc />
    public string KeyId { get; }

    /// <inheritdoc />
    public string Algorithm => Es256;

    /// <inheritdoc />
    public byte[] Sign(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return _key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    /// <inheritdoc />
    public string ExportPublicKeyPem() => _key.ExportSubjectPublicKeyInfoPem();

    /// <inheritdoc />
    public void Dispose()
    {
        if (_ownsKey)
        {
            _key.Dispose();
        }
    }
}

/// <summary>
/// Verifies an <see cref="ErasureReceipt"/> with a published public key only. This
/// is the check a data subject or regulator runs: it needs the receipt and the
/// public key published under the receipt's <see cref="ErasureReceipt.KeyId"/>,
/// never the controller's private key.
/// </summary>
public static class ErasureReceiptVerifier
{
    /// <summary>
    /// Verify <paramref name="receipt"/> against a set of published keys
    /// (key id to SubjectPublicKeyInfo PEM). Returns <see langword="false"/> when the
    /// receipt's key id is not published.
    /// </summary>
    public static bool Verify(ErasureReceipt receipt, IReadOnlyDictionary<string, string> publishedKeys)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentNullException.ThrowIfNull(publishedKeys);
        return receipt.KeyId is not null
            && publishedKeys.TryGetValue(receipt.KeyId, out var pem)
            && Verify(receipt, pem);
    }

    /// <summary>
    /// Verify <paramref name="receipt"/> with one public key (SubjectPublicKeyInfo PEM).
    /// Returns <see langword="false"/> on any tampering, a wrong key, an unsupported
    /// algorithm or a malformed signature.
    /// </summary>
    public static bool Verify(ErasureReceipt receipt, string publicKeyPem)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPem);

        if (!string.Equals(receipt.Algorithm, EcdsaErasureReceiptSigner.Es256, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] signature;
        try
        {
            signature = Base64Url.DecodeFromChars(receipt.Signature ?? string.Empty);
        }
        catch (FormatException)
        {
            return false;
        }

        using var key = ECDsa.Create();
        key.ImportFromPem(publicKeyPem);
        if (key.KeySize != 256)
        {
            return false;
        }
        var canonical = ErasureReceiptGenerator.CanonicalBytes(receipt);
        return key.VerifyData(canonical, signature, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }
}
