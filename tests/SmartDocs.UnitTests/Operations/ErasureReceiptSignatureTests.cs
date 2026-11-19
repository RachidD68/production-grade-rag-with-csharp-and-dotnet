using System.Security.Cryptography;
using SmartDocs.Operations;
using SmartDocs.Operations.Compliance;

namespace SmartDocs.UnitTests.Operations;

public sealed class ErasureReceiptSignatureTests
{
    private static readonly DateTimeOffset Received = new(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);

    private static DeletionAuditEntry Deletion() =>
        new("usr-alice", ["usr-alice#0"], ["entity-alice"], "dpo", Received.AddHours(2));

    [Fact]
    public void Receipt_verifies_from_its_json_with_only_the_published_public_key()
    {
        using var signer = EcdsaErasureReceiptSigner.Create("receipt-key-2026-11");
        var receipt = new ErasureReceiptGenerator(signer).Build("req-1", Received, Deletion());

        // What a subject or regulator holds: the receipt JSON and the published key.
        var json = ErasureReceiptGenerator.ToJson(receipt);
        var published = new Dictionary<string, string> { [signer.KeyId] = signer.ExportPublicKeyPem() };

        var parsed = ErasureReceiptGenerator.FromJson(json);
        Assert.Equal("receipt-key-2026-11", parsed.KeyId);
        Assert.Equal("ES256", parsed.Algorithm);
        Assert.True(ErasureReceiptVerifier.Verify(parsed, published));
        Assert.DoesNotContain("PRIVATE", published[signer.KeyId], StringComparison.Ordinal);
    }

    [Fact]
    public void Tampered_receipt_fails_public_key_verification()
    {
        using var signer = EcdsaErasureReceiptSigner.Create("k1");
        var receipt = new ErasureReceiptGenerator(signer).Build("req-1", Received, Deletion());
        var pem = signer.ExportPublicKeyPem();

        Assert.True(ErasureReceiptVerifier.Verify(receipt, pem));
        Assert.False(ErasureReceiptVerifier.Verify(receipt with { SubjectId = "usr-mallory" }, pem));
        Assert.False(ErasureReceiptVerifier.Verify(receipt with { SlaMet = !receipt.SlaMet }, pem));
        Assert.False(ErasureReceiptVerifier.Verify(receipt with { DueAt = receipt.DueAt.AddMonths(2) }, pem));
        Assert.False(ErasureReceiptVerifier.Verify(receipt with { Extended = true, ExtensionReason = "backdated" }, pem));
        Assert.False(ErasureReceiptVerifier.Verify(receipt with { KeyId = "k2" }, pem));
        Assert.False(ErasureReceiptVerifier.Verify(receipt with { Signature = "not-base64!" }, pem));
    }

    [Fact]
    public void Receipt_signed_by_another_key_fails_verification()
    {
        using var signer = EcdsaErasureReceiptSigner.Create("k1");
        using var other = EcdsaErasureReceiptSigner.Create("k1");
        var receipt = new ErasureReceiptGenerator(signer).Build("req-1", Received, Deletion());
        Assert.False(ErasureReceiptVerifier.Verify(receipt, other.ExportPublicKeyPem()));
    }

    [Fact]
    public void Unknown_key_id_or_algorithm_fails_verification()
    {
        using var signer = EcdsaErasureReceiptSigner.Create("k1");
        var receipt = new ErasureReceiptGenerator(signer).Build("req-1", Received, Deletion());
        var published = new Dictionary<string, string> { ["k-other"] = signer.ExportPublicKeyPem() };
        Assert.False(ErasureReceiptVerifier.Verify(receipt, published));
        Assert.False(ErasureReceiptVerifier.Verify(receipt with { Algorithm = "HS256" }, signer.ExportPublicKeyPem()));
    }

    [Fact]
    public void Signer_rejects_a_key_that_is_not_P256()
    {
        using var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        Assert.Throws<ArgumentException>(() => new EcdsaErasureReceiptSigner(p384, "k"));
    }
}
