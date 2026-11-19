using System.Text;
using System.Text.Json;
using SmartDocs.Evaluation.Runs;

namespace RagInDotNet.Samples.ContextualRetrievalDemo;

/// <summary>One section of a ladder policy: a generic heading, its paragraphs, and the case that asks about it.</summary>
/// <param name="Heading">The section heading. The four graded headings repeat in every document.</param>
/// <param name="Paragraphs">The section body, one entry per paragraph.</param>
/// <param name="CaseId">The id of the gold case whose answer is in this section.</param>
/// <param name="Question">The question, phrased as an employee would ask it.</param>
/// <param name="Answer">The reference answer, taken from <paramref name="Paragraphs"/>.</param>
internal sealed record LadderSectionTemplate(
    string Heading, IReadOnlyList<string> Paragraphs, string CaseId, string Question, string Answer);

/// <summary>One synthetic Contoso policy of the ladder corpus.</summary>
/// <param name="Id">Document id, also the file name (<c>{Id}.md</c>).</param>
/// <param name="Area">HR, IT, Finance or Facilities.</param>
/// <param name="Title">The document title (the <c># </c> line).</param>
/// <param name="Scope">One sentence for the Purpose section, naming what the policy covers.</param>
/// <param name="Sections">The graded sections, in the order <see cref="LadderCorpusTemplate.GradedHeadings"/>.</param>
internal sealed record LadderDocumentTemplate(
    string Id, string Area, string Title, string Scope, IReadOnlyList<LadderSectionTemplate> Sections);

/// <summary>
/// The authoring table of the contextual-retrieval ladder: 12 synthetic Contoso
/// policies (HR, IT, Finance, Facilities) × 4 graded sections whose headings
/// repeat in every document, plus one question per section (48 cases).
/// </summary>
/// <remarks>
/// <para>
/// The section bodies deliberately say "the programme", "a request" or "the
/// allowance" instead of naming the policy's topic, as real policy sections do:
/// only the document title says what an "Eligibility" section is about. That is
/// the failure contextual retrieval addresses.
/// </para>
/// <para>
/// <c>data/ladder/corpus/*.md</c> and <c>data/eval-sets/contextual-ladder.jsonl</c>
/// are rendered from this table (<c>--write-data</c>) and checked in; a unit test
/// keeps them identical to it. The runtime reads the files, never this table.
/// </para>
/// </remarks>
internal static class LadderCorpusTemplate
{
    /// <summary>The name of the gold set (and of its manifest).</summary>
    public const string GoldSetName = "contextual-ladder";

    /// <summary>The heading of the ungraded first section of every document.</summary>
    public const string PurposeHeading = "Purpose";

    /// <summary>The headings repeated, in this order, in every document.</summary>
    public static readonly IReadOnlyList<string> GradedHeadings = ["Eligibility", "Exceptions", "Approval", "Limits"];

    /// <summary>The line that heads every corpus document's Purpose section.</summary>
    public const string SyntheticNotice =
        "Synthetic Contoso policy text, written for the SmartDocs contextual-retrieval ladder. It is not a real policy.";

