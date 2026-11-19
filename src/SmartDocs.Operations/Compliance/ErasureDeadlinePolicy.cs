namespace SmartDocs.Operations.Compliance;

/// <summary>
/// The response deadline that applies to one erasure request.
/// </summary>
/// <param name="DueAt">The last instant at which the request is answered on time.</param>
/// <param name="Extended">
/// <see langword="true"/> when the deadline was extended because the subject was
/// told about the extension within the initial period.
/// </param>
/// <param name="ExtensionReason">
/// The recorded reason for the extension when <paramref name="Extended"/> is
/// <see langword="true"/>; otherwise <see langword="null"/>.
/// </param>
public sealed record ErasureDeadline(DateTimeOffset DueAt, bool Extended, string? ExtensionReason = null);

/// <summary>
/// An extension of the response period: when the subject was told about it and
/// why. GDPR Article 12(3) allows two further months "where necessary, taking into
/// account the complexity and number of the requests", and the subject must be told
/// within the first month together with the reasons, so a reason is mandatory.
/// </summary>
public sealed record ErasureExtension
{
    /// <summary>Record an extension notice.</summary>
    /// <param name="noticeSentAt">When the subject was told the deadline is extended.</param>
    /// <param name="reason">Why the extension is necessary (stated to the subject).</param>
    /// <exception cref="ArgumentException"><paramref name="reason"/> is empty.</exception>
    public ErasureExtension(DateTimeOffset noticeSentAt, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        NoticeSentAt = noticeSentAt;
        Reason = reason;
    }

    /// <summary>When the subject was told the deadline is extended.</summary>
    public DateTimeOffset NoticeSentAt { get; }

    /// <summary>The recorded reason for the extension.</summary>
    public string Reason { get; }
}

/// <summary>
/// Computes the response deadline for an erasure request. Injected into
/// <see cref="ErasureReceiptGenerator"/> so the calendar rule is a policy decision
/// (reviewed by counsel) rather than a constant buried in the receipt code.
/// </summary>
public interface IErasureDeadlinePolicy
{
    /// <summary>
    /// Compute the deadline for a request received at <paramref name="receivedAt"/>.
    /// </summary>
    /// <param name="receivedAt">
    /// When the request was received. The offset is preserved, so pass the instant
    /// in the controller's legal time zone if the calendar month must be counted
    /// there.
    /// </param>
    /// <param name="extension">
    /// The extension notice sent to the subject (with its reason), or
    /// <see langword="null"/> when none was sent.
    /// </param>
    ErasureDeadline Compute(DateTimeOffset receivedAt, ErasureExtension? extension);
}

/// <summary>
/// Default deadline policy, modelled on GDPR Article 12(3): answer within one
/// calendar month of receipt, extendable by two further months when the subject
/// is told about the extension, and why, within that first month.
/// </summary>
/// <remarks>
/// <para>
/// The month arithmetic uses <see cref="DateTimeOffset.AddMonths(int)"/>, which
/// clamps to the last day of a shorter month: a request received on 31 January is
/// due on 28 February (29 February in a leap year), not after a fixed 30 days.
/// A request received on 5 March is due on 5 April.
/// </para>
/// <para>
/// Not modelled here, on purpose: non-working days, public holidays and any
/// national rule that moves a deadline falling on them. Those are jurisdiction
/// and counsel decisions; implement <see cref="IErasureDeadlinePolicy"/> to apply
/// them. This class is an engineering default, not legal advice.
/// </para>
/// </remarks>
public sealed class CalendarMonthDeadlinePolicy : IErasureDeadlinePolicy
{
    /// <summary>The shared default instance.</summary>
    public static CalendarMonthDeadlinePolicy Instance { get; } = new();

    /// <inheritdoc />
    public ErasureDeadline Compute(DateTimeOffset receivedAt, ErasureExtension? extension)
    {
        var due = receivedAt.AddMonths(1);

        // An extension counts only if the notice reached the subject within the
        // first month; a late notice does not move the deadline.
        if (extension is { } ext && ext.NoticeSentAt >= receivedAt && ext.NoticeSentAt <= due)
        {
            return new ErasureDeadline(receivedAt.AddMonths(3), Extended: true, ExtensionReason: ext.Reason);
        }
        return new ErasureDeadline(due, Extended: false);
    }
}
