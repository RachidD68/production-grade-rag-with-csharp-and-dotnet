using System.Security.Cryptography;
using System.Text;
using SmartDocs.Core.Documents;

namespace RagInDotNet.Samples.MeasuredBaseline;

/// <summary>
/// The nineteen single-chunk HR policy documents that the gold set
/// <c>data/eval-sets/smartdocs-hr.jsonl</c> was written for. The texts are the
/// eval runner's corpus, copied here so the sample runs on its own; the manifest's
/// corpus fingerprint pins them, and a unit test fails if the two copies drift.
/// </summary>
internal static class HrCorpus
{
    private static readonly (string DocId, string Title, string Text)[] Specs =
    [
        ("hr-remote", "Remote Work Policy",
            "Remote work is allowed up to three days per week with prior manager approval. " +
            "Employees must remain available during core hours of 10 AM to 3 PM local time."),
        ("hr-vacation", "Annual Vacation Policy",
            "Employees accrue twenty paid vacation days per fiscal year, earned monthly. " +
            "Unused vacation days roll over up to a maximum of ten into the next fiscal year."),
        ("hr-sick", "Sick Leave Policy",
            "Sick leave is unlimited for employees in good standing. " +
            "Sick leave beyond ten consecutive days requires a medical certificate."),
        ("hr-parental", "Parental Leave Policy",
            "Parental leave provides sixteen weeks of fully paid time off for new parents. " +
            "Notify HR at least thirty days before your intended leave start date."),
        ("hr-stipend", "Home Office Equipment Stipend",
            "The home office equipment stipend is fifteen hundred dollars per year. " +
            "Submit receipts through the expense portal within thirty days of purchase."),
        ("hr-training", "Professional Development Budget",
            "Each employee receives an annual professional development budget of two thousand dollars. " +
            "Eligible expenses include conferences, online courses, and certification exams."),
        ("hr-referral", "Employee Referral Bonus",
            "The employee referral bonus is three thousand dollars per successful hire. " +
            "The referred candidate must remain employed for at least ninety days."),
        ("hr-conduct", "Code of Conduct",
            "The code of conduct prohibits harassment, discrimination, and retaliation. " +
            "Violations may be reported anonymously through the ethics hotline."),
        ("hr-expenses", "Travel Expense Reimbursement",
            "Business travel expenses are reimbursed when submitted with itemized receipts. " +
            "Daily meal allowances are capped at seventy-five dollars while traveling."),
        ("hr-payroll", "Payroll Schedule",
            "Salaries are paid on the last business day of each month by direct deposit. " +
            "Year-end tax documents are issued by the end of January."),
        ("hr-security", "VPN Access",
            "Connect to the corporate VPN before reaching any internal service. " +
            "Rotate your access key immediately if the tunnel drops."),
        ("hr-records", "Records Retention",
            "Employment records are kept for the duration of employment plus three years. " +
            "Expired records are destroyed through the certified shredding vendor."),
        ("hr-holidays", "Public Holidays",
            "The company observes eleven paid public holidays each calendar year. " +
            "Employees who work on a public holiday are paid double their regular rate."),
        ("hr-probation", "Probationary Period",
            "New employees serve a probationary period of ninety days. " +
            "Benefits enrollment opens on the first day of employment."),
        ("hr-notice", "Resignation Notice",
            "Employees who resign must give at least two weeks of written notice. " +
            "Managers and directors must give four weeks of notice."),
        ("hr-overtime", "Overtime Policy",
            "Overtime applies to hours worked beyond forty in a single week. " +
            "Overtime must be approved in advance by a manager."),
        ("hr-bereavement", "Bereavement Leave",
            "Bereavement leave provides five paid days for the death of an immediate family member. " +
            "Up to two additional unpaid days may be taken for travel."),
        ("hr-jury", "Jury Duty",
            "Employees summoned for jury duty receive full pay for up to ten working days. " +
            "Give your manager a copy of the court summons."),
        ("hr-retirement", "Retirement Plan",
            "The company matches retirement plan contributions up to four percent of base salary. " +
            "Matching contributions vest fully after two years of service."),
    ];

    /// <summary>One chunk per document, with the metadata the eval runner gives it.</summary>
    public static IReadOnlyList<DocumentChunk> BuildChunks()
    {
        var chunks = new List<DocumentChunk>(Specs.Length);
        foreach (var (docId, title, text) in Specs)
        {
            var meta = new DocumentMetadata(
                Id: docId, Silo: "hr-policies", Department: "HR", Office: "Montreal",
                ConfidentialityLevel: "Internal", DocumentType: "Policy", FiscalYear: 2026,
                Author: "SmartDocs", LastModified: new DateOnly(2026, 1, 1), Title: title);
            chunks.Add(new DocumentChunk(
                ChunkId: $"{docId}#0", DocumentId: docId, ChunkIndex: 0, Text: text,
                StartCharOffset: 0, EndCharOffset: text.Length, Metadata: meta));
        }
        return chunks;
    }

    /// <summary>
    /// SHA-256 over every chunk's id, document id and text, in the eval runner's
    /// format, so it can be compared with the manifest's <c>corpusFingerprint</c>.
    /// </summary>
    public static string Fingerprint(IReadOnlyList<DocumentChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        var canonical = new StringBuilder();
        foreach (var chunk in chunks)
        {
            canonical.Append("chunk|").Append(chunk.ChunkId).Append('|').Append(chunk.DocumentId)
                .Append('|').Append(chunk.Text).Append('\n');
        }
        return Sha256(canonical.ToString());
    }

    internal static string Sha256(string text) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