    /// <summary>The twelve documents.</summary>
    public static IReadOnlyList<LadderDocumentTemplate> Documents { get; } =
    [
        Doc("hr-business-travel", "HR", "Contoso Business Travel Policy",
            "It sets the rules for trips that employees take on company business.",
            S("Eligibility",
                ["Permanent employees qualify from their first day, with no waiting period. Contractors qualify when their statement of work runs for six months or more.",
                 "Interns qualify only when their manager takes part in the same trip."],
                "travel-eligibility", "Can interns claim business travel expenses?",
                "Only when their manager takes part in the same trip."),
            S("Exceptions",
                ["A trip to a sanctioned country is never covered, even with a signed request.",
                 "A personal extension before or after the business days is allowed when the employee pays the extra nights and any fare difference."],
                "travel-exceptions", "Can I add personal vacation days to a business trip?",
                "Yes, if you pay the extra nights and any fare difference."),
            S("Approval",
                ["The line manager approves each request at least 14 days before departure. A request made inside 14 days also needs the department head.",
                 "Approvals are recorded in the booking tool; an email is not enough."],
                "travel-approval", "Who must approve a business trip booked less than two weeks ahead?",
                "The line manager and the department head."),
            S("Limits",
                ["Hotel nights are capped at 180 euros in Tier 1 cities and 120 euros elsewhere. Economy class is the default for flights under six hours.",
                 "An amount above a cap is not refunded unless it was approved in advance."],
                "travel-limits", "What is the nightly hotel cap for business travel in a Tier 1 city?",
                "180 euros per night.")),

        Doc("hr-parental-leave", "HR", "Contoso Parental Leave Policy",
            "It covers time off for employees who welcome a child by birth, adoption or foster placement.",
            S("Eligibility",
                ["Employees with at least three months of continuous service qualify. Both parents qualify when both work at Contoso.",
                 "Part-time staff qualify on a pro-rata basis."],
                "parental-eligibility", "How long must I have worked at Contoso to qualify for parental leave?",
                "At least three months of continuous service."),
            S("Exceptions",
                ["The service requirement is waived for an adoption arranged at short notice.",
                 "The entitlement cannot be transferred to a colleague who is not a parent of the child."],
                "parental-exceptions", "Is the service requirement for parental leave waived for an adoption?",
                "Yes, for an adoption arranged at short notice."),
            S("Approval",
                ["The employee gives notice at least eight weeks before the planned start. HR confirms the dates in writing within five working days.",
                 "The manager is informed but does not approve or refuse."],
                "parental-approval", "How much notice must I give before parental leave starts?",
                "At least eight weeks before the planned start."),
            S("Limits",
                ["The entitlement is up to 20 weeks at full pay, taken in no more than three blocks.",
                 "It must be used within 18 months of the child's arrival."],
                "parental-limits", "How many weeks of paid parental leave can I take?",
                "Up to 20 weeks at full pay.")),

        Doc("hr-tuition-assistance", "HR", "Contoso Tuition Assistance Policy",
            "It explains how Contoso helps pay for courses and degrees related to an employee's role.",
            S("Eligibility",
                ["Employees with one year of service and a performance rating of meets expectations or higher qualify.",
                 "The course must relate to the current role or to a documented career plan."],
                "tuition-eligibility", "Who is eligible for tuition assistance?",
                "Employees with one year of service and a rating of meets expectations or higher."),
            S("Exceptions",
                ["Hobby courses are excluded.",
                 "A course already funded by a grant or a scholarship is covered only for the remaining balance."],
                "tuition-exceptions", "Does tuition assistance cover a course that a scholarship partly pays for?",
                "Only the remaining balance is covered."),
            S("Approval",
                ["The manager and the learning team both approve before enrolment.",
                 "A retroactive request, made after enrolment, is refused."],
                "tuition-approval", "Can tuition assistance be approved after I have already enrolled?",
                "No, a retroactive request is refused."),
            S("Limits",
                ["Contoso refunds up to 5,000 euros per calendar year.",
                 "An employee who leaves within 12 months of a refund repays it in full."],
                "tuition-limits", "What is the yearly cap on tuition assistance?",
                "5,000 euros per calendar year.")),

        Doc("it-laptop-refresh", "IT", "Contoso Laptop Refresh Policy",
            "It sets when a company laptop is replaced and what replaces it.",
            S("Eligibility",
                ["A device qualifies once it is four years old, or three years old for engineering roles.",
                 "A device under an open repair ticket keeps its place in the queue."],
                "laptop-eligibility", "After how many years does my laptop qualify for a refresh?",
                "Four years, or three years for engineering roles."),
            S("Exceptions",
                ["A device damaged by liquid is replaced at once, outside the normal cycle, after a damage report.",
                 "A lost device follows the security incident process first."],
                "laptop-exceptions", "What happens if I spill coffee on my laptop?",
                "It is replaced at once after a damage report."),
            S("Approval",
                ["The service desk approves standard models. A non-standard model needs the IT asset manager.",
                 "The approval is attached to the asset record."],
                "laptop-approval", "Who approves a non-standard laptop model?",
                "The IT asset manager."),
            S("Limits",
                ["One device per employee; a second device is allowed only for on-call staff.",
                 "Accessories are limited to one dock and one headset per refresh."],
                "laptop-limits", "Can I get a second laptop?",
                "Only if you are on-call staff.")),

        Doc("it-remote-access", "IT", "Contoso Remote Access Policy",
            "It governs how employees reach internal systems over the VPN from outside the office.",
            S("Eligibility",
                ["Every employee with a managed device qualifies.",
                 "A personal device never qualifies."],
                "remote-access-eligibility", "Can I use the VPN from my personal computer?",
                "No, a personal device never qualifies."),
            S("Exceptions",
                ["Contractors may connect from a vendor-managed device when their contract names it.",
                 "A connection from a high-risk country is blocked, even from a managed device."],
                "remote-access-exceptions", "Can contractors connect to the VPN from their own company's devices?",
                "Yes, from a vendor-managed device named in their contract."),
            S("Approval",
                ["Standard access is granted when the device enrols. Privileged access needs the system owner and a security review.",
                 "Privileged grants are reviewed every quarter."],
                "remote-access-approval", "Who approves privileged remote access?",
                "The system owner, after a security review."),
            S("Limits",
                ["A session ends after 12 hours, and an idle session ends after 30 minutes.",
                 "An account may hold at most three concurrent sessions."],
                "remote-access-limits", "How long can a VPN session stay open?",
                "12 hours, or 30 minutes when idle.")),

        Doc("it-software-purchase", "IT", "Contoso Software Purchase Policy",
            "It covers buying licences and subscriptions for applications that are not in the company catalogue.",
            S("Eligibility",
                ["Any employee may ask for a title from the approved catalogue.",
                 "A team may ask for a new title when no catalogue item does the job."],
                "software-eligibility", "Who can request software that is not in the catalogue?",
                "A team, when no catalogue item does the job."),
            S("Exceptions",
                ["A free tool still needs a review, because its licence terms may forbid commercial use.",
                 "Browser extensions follow the same rule."],
                "software-exceptions", "Do free software tools need a review before I install them?",
                "Yes, because the licence may forbid commercial use."),
            S("Approval",
                ["Security and procurement review a new title within ten working days. The budget holder signs the order.",
                 "A rejected title can be resubmitted with a different vendor."],
                "software-approval", "How long does the review of a new software purchase take?",
                "Up to ten working days."),
            S("Limits",
                ["A purchase above 10,000 euros a year goes to a competitive tender.",
                 "A subscription renews for one year at most without a fresh review."],
                "software-limits", "When does a software purchase need a competitive tender?",
                "When it costs more than 10,000 euros a year.")),

        Doc("fin-corporate-card", "Finance", "Contoso Corporate Card Policy",
            "It explains who holds a company credit card and how it may be used.",
            S("Eligibility",
                ["Employees who spend more than 2,000 euros a quarter on business costs may hold one.",
                 "New hires wait until the end of their probation period."],
                "card-eligibility", "Who can get a corporate card?",
                "Employees who spend more than 2,000 euros a quarter on business costs."),
            S("Exceptions",
                ["Cash withdrawals are blocked.",
                 "A personal purchase is a breach, even when it is repaid the same day."],
                "card-exceptions", "Can I withdraw cash with my corporate card?",
                "No, cash withdrawals are blocked."),
            S("Approval",
                ["The holder's manager approves each statement within 30 days of the cycle end.",
                 "An unapproved statement suspends the account."],
                "card-approval", "Who approves corporate card statements?",
                "The holder's manager."),
            S("Limits",
                ["The monthly ceiling is 5,000 euros, and a single transaction is capped at 1,500 euros.",
                 "A temporary raise needs the finance controller."],
                "card-limits", "What is the monthly ceiling on a corporate card?",
                "5,000 euros.")),

        Doc("fin-vendor-payment", "Finance", "Contoso Vendor Payment Policy",
            "It sets how suppliers are paid for goods and services.",
            S("Eligibility",
                ["Only a party in the master file with verified bank details can be paid.",
                 "Bank details are verified by a call-back to a known number."],
                "vendor-eligibility", "Which vendors can Contoso pay?",
                "Only those in the master file with verified bank details."),
            S("Exceptions",
                ["An urgent payment outside the weekly run is allowed for payroll providers and tax authorities.",
                 "Any other urgent payment waits for the next run."],
                "vendor-exceptions", "When can a vendor be paid outside the weekly payment run?",
                "Only payroll providers and tax authorities."),
            S("Approval",
                ["An invoice up to 25,000 euros needs one approver. Above that it needs two, one of them from finance.",
                 "An approver cannot approve an invoice they raised."],
                "vendor-approval", "How many approvers does a large vendor invoice need?",
                "Two, one of them from finance."),
            S("Limits",
                ["Standard terms are 45 days from the invoice date.",
                 "An early-payment discount is taken when it exceeds 1 percent."],
                "vendor-limits", "What are the standard payment terms for vendor invoices?",
                "45 days from the invoice date.")),

        Doc("fin-petty-cash", "Finance", "Contoso Petty Cash Policy",
            "It covers the small cash float that each office keeps for minor purchases.",
            S("Eligibility",
                ["Office managers and their named deputies hold the float.",
                 "Other staff are refunded from it against a receipt."],
                "petty-cash-eligibility", "Who can hold the petty cash float?",
                "Office managers and their named deputies."),
            S("Exceptions",
                ["A gift to a public official is never paid from the float.",
                 "Tips and alcohol are excluded."],
                "petty-cash-exceptions", "Can petty cash pay for alcohol?",
                "No, alcohol is excluded."),
            S("Approval",
                ["The office manager signs each voucher. The regional controller reviews the log every month.",
                 "A missing voucher is reported as a loss."],
                "petty-cash-approval", "Who reviews the petty cash log?",
                "The regional controller, every month."),
            S("Limits",
                ["The float holds at most 500 euros, and a single payment may not exceed 75 euros.",
                 "The float is counted every Friday."],
                "petty-cash-limits", "What is the largest single payment allowed from petty cash?",
                "75 euros.")),

        Doc("fac-parking", "Facilities", "Contoso Parking Policy",
            "It allocates the spaces in the company car park.",
            S("Eligibility",
                ["Staff who live more than 15 kilometres away, or who work shifts, may apply for a permit.",
                 "A permit is personal and cannot be lent."],
                "parking-eligibility", "Who can apply for a parking permit?",
                "Staff who live more than 15 kilometres away or who work shifts."),
            S("Exceptions",
                ["Accessible spaces are reserved for blue-badge holders at all times.",
                 "Visitors use the marked bays near reception."],
                "parking-exceptions", "Where do visitors park at Contoso?",
                "In the marked bays near reception."),
            S("Approval",
                ["Facilities allocate permits every quarter, by lottery when demand exceeds supply.",
                 "Shift workers are allocated before the lottery."],
                "parking-approval", "How are parking permits allocated when there are not enough spaces?",
                "By a quarterly lottery, after shift workers."),
            S("Limits",
                ["One permit per employee, valid for one vehicle.",
                 "Overnight stays are not allowed."],
                "parking-limits", "Can I leave my car in the company car park overnight?",
                "No, overnight stays are not allowed.")),

        Doc("fac-meeting-rooms", "Facilities", "Contoso Meeting Room Booking Policy",
            "It sets the rules for reserving meeting rooms in Contoso buildings.",
            S("Eligibility",
                ["Any employee may reserve a room for up to 12 people.",
                 "Larger rooms are reserved by team assistants only."],
                "rooms-eligibility", "Who can book the large meeting rooms?",
                "Team assistants only."),
            S("Exceptions",
                ["A room held for interviews cannot be taken over, even when it looks empty.",
                 "Executive rooms are released only by the executive office."],
                "rooms-exceptions", "Can I take over a meeting room that is booked for an interview?",
                "No, even when it looks empty."),
            S("Approval",
                ["A booking for an external event needs facilities sign-off at least five working days ahead.",
                 "Catering is ordered through the same request."],
                "rooms-approval", "Who signs off a meeting room booking for an external event?",
                "Facilities, at least five working days ahead."),
            S("Limits",
                ["A booking lasts four hours at most, and a repeating booking expires after three months.",
                 "A room not checked into within 15 minutes is released."],
                "rooms-limits", "How long can a single meeting room booking last?",
                "Four hours at most.")),

        Doc("fac-after-hours-access", "Facilities", "Contoso After-Hours Building Access Policy",
            "It covers entering company buildings at night, at weekends and on public holidays.",
            S("Eligibility",
                ["Employees whose badge carries the extended-hours flag may enter.",
                 "Guests must be escorted by a badge holder at all times."],
                "after-hours-eligibility", "Who can enter the Contoso building at weekends?",
                "Employees whose badge carries the extended-hours flag."),
            S("Exceptions",
                ["Lone working in a lab is never allowed outside staffed hours.",
                 "Server rooms follow their own access list."],
                "after-hours-exceptions", "Can I work alone in a lab at night?",
                "No, lone working in a lab is never allowed outside staffed hours."),
            S("Approval",
                ["The site security lead grants the flag for up to six months at a time.",
                 "A renewal needs the manager's confirmation."],
                "after-hours-approval", "Who grants after-hours building access?",
                "The site security lead."),
            S("Limits",
                ["A visit ends by 23:00; only fire wardens may stay later.",
                 "Each visit is logged at the entrance."],
                "after-hours-limits", "How late can I stay in the building after hours?",
                "Until 23:00, unless you are a fire warden.")),
    ];

