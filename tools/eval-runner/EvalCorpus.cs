using System.Security.Cryptography;
using System.Text;
using SmartDocs.Core.Documents;
using SmartDocs.Evaluation;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>One labeled eval case: a stable id, a query, the documents that answer it, and a reference answer.</summary>
/// <param name="Id">Stable case id. Baselines are matched by this id, never by list position.</param>
/// <param name="Gold">The query and the ids of the documents that answer it (none for an unanswerable case).</param>
/// <param name="ReferenceAnswer">
/// A hand-written answer: graded against the retrieved passages by the reference-support
/// harness check, and compared with the generated answer by the correctness check.
/// </param>
/// <param name="Tags">Free-form labels from the eval-set file (topic, <c>numeric</c>, <c>unanswerable</c>, ...).</param>
internal sealed record EvalCase(string Id, GoldenItem Gold, string ReferenceAnswer, IReadOnlyList<string> Tags)
{
    /// <summary>The tag that marks a case the corpus cannot answer.</summary>
    public const string UnanswerableTag = "unanswerable";

    /// <summary>
    /// <see langword="true"/> for a case no corpus document answers: the right
    /// behavior is to abstain, and an answer counts as incorrect.
    /// </summary>
    public bool ExpectAbstain => Gold.ExpectedDocumentIds.Count == 0;
}

/// <summary>
/// The small, fixed SmartDocs HR corpus for the offline eval gate: nineteen
/// single-chunk policy documents, deterministic and self-contained. The gold
/// set is data, not code: <c>data/eval-sets/smartdocs-hr.jsonl</c> and its
/// manifest (see <see cref="EvalSetLoader"/>). <see cref="CorpusFingerprint"/>
/// hashes the corpus alone (the manifest records it); <see cref="Fingerprint"/>
/// hashes corpus, cases and K together (the baseline records it), so a baseline
/// recorded on different data is rejected.
/// </summary>
internal static class EvalCorpus
{
    public const int K = 5;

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
    /// A SHA-256 over the corpus alone: every chunk's id, document id and text.
    /// The eval-set manifest records it, so a gold set written for another
    /// corpus is refused before any case runs.
    /// </summary>
    public static string CorpusFingerprint(IReadOnlyList<DocumentChunk> chunks)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        var canonical = new StringBuilder();
        AppendChunks(canonical, chunks);
        return Sha256(canonical.ToString());
    }

    /// <summary>
    /// A SHA-256 over everything that determines a run's numbers: every chunk
    /// (id, document id, text), every case (id, query, gold ids, reference
    /// answer) and <see cref="K"/>. Tags are labels only and are not hashed.
    /// A baseline whose fingerprint differs was recorded on different data and
    /// cannot be compared case by case.
    /// </summary>
    public static string Fingerprint(IReadOnlyList<DocumentChunk> chunks, IReadOnlyList<EvalCase> cases)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(cases);
        var canonical = new StringBuilder();
        canonical.Append("k|").Append(K).Append('\n');
        AppendChunks(canonical, chunks);
        foreach (var c in cases)
        {
            canonical.Append("case|").Append(c.Id).Append('|').Append(c.Gold.Query).Append('|')
                .AppendJoin(',', c.Gold.ExpectedDocumentIds.Order(StringComparer.Ordinal))
                .Append('|').Append(c.ReferenceAnswer).Append('\n');
        }
        return Sha256(canonical.ToString());
    }

    internal static string Sha256(string text) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static void AppendChunks(StringBuilder canonical, IReadOnlyList<DocumentChunk> chunks)
    {
        foreach (var chunk in chunks)
        {
            canonical.Append("chunk|").Append(chunk.ChunkId).Append('|').Append(chunk.DocumentId)
                .Append('|').Append(chunk.Text).Append('\n');
        }
    }
}
