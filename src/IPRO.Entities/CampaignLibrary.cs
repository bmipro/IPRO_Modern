namespace IPRO.Entities;

// 764 + 784 (decision 76): the ready-made campaign series. An adviser takes one from the Campaigns screen and gets a
// COPY that is switched off and theirs to edit; nothing here is ever sent as it stands, and a later change here
// never reaches a copy already taken.
//
// THE OWNER APPROVES THESE TEXTS before a change to them goes to production (decision 76). The rules they are
// written to: plain words; no rates, no promises, no advice; nothing about the adviser that the adviser did not
// say (no "award-winning", no years, no team); each email invites a reply and nothing more. The placeholders are
// CampaignPlaceholders'. A step's DelayDays counts from the step before it (the first: from the day the client is
// added), which is how the campaign engine reads it.
// Html is the email for an adviser without the client portal. HtmlWithPortal, where there is one, is the same email
// for an adviser whose package has the portal: it names the portal as the safe way to send papers (the owner,
// 2026-12-23: tax and financial papers are never invited by ordinary email).
public sealed record CampaignLibraryStep(int DelayDays, string Subject, string Html, string? HtmlWithPortal = null)
{
    public string HtmlFor(bool clientPortal) => clientPortal && HtmlWithPortal != null ? HtmlWithPortal : Html;
}

public sealed record CampaignLibrarySeries(
    string Key,
    string Name,
    string Description,
    // null = offered to every profession; "Generic" = the professions that are none of the three named editions.
    string? BusinessType,
    // 784: the client's date this series can start from, and how many days before it. Null = it starts when the
    // adviser adds a client.
    ClientLifeEventType? StartsFrom,
    int DaysBefore,
    IReadOnlyList<CampaignLibraryStep> Steps)
{
    public int EmailCount => Steps.Count;

    // The day of the series each email goes on, counted from its start: 0, 3, 14.
    public IReadOnlyList<int> Days
    {
        get
        {
            var days = new List<int>();
            var day = 0;
            foreach (var step in Steps)
            {
                day += Math.Max(0, step.DelayDays);
                days.Add(day);
            }
            return days;
        }
    }
}

public static class CampaignLibrary
{
    public const string Generic = "Generic";

    private const string Sign = "<p>[Your name]<br>[Your business]</p>";

    private static string Body(params string[] paragraphs) =>
        string.Concat(paragraphs.Select(p => p.StartsWith("<ul>", StringComparison.Ordinal) ? p : "<p>" + p + "</p>")) + Sign;

    // An email that asks for papers. "{how}" and "{again}" are written twice: once for an adviser with the client
    // portal, once for one without. Neither version invites a paper by ordinary email.
    private const string NotByEmail =
        "Please do not send these as email attachments. Ordinary email is not a safe place for papers that carry your personal and financial details.";
    private const string HowWithPortal =
        NotByEmail + " The safe way is the document request I send you through your client portal: it lists what I need, and you upload each item there after signing in. If you have not received one, or do not have a portal sign-in yet, reply to this email and I will send it. You can also bring them to my office.";
    private const string HowWithoutPortal =
        NotByEmail + " The safe way is to bring them to my office or drop them off in person. If that is not possible, reply to this email and we will agree on a safe way to get them to me.";
    private const string AgainWithPortal =
        "As before, please use the document request in your client portal or bring them in, and do not attach them to an email.";
    private const string AgainWithoutPortal =
        "As before, please bring them in or drop them off, and do not attach them to an email.";

    // "{paper}" is for an email that does not ask for papers, but whose reader may want to send one (a lender's
    // renewal offer, a policy): the same rule, said once.
    private const string PaperLead =
        "One request: if you would like me to look at a statement, an offer or any other paper, please do not attach it to an email. Ordinary email is not a safe place for papers that carry your personal and financial details.";
    private const string PaperWithPortal =
        PaperLead + " Tell me, and I will send you a document request through your client portal, where you upload it after signing in. You can also bring it to my office.";
    private const string PaperWithoutPortal =
        PaperLead + " Bring it to my office, or reply to this email and we will agree on a safe way to get it to me.";