    private static readonly JsonSerializerOptions LineOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The markdown of one corpus document, LF line endings, ending with one newline.</summary>
    public static string RenderMarkdown(LadderDocumentTemplate document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var md = new StringBuilder();
        md.Append("# ").Append(document.Title).Append('\n');
        md.Append("## ").Append(PurposeHeading).Append('\n');
        md.Append(SyntheticNotice).Append(' ').Append(document.Scope).Append('\n');
        foreach (var section in document.Sections)
        {
            md.Append("\n## ").Append(section.Heading).Append('\n');
            md.AppendJoin("\n\n", section.Paragraphs).Append('\n');
        }
        return md.ToString();
    }

    /// <summary>The gold set: one JSON line per graded section, in document then heading order.</summary>
    public static string RenderGoldSet()
    {
        var jsonl = new StringBuilder();
        foreach (var document in Documents)
        {
            foreach (var section in document.Sections)
            {
                var line = new LadderCaseLine(
                    section.CaseId,
                    section.Question,
                    [new PassageQrel(document.Id, section.Heading)],
                    section.Answer,
                    [document.Area.ToLowerInvariant(), section.Heading.ToLowerInvariant()]);
                jsonl.Append(JsonSerializer.Serialize(line, LineOptions)).Append('\n');
            }
        }
        return jsonl.ToString();
    }

    /// <summary>
    /// Write the corpus, the gold set and the manifest from this table. An
    /// existing manifest's creation date is kept.
    /// </summary>
    public static LadderManifest WriteAll(LadderPaths paths, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(paths);
        Directory.CreateDirectory(paths.CorpusDirectory);
        foreach (var stale in Directory.EnumerateFiles(paths.CorpusDirectory, "*.md"))
        {
            File.Delete(stale);
        }
        foreach (var document in Documents)
        {
            File.WriteAllText(Path.Combine(paths.CorpusDirectory, document.Id + ".md"), RenderMarkdown(document), Utf8);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(paths.GoldSetPath))!);
        File.WriteAllText(paths.GoldSetPath, RenderGoldSet(), Utf8);
        return LadderDataSet.WriteManifest(paths, today);
    }

    internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);

    private static LadderDocumentTemplate Doc(string id, string area, string title, string scope, params LadderSectionTemplate[] sections) =>
        new(id, area, title, scope, sections);

    private static LadderSectionTemplate S(string heading, string[] paragraphs, string caseId, string question, string answer) =>
        new(heading, paragraphs, caseId, question, answer);
}
