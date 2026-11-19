using System.Text;
using SmartDocs.Operations;
using SmartDocs.Operations.Compliance;

namespace SmartDocs.UnitTests.Operations;

public sealed class ErasureComplianceTests
{
    private static readonly byte[] Key = Encoding.UTF8.GetBytes("unit-test-key");

    private const string Reason = "Complex request: 14 source systems to search.";

    private static DeletionAuditEntry Done(DateTimeOffset completed) =>
        new("usr-alice", [], [], "dpo", completed);

    [Fact]
    public void Deadline_31_January_is_28_February_so_1_March_is_late()
    {
        var received = new DateTimeOffset(2026, 1, 31, 10, 0, 0, TimeSpan.Zero);
        var gen = new ErasureReceiptGenerator(ErasureReceiptGenerator.HmacSigner(Key));
        var receipt = gen.Build("req-1", received, Done(new DateTimeOffset(2026, 3, 1, 9, 0, 0, TimeSpan.Zero)));
        Assert.False(receipt.SlaMet);
    }

    [Fact]
    public void Deadline_5_March_answered_5_April_is_on_time()
    {
        var received = new DateTimeOffset(2026, 3, 5, 10, 0, 0, TimeSpan.Zero);
        var gen = new ErasureReceiptGenerator(ErasureReceiptGenerator.HmacSigner(Key));
        var receipt = gen.Build("req-1", received, Done(new DateTimeOffset(2026, 4, 5, 9, 0, 0, TimeSpan.Zero)));
        Assert.True(receipt.SlaMet);
    }

    [Theory]
    [InlineData(2026, 1, 31, 2026, 2, 28)] // clamps to the end of a short month
    [InlineData(2028, 1, 31, 2028, 2, 29)] // leap year
    [InlineData(2028, 2, 29, 2028, 3, 29)] // received on 29 February
    [InlineData(2026, 3, 5, 2026, 4, 5)]
    public void CalendarMonthDeadlinePolicy_counts_one_calendar_month(
        int ry, int rm, int rd, int dy, int dm, int dd)
    {
        var received = new DateTimeOffset(ry, rm, rd, 10, 0, 0, TimeSpan.Zero);
        var deadline = CalendarMonthDeadlinePolicy.Instance.Compute(received, extension: null);
        Assert.Equal(new DateTimeOffset(dy, dm, dd, 10, 0, 0, TimeSpan.Zero), deadline.DueAt);
        Assert.False(deadline.Extended);
    }

    [Fact]
    public void CalendarMonthDeadlinePolicy_extends_to_three_months_when_notice_sent_in_first_month()
    {
        var received = new DateTimeOffset(2026, 1, 31, 10, 0, 0, TimeSpan.Zero);
        var deadline = CalendarMonthDeadlinePolicy.Instance.Compute(received, new ErasureExtension(received.AddDays(20), Reason));
        Assert.True(deadline.Extended);
        Assert.Equal(Reason, deadline.ExtensionReason);
        Assert.Equal(new DateTimeOffset(2026, 4, 30, 10, 0, 0, TimeSpan.Zero), deadline.DueAt);
    }

    [Fact]
    public void CalendarMonthDeadlinePolicy_ignores_an_extension_notice_sent_after_the_first_month()
    {
        var received = new DateTimeOffset(2026, 3, 5, 10, 0, 0, TimeSpan.Zero);
        var deadline = CalendarMonthDeadlinePolicy.Instance.Compute(received, new ErasureExtension(received.AddMonths(1).AddDays(1), Reason));
        Assert.False(deadline.Extended);
        Assert.Null(deadline.ExtensionReason);
        Assert.Equal(received.AddMonths(1), deadline.DueAt);
    }

    [Fact]
    public void Receipt_with_lawful_extension_meets_sla_against_the_extended_date()
    {
        var received = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var gen = new ErasureReceiptGenerator(ErasureReceiptGenerator.HmacSigner(Key));
        var receipt = gen.Build("req-1", received, Done(received.AddDays(45)),
            extension: new ErasureExtension(received.AddDays(10), Reason));
        Assert.True(receipt.Extended);
        Assert.Equal(Reason, receipt.ExtensionReason);
        Assert.Equal(received.AddMonths(3), receipt.DueAt);
        Assert.True(receipt.SlaMet);
    }

    [Fact]
    public void Receipt_without_extension_has_no_reason_and_is_due_after_one_month()
    {
        var received = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero);
        var gen = new ErasureReceiptGenerator(ErasureReceiptGenerator.HmacSigner(Key));
        var receipt = gen.Build("req-1", received, Done(received.AddDays(45)));
        Assert.False(receipt.Extended);
        Assert.Null(receipt.ExtensionReason);
        Assert.Equal(received.AddMonths(1), receipt.DueAt);
        Assert.False(receipt.SlaMet);
        Assert.DoesNotContain("extensionReason", ErasureReceiptGenerator.ToJson(receipt), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Extension_requires_a_recorded_reason(string reason) =>
        Assert.ThrowsAny<ArgumentException>(() => new ErasureExtension(DateTimeOffset.UtcNow, reason));
}