    private static CampaignLibraryStep Papers(int delayDays, string subject, params string[] paragraphs) =>
        new(delayDays, subject,
            Body(paragraphs.Select(p => p.Replace("{how}", HowWithoutPortal).Replace("{again}", AgainWithoutPortal).Replace("{paper}", PaperWithoutPortal)).ToArray()),
            Body(paragraphs.Select(p => p.Replace("{how}", HowWithPortal).Replace("{again}", AgainWithPortal).Replace("{paper}", PaperWithPortal)).ToArray()));

    private static string List(params string[] items) =>
        "<ul>" + string.Concat(items.Select(i => "<li>" + i + "</li>")) + "</ul>";

    public static readonly IReadOnlyList<CampaignLibrarySeries> All = new[]
    {
        // ---------------------------------------------------------------- every profession
        new CampaignLibrarySeries(
            "welcome-new-client", "Welcome, new client",
            "Three short emails over two weeks for someone who has just become a client.",
            null, null, 0, new[]
            {
                new CampaignLibraryStep(0, "Welcome, and thank you", Body(
                    "Hello [First name],",
                    "Thank you for choosing [Your business]. I am glad to have you as a client.",
                    "Over the next two weeks you will get two short notes from me: one on how to reach me and what to expect, and one to check that everything is going well.",
                    "If anything comes up before then, reply to this email and it comes straight to me.")),
                new CampaignLibraryStep(3, "How to reach me, and what to expect", Body(
                    "Hello [First name],",
                    "A quick note on how we will work together.",
                    "The simplest way to reach me is to reply to any email I send you. I read every reply myself.",
                    "When you send me a question, I will answer as soon as I can. If it needs some looking into, I will tell you so and say when you can expect to hear back.",
                    "If your details change (a new address, phone number or email), let me know and I will update my records.")),
                new CampaignLibraryStep(11, "Is there anything I can help with?", Body(
                    "Hello [First name],",
                    "It has been about two weeks since we started working together, and I wanted to check in.",
                    "If anything is unclear, or there is something you expected to hear from me and have not, reply to this email and tell me."))
            }),

        new CampaignLibrarySeries(
            "have-not-spoken", "We have not spoken in a while",
            "Two emails for a client you have not been in touch with for some time.",
            null, null, 0, new[]
            {
                new CampaignLibraryStep(0, "It has been a while", Body(
                    "Hello [First name],",
                    "It has been some time since we last spoke, and I wanted to say hello.",
                    "Things change: work, family, a move, new plans. If anything has changed for you since we last talked, I would be glad to hear about it and to see whether what we set up still fits.",
                    "A reply to this email is all it takes.")),
                new CampaignLibraryStep(14, "Still here when you need me", Body(
                    "Hello [First name],",
                    "I wrote to you a couple of weeks ago to check in. There is no need to reply if all is well.",
                    "If a question does come up, now or later, reply to this email and I will get back to you."))
            }),

        new CampaignLibrarySeries(
            "thank-you-review", "Thank you, and would you review us",
            "A thank-you after your work together, then one request for a few words about it.",
            null, null, 0, new[]
            {
                new CampaignLibraryStep(0, "Thank you", Body(
                    "Hello [First name],",
                    "Thank you for trusting [Your business] with your business. It was a pleasure to work with you.",
                    "If there is anything I could have done better, I would like to know. Reply to this email and tell me; it comes straight to me.")),
                new CampaignLibraryStep(7, "Would you share a few words?", Body(
                    "Hello [First name],",
                    "If you were happy with our work together, would you write a sentence or two about it? A short reply to this email is enough.",
                    "Many people choose who to work with by reading what others say, so it helps more than you might think. I will not share your words anywhere without asking you first.",
                    "And if you were not happy, I would rather hear that from you directly. Either way, thank you."))
            }),

        new CampaignLibrarySeries(
            "anniversary", "Anniversary of working together",
            "One email on the anniversary date you keep on a client's page.",
            null, ClientLifeEventType.Anniversary, 0, new[]
            {
                new CampaignLibraryStep(0, "Thank you for another year", Body(
                    "Hello [First name],",
                    "Today marks another year of working together, and I wanted to thank you.",
                    "If anything has changed for you over the past year, or there is something you would like to go over, reply to this email and we will find a time to talk."))
            }),

        // ---------------------------------------------------------------- insurance / financial
        new CampaignLibrarySeries(
            "policy-renewal", "Policy renewal coming up",
            "Three emails before a client's policy renewal date: sixty days, thirty days and one week ahead.",
            Professions.InsuranceFinancial, ClientLifeEventType.PolicyRenewal, 60, new[]
            {
                Papers(0, "Your policy renewal is coming up",
                    "Hello [First name],",
                    "Your policy renewal date is [Date].",
                    "A renewal is a good moment to make sure your coverage still matches your life. If anything has changed since we last spoke (your home, your family, your work, what you own), tell me and we will go over it together before the renewal.",
                    "Reply to this email and we will find a time to talk.",
                    "{paper}"),
                new CampaignLibraryStep(30, "About a month to your renewal", Body(
                    "Hello [First name],",
                    "Your policy renewal date is [Date], about a month from now.",
                    "If you would like to go over your coverage before then, reply to this email and tell me what times suit you. If nothing has changed and you have no questions, there is nothing you need to do.")),
                new CampaignLibraryStep(23, "Your renewal is a week away", Body(
                    "Hello [First name],",
                    "A short reminder that your policy renewal date is [Date].",
                    "If you have any questions before then, reply to this email and I will get back to you."))
            }),

        new CampaignLibrarySeries(
            "yearly-review", "Yearly review invitation",
            "An invitation to a yearly review, and one reminder.",
            Professions.InsuranceFinancial, null, 0, new[]
            {
                Papers(0, "Time for your yearly review",
                    "Hello [First name],",
                    "I like to sit down with each client once a year to go over where things stand and what has changed.",
                    "It usually takes less than an hour, in person, by phone or by video, whichever you prefer. Reply to this email with a few times that suit you and I will confirm one.",
                    "{paper}"),
                new CampaignLibraryStep(10, "Your yearly review", Body(
                    "Hello [First name],",
                    "I wrote to you recently about a yearly review. If now is not a good time, tell me when would be better and I will write again then.",
                    "If you would like to go ahead, reply with a few times that suit you."))
            }),

        // ---------------------------------------------------------------- accountants
        new CampaignLibrarySeries(
            "tax-season-documents", "Tax season: what to send us",
            "Four emails through tax season asking clients for their documents. Add your clients when the season starts.",
            Professions.Accountants, null, 0, new[]
            {
                Papers(0, "Tax season is here",
                    "Hello [First name],",
                    "It is time to start on your tax return. The sooner I have your documents, the sooner your return is done.",
                    "In a few days I will send you a list of what people most often need to gather. If you already have everything, there is no need to wait for it.",
                    "{how}"),
                Papers(4, "What to gather for your tax return",
                    "Hello [First name],",
                    "Here is what most people need to gather. Not every item will apply to you.",
                    List(
                        "Your income slips for the year (for example T4, T4A, T5 and T3 slips)",
                        "Receipts for anything you plan to claim: medical expenses, donations, child care, tuition",
                        "RRSP contribution receipts",
                        "Last year's notice of assessment",
                        "If you are self-employed or have a rental property: your income and expenses for the year"),
                    "Please also tell me about anything that changed this year: a move, a marriage or separation, a new child, a home bought or sold, a new job or business.",
                    "If you are not sure whether something matters, include it and I will tell you.",
                    "{how}"),
                Papers(14, "Have I received your tax documents?",
                    "Hello [First name],",
                    "A reminder to get your tax documents to me if you have not yet. If you have, thank you, and please ignore this note.",
                    "If you are waiting for a slip that has not arrived, get me what you have and tell me what is still to come.",
                    "{again}"),
                Papers(14, "Last call for tax documents",
                    "Hello [First name],",
                    "The filing deadline is getting close. To be sure your return is filed on time, please get whatever is still missing to me as soon as you can.",
                    "{again}",
                    "If something is holding you up, reply to this email and tell me; there is usually a way to deal with it.")
            }),

        new CampaignLibrarySeries(
            "year-end-incorporated", "Year-end for incorporated clients",
            "Three emails around a company's year-end date: a month before, at year-end and a month after.",
            Professions.Accountants, ClientLifeEventType.PolicyRenewal, 30, new[]
            {
                new CampaignLibraryStep(0, "Your year-end is a month away", Body(
                    "Hello [First name],",
                    "Your company's year-end is [Date].",
                    "This is a good time to get your records up to date: bank and credit card statements, sales and purchase invoices, payroll records, and loan statements. If there is anything you would like to discuss before the year closes, reply to this email and we will find a time.")),
                Papers(30, "Your year-end has arrived",
                    "Hello [First name],",
                    "Your company's year has now ended, and I can start on the year-end work as soon as I have your records.",
                    "Please get the statements and records for the full year to me when they are ready. If you are not sure what I need, reply to this email and I will send you a list.",
                    "{how}"),
                Papers(30, "Year-end records still needed",
                    "Hello [First name],",
                    "A reminder about your company's year-end records. If I already have everything, thank you, and please ignore this note.",
                    "{again}",
                    "If something is missing or hard to find, reply to this email and tell me, and we will work out what to do.")
            }),

        // ---------------------------------------------------------------- mortgages
        new CampaignLibrarySeries(
            "mortgage-renewal", "Mortgage renewal coming up",
            "Four emails before a client's mortgage renewal date: four, three, two and one month ahead.",
            Professions.Mortgage, ClientLifeEventType.PolicyRenewal, 120, new[]
            {
                Papers(0, "Your mortgage renewal is coming up",
                    "Hello [First name],",
                    "Your mortgage renewal date is [Date].",
                    "That may feel far away, but it is the right time to start looking at your choices. Before the renewal, your lender will normally send you an offer. You do not have to decide anything today; I only want you to know I am here to go through your options with you when the time comes.",
                    "If you would like to start that conversation now, reply to this email.",
                    "{paper}"),
                new CampaignLibraryStep(30, "Three months to your mortgage renewal", Body(
                    "Hello [First name],",
                    "Your mortgage renewal date is [Date], about three months from now.",
                    "It helps to think about what has changed since you took out your mortgage: your income, your family, how long you plan to stay in your home, whether you would like to pay it down faster or need more room in your budget. Tell me what matters to you and I will look at what is available.",
                    "Reply to this email and we will find a time to talk.")),
                Papers(30, "Two months to your mortgage renewal",
                    "Hello [First name],",
                    "Your mortgage renewal date is [Date], about two months away.",
                    "If your lender has sent you a renewal offer, I would be glad to look at it with you before you sign. If it has not arrived yet, we can still go over your options now.",
                    "Reply to this email with a few times that suit you.",
                    "{paper}"),
                new CampaignLibraryStep(30, "One month to your mortgage renewal", Body(
                    "Hello [First name],",
                    "A reminder that your mortgage renewal date is [Date].",
                    "If you have not yet decided what to do, there is still time, but not much. Reply to this email and I will make time for you this week."))
            }),

        // ---------------------------------------------------------------- other professions
        new CampaignLibrarySeries(
            "seasonal-check-up", "Seasonal check-up reminder",
            "Two emails before the date a client's regular service or check-up comes round again.",
            Generic, ClientLifeEventType.PolicyRenewal, 14, new[]
            {
                new CampaignLibraryStep(0, "It is nearly that time again", Body(
                    "Hello [First name],",
                    "Your next regular visit is [Date].",
                    "If you would like to book a time, or if anything has come up that you would like me to look at, reply to this email.")),
                new CampaignLibraryStep(10, "A reminder from [Your business]", Body(
                    "Hello [First name],",
                    "A short reminder that your next regular visit is [Date].",
                    "If you have already booked, thank you. If not, reply to this email and we will find a time that suits you."))
            })
    };

    public static CampaignLibrarySeries? Find(string? key) =>
        string.IsNullOrWhiteSpace(key) ? null : All.FirstOrDefault(s => string.Equals(s.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    // The series offered to an adviser: the ones for everyone, then the ones for their own profession. A business
    // type that is none of the three named editions gets the "Generic" ones.
    public static IReadOnlyList<CampaignLibrarySeries> For(string? businessType)
    {
        var edition = businessType is Professions.Accountants or Professions.InsuranceFinancial or Professions.Mortgage
            ? businessType
            : Generic;
        return All.Where(s => s.BusinessType == null || s.BusinessType == edition).ToList();
    }
}
