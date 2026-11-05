using System.Security.Cryptography;
using System.Text;
using SmartDocs.Core.Documents;
using SmartDocs.Evaluation;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>One labeled eval case: a stable id, a query, the documents that answer it, and a reference answer.</summary>
/// <param name="Id">Stable case id. Baselines are matched by this id, never by list position.</param>
/// <param name="Gold">The query and the ids of the documents that answer it.</param>
/// <param name="ReferenceAnswer">A hand-written answer, used only by the reference-support harness check.</param>
internal sealed record EvalCase(string Id, GoldenItem Gold, string ReferenceAnswer);

/// <summary>
/// A small, fixed SmartDocs HR corpus and gold set for the offline eval gate.
/// Twelve single-chunk documents; twelve gold queries, each with a stable case id,
/// the one document that answers it, and a reference answer. Deterministic and
/// self-contained — no dataset files, no model. <see cref="Fingerprint"/> hashes
/// the whole set so a baseline recorded on different data is rejected.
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

    public static IReadOnlyList<EvalCase> BuildCases()
    {
        (string Id, string Query, string DocId, string Reference)[] cases =
        [
            ("remote-days-per-week", "How many days a week can I work from home?", "hr-remote",
                "You can work remotely up to three days a week with manager approval."),
            ("vacation-days-per-year", "How many paid vacation days do I get each year?", "hr-vacation",
                "Employees get twenty paid vacation days per fiscal year."),
            ("sick-note-threshold", "When do I need a doctor's note for being out sick?", "hr-sick",
                "A medical certificate is required after ten consecutive sick days."),
            ("parental-leave-length", "How much parental leave do new parents get?", "hr-parental",
                "New parents get sixteen weeks of fully paid parental leave."),
            ("home-office-stipend", "What is the budget for a desk and chair at home?", "hr-stipend",
                "The home office stipend is fifteen hundred dollars per year."),
            ("certification-exam-budget", "Can the company pay for a certification exam?", "hr-training",
                "The professional development budget of two thousand dollars covers certification exams."),
            ("referral-bonus", "What is the bonus for referring someone we hire?", "hr-referral",
                "The referral bonus is three thousand dollars per successful hire."),
            ("report-harassment", "Where do I report harassment anonymously?", "hr-conduct",
                "Harassment can be reported anonymously through the ethics hotline."),
            ("travel-meal-limit", "What is the daily meal limit when I travel for work?", "hr-expenses",
                "The daily meal allowance is capped at seventy-five dollars while traveling."),
            ("payroll-date", "When are salaries paid each month?", "hr-payroll",
                "Salaries are paid on the last business day of each month."),
            ("internal-service-access", "How do I connect to internal services securely?", "hr-security",
                "Connect to the corporate VPN before reaching any internal service."),
            ("records-retention", "How long are employment records kept?", "hr-records",
                "Employment records are kept for the duration of employment plus three years."),
        ];

        return cases
            .Select(c => new EvalCase(
                c.Id,
                new GoldenItem(
                    Query: c.Query,
                    ExpectedDocumentIds: new HashSet<string>(StringComparer.Ordinal) { c.DocId },
                    ReferenceAnswer: c.Reference),
                c.Reference))
            .ToList();
    }

    /// <summary>
    /// A SHA-256 over everything that determines a run's numbers: every chunk
    /// (id, document id, text), every case (id, query, gold ids, reference
    /// answer) and <see cref="K"/>. A baseline whose fingerprint differs was
    /// recorded on different data and cannot be compared case by case.
    /// </summary>
    public static string Fingerprint(IReadOnlyList<DocumentChunk> chunks, IReadOnlyList<EvalCase> cases)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(cases);
        var canonical = new StringBuilder();
        canonical.Append("k|").Append(K).Append('\n');
        foreach (var chunk in chunks)
        {
            canonical.Append("chunk|").Append(chunk.ChunkId).Append('|').Append(chunk.DocumentId)
                .Append('|').Append(chunk.Text).Append('\n');
        }
        foreach (var c in cases)
        {
            canonical.Append("case|").Append(c.Id).Append('|').Append(c.Gold.Query).Append('|')
                .AppendJoin(',', c.Gold.ExpectedDocumentIds.Order(StringComparer.Ordinal))
                .Append('|').Append(c.ReferenceAnswer).Append('\n');
        }
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString()));
        return "sha256:" + Convert.ToHexStringLower(hash);
    }
}
