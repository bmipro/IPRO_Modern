using System.Linq;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.DataAccess;

// A small starter library of ready-to-use forms -- a couple universal, a couple per vertical --
// so an agent can attach a Custom Form to a page without building one from scratch first. Adopting
// a template (Forms/AdoptTemplate in IPRO.Web) copies it into a real, independent WebsiteForm the
// agent owns and can freely edit; nothing here is ever referenced live by an agent's copy.
public static class WebsiteStarterFormSeeder
{
    public static async Task SeedAsync(IPRODbContext db, Microsoft.Extensions.Logging.ILogger? logger = null) =>
        await SeedGuard.RunAsync(db, "WebsiteStarterForms", logger, async () =>
        {
            // Per-template, not "table has any rows" -- see WebsiteStarterArticleSeeder for why a
            // blanket AnyAsync() guard would silently block any future template additions once this
            // table is non-empty.
            // 683 (audit 2026-11-26, A03-06): the meeting forms already in the library get their key, once. They
            // were found by the title "Request a Meeting"; from now on they are found by the key, so the title can
            // be changed. Recorded (SeedLedger) so that a form given that title later is not taken for one.
            var fixUpsDone = await SeedLedger.RecordedAsync(db, SeedLedger.FixUps);
            if (!fixUpsDone.Contains(MeetingKeyFixUp))
            {
                await db.WebsiteStarterForms
                    .Where(f => f.Title == MeetingFormTitle && f.SystemKey == "")
                    .ExecuteUpdateAsync(u => u.SetProperty(f => f.SystemKey, WebsiteStarterForm.MeetingKey));
                SeedLedger.Record(db, SeedLedger.FixUps, new[] { MeetingKeyFixUp });
                await db.SaveChangesAsync();
            }

            var existingKeys = (await db.WebsiteStarterForms
                    .Select(f => new { f.BusinessType, f.Title })
                    .ToListAsync())
                .Select(f => (f.BusinessType, f.Title))
                .ToHashSet();

            var desired = new[]
            {
                Template("All", "General Inquiry",
                    "A simple catch-all for visitors who aren't sure what to ask for yet.", 0,
                    Field(WebsiteFormFieldTypes.Textarea, "How can we help you?", required: true),
                    Field(WebsiteFormFieldTypes.Dropdown, "Preferred contact method", required: true, options: new[] { "Email", "Phone", "Either" }),
                    Field(WebsiteFormFieldTypes.Text, "Best time to reach you")),

                Template("All", "Refer a Friend",
                    "Makes it easy for a happy client to send someone your way.", 1,
                    Field(WebsiteFormFieldTypes.Section, "Friend's Information"),
                    Field(WebsiteFormFieldTypes.Text, "Friend's Name", required: true),
                    Field(WebsiteFormFieldTypes.Text, "Friend's Email or Phone", required: true),
                    Field(WebsiteFormFieldTypes.Text, "Your Relationship to Them"),
                    Field(WebsiteFormFieldTypes.Textarea, "Anything else we should know?")),

                Template("Insurance / Financial", "Insurance Quote Request",
                    "Gathers the basics needed before a coverage conversation.", 0,
                    Field(WebsiteFormFieldTypes.Dropdown, "Type of Coverage You're Interested In", required: true, options: new[] { "Life", "Health", "Auto", "Home", "Disability", "Other" }),
                    Field(WebsiteFormFieldTypes.Dropdown, "Do you currently have coverage?", required: true, options: new[] { "Yes", "No", "Not Sure" }),
                    Field(WebsiteFormFieldTypes.Text, "Number of Dependents"),
                    Field(WebsiteFormFieldTypes.Textarea, "Anything specific you'd like us to know?")),

                Template("Insurance / Financial", "Financial Planning Discovery",
                    "A first-pass look at a prospective client's goals before a planning meeting.", 1,
                    Field(WebsiteFormFieldTypes.Dropdown, "Primary Goal", required: true, options: new[] { "Retirement Planning", "Investment Growth", "Debt Reduction", "Estate Planning", "Other" }),
                    Field(WebsiteFormFieldTypes.Text, "Target Timeline"),
                    Field(WebsiteFormFieldTypes.Dropdown, "Do you currently work with a financial advisor?", required: true, options: new[] { "Yes", "No" }),
                    Field(WebsiteFormFieldTypes.Textarea, "Tell us about your current financial situation")),

                Template("Mortgage", "Mortgage Pre-Approval Request",
                    "For a visitor who's ready to start the pre-approval conversation.", 0,
                    Field(WebsiteFormFieldTypes.Dropdown, "I am looking to", required: true, options: new[] { "Buy a Home", "Refinance", "Renew", "Access Home Equity" }),
                    Field(WebsiteFormFieldTypes.Text, "Estimated Purchase Price or Property Value"),
                    Field(WebsiteFormFieldTypes.Text, "Estimated Down Payment"),
                    Field(WebsiteFormFieldTypes.Dropdown, "Are you a first-time home buyer?", required: true, options: new[] { "Yes", "No" }),
                    Field(WebsiteFormFieldTypes.Textarea, "Anything else we should know?")),

                Template("Mortgage", "Renewal / Refinance Inquiry",
                    "For an existing homeowner exploring their options.", 1,
                    Field(WebsiteFormFieldTypes.Text, "Current Mortgage Balance (approximate)"),
                    Field(WebsiteFormFieldTypes.Text, "Current Lender"),
                    Field(WebsiteFormFieldTypes.Text, "Renewal or Maturity Date (if known)"),
                    Field(WebsiteFormFieldTypes.Dropdown, "What are you hoping to achieve?", required: true, options: new[] { "Lower My Rate", "Access Equity", "Consolidate Debt", "Just Exploring Options" }),
                    Field(WebsiteFormFieldTypes.Textarea, "Additional details")),

                Template("Accountants", "New Client Intake",
                    "A first look at a prospective client's business and needs.", 0,
                    Field(WebsiteFormFieldTypes.Section, "Business Information"),
                    Field(WebsiteFormFieldTypes.Text, "Business Name (if applicable)"),
                    Field(WebsiteFormFieldTypes.Dropdown, "Business Structure", required: true, options: new[] { "Sole Proprietor", "Partnership", "Corporation", "Not Applicable", "Not Sure" }),
                    Field(WebsiteFormFieldTypes.Section, "Services Needed"),
                    Field(WebsiteFormFieldTypes.CheckboxGroup, "Which services are you interested in?", required: true, options: new[] { "Bookkeeping", "Payroll", "Tax Preparation", "Financial Statements", "Business Advisory", "Other" }),
                    Field(WebsiteFormFieldTypes.Text, "Current Bookkeeping Software (if any)"),
                    Field(WebsiteFormFieldTypes.Textarea, "Tell us more about your needs")),

                Template("Accountants", "Book a Tax Consultation",
                    "A quick way for a client to request a tax appointment.", 1,
                    Field(WebsiteFormFieldTypes.Dropdown, "Filing Type", required: true, options: new[] { "Personal", "Business", "Both" }),
                    Field(WebsiteFormFieldTypes.Dropdown, "Do you have your tax slips/documents ready?", required: true, options: new[] { "Yes", "No", "Not sure what I need" }),
                    Field(WebsiteFormFieldTypes.Text, "Preferred Appointment Timeframe"),
                    Field(WebsiteFormFieldTypes.Textarea, "Anything specific to flag before we meet?")),

                // "Request a Meeting" family, one per vertical -- adapted from the owner's reference
                // designs (2026-08-15). These are what provisioning wires onto every new agent's
                // /request-meeting page. 683 (A03-06): found by their key (WebsiteStarterForm.MeetingKey,
                // set by MeetingTemplate below), no longer by this title, so SuperAdmin may rename one.
                // Name/email/phone are NOT fields: the public renderer already builds
                // those in. The Insurance and Financial reference forms are deliberately merged --
                // Insurance / Financial is one vertical in this product.
                MeetingTemplate("All",
                    "Tell us what you would like to talk through, pick a time that suits you, and we will confirm your meeting within one business day.",
                    Field(WebsiteFormFieldTypes.Dropdown, "What would you like to discuss?", required: true,
                        options: new[] { "Getting started as a new client", "Reviewing my current situation", "A specific question", "Something else" })),

                MeetingTemplate("Insurance / Financial",
                    "Protect what matters and plan what is next. Tell us what you would like to cover and we will confirm your meeting within one business day.",
                    Field(WebsiteFormFieldTypes.Dropdown, "What would you like to discuss?", required: true,
                        options: new[] { "Life insurance (term or permanent)", "Income protection / disability", "Critical illness coverage", "Reviewing an existing policy", "Retirement planning", "Wealth & investment management", "Estate & generational planning", "Tax-efficient investing", "Something else" }),
                    Field(WebsiteFormFieldTypes.Dropdown, "Who is this for?", required: true,
                        options: new[] { "Myself", "My family", "My business or employees" })),

                MeetingTemplate("Mortgage",
                    "Take 60 seconds to request your mortgage consultation. We will confirm your meeting details within one business day.",
                    Field(WebsiteFormFieldTypes.Dropdown, "What are you looking to do?", required: true,
                        options: new[] { "Buy my first home", "Buy my next home / move", "Refinance or renew", "Invest in property" }),
                    Field(WebsiteFormFieldTypes.Dropdown, "Employment status", required: true,
                        options: new[] { "Full-time employee", "Self-employed / business owner", "Contract / temporary", "Retired" }),
                    Field(WebsiteFormFieldTypes.Text, "Estimated purchase price or property value", placeholder: "e.g. $450,000")),

                MeetingTemplate("Accountants",
                    "Tell us about your business or tax situation and we will confirm your meeting details within one business day.",
                    Field(WebsiteFormFieldTypes.Dropdown, "Business / entity type", required: true,
                        options: new[] { "Individual / employed", "Sole proprietor / freelancer", "Partnership", "Corporation" }),
                    Field(WebsiteFormFieldTypes.Dropdown, "Service needed", required: true,
                        options: new[] { "Annual tax preparation & filing", "Ongoing bookkeeping & payroll", "Corporate advisory / fractional CFO", "CRA / tax authority audit assistance" }),
                    Field(WebsiteFormFieldTypes.Dropdown, "Estimated annual business revenue (if applicable)",
                        options: new[] { "Pre-revenue / startup", "Under $100,000", "$100,000 - $500,000", "$500,000 - $2,000,000", "Over $2,000,000" })),

                // 495: the Generic edition -- any professional-service business. A quote request and a
                // new-client intake; the shared General Inquiry, Refer a Friend and meeting forms reach a
                // Generic adviser as well.
                Template(StarterBusinessTypes.Generic, "Request a Quote",
                    "Gathers what you need to price a piece of work before the first conversation.", 0,
                    Field(WebsiteFormFieldTypes.Dropdown, "What do you need help with?", required: true, options: new[] { "A new project", "Ongoing support", "A second opinion", "Not sure yet" }),
                    Field(WebsiteFormFieldTypes.Textarea, "Tell us about it", required: true),
                    Field(WebsiteFormFieldTypes.Dropdown, "When do you need it?", required: true, options: new[] { "As soon as possible", "Within a month", "In the next few months", "Just exploring" }),
                    Field(WebsiteFormFieldTypes.Text, "Budget range, if you have one"),
                    Field(WebsiteFormFieldTypes.Dropdown, "Preferred contact method", required: true, options: new[] { "Email", "Phone", "Either" })),

                Template(StarterBusinessTypes.Generic, "New Client Intake",
                    "The basics about a new client, collected before your first working session.", 1,
                    Field(WebsiteFormFieldTypes.Section, "About You"),
                    Field(WebsiteFormFieldTypes.Text, "Business or organization, if any"),
                    Field(WebsiteFormFieldTypes.Text, "How did you hear about us?"),
                    Field(WebsiteFormFieldTypes.Section, "Getting Started"),
                    Field(WebsiteFormFieldTypes.Textarea, "What would you like us to help with first?", required: true),
                    Field(WebsiteFormFieldTypes.Textarea, "Anything we should know before we begin?"),
                    Field(WebsiteFormFieldTypes.Dropdown, "Best time to reach you", options: new[] { "Morning", "Afternoon", "Evening", "Any time" })),
                // 816 (decisions 89 and 92, 2026-12-30): the request form of each starter pack (StarterPacks). Its key
                // is the address of the pack's request page, which is how a new site's page finds it
                // (WebsiteStarterPagesHelper.RequestFormAsync). Name, email and phone are built in by the renderer.
                PackTemplate(StarterPacks.HomeTrades, "Request Service",
                    "Tell us what is going on and we will get back to you to arrange a time.",
                    Field(WebsiteFormFieldTypes.Dropdown, "What do you need?", required: true,
                        options: new[] { "Repair", "Installation or replacement", "Maintenance or inspection", "Not sure" }),
                    Field(WebsiteFormFieldTypes.Textarea, "Describe the problem", required: true),
                    Field(WebsiteFormFieldTypes.Text, "Address or postal code of the job"),
                    Field(WebsiteFormFieldTypes.Dropdown, "How soon?", options: new[] { "As soon as possible", "This week", "No rush" }),
                    ReachYou()),
                PackTemplate(StarterPacks.Building, "Request a Quote",
                    "Tell us about your project and we will arrange a time to look at it.",
                    Field(WebsiteFormFieldTypes.Dropdown, "What kind of work?", required: true,
                        options: new[] { "Renovation", "Repair", "New build or addition", "Not sure" }),
                    Field(WebsiteFormFieldTypes.Textarea, "Tell us about the project", required: true),
                    Field(WebsiteFormFieldTypes.Text, "Address or postal code"),
                    Field(WebsiteFormFieldTypes.Dropdown, "When would you like to start?",
                        options: new[] { "As soon as possible", "In the next few months", "Just planning" }),
                    Field(WebsiteFormFieldTypes.Text, "Budget range, if you have one"),
                    ReachYou()),
                PackTemplate(StarterPacks.Outdoor, "Request a Quote",
                    "Tell us about your property and what you need, and we will get back to you with a price.",
                    Field(WebsiteFormFieldTypes.Dropdown, "What do you need?", required: true,
                        options: new[] { "One-time job", "Regular service", "Seasonal contract", "Not sure" }),
                    Field(WebsiteFormFieldTypes.Dropdown, "What kind of property?", options: new[] { "Home", "Business", "Rental or managed property" }),
                    Field(WebsiteFormFieldTypes.Textarea, "Tell us about it", required: true),
                    Field(WebsiteFormFieldTypes.Text, "Address or postal code"),
                    Field(WebsiteFormFieldTypes.Text, "How often?"),
                    ReachYou()),
                PackTemplate(StarterPacks.Health, "Book a Visit",
                    "Tell us what you would like to book and when, and we will confirm it with you.",
                    Field(WebsiteFormFieldTypes.Text, "What would you like to book?", required: true),
                    Field(WebsiteFormFieldTypes.DateTime, "Preferred day and time",
                        helpText: "We will confirm or suggest the closest available time."),
                    Field(WebsiteFormFieldTypes.Dropdown, "Is this your first visit?", options: new[] { "Yes", "No" }),
                    Field(WebsiteFormFieldTypes.Textarea, "Anything we should know?"),
                    ReachYou()),
                PackTemplate(StarterPacks.Creative, "Start a Project",
                    "Tell us about your idea and we will get back to you with how we would approach it.",
                    Field(WebsiteFormFieldTypes.Dropdown, "What is it for?", required: true,
                        options: new[] { "A wedding or event", "A business", "A personal project", "Something else" }),
                    Field(WebsiteFormFieldTypes.Text, "The date, if there is one"),
                    Field(WebsiteFormFieldTypes.Textarea, "Tell us about it", required: true),
                    Field(WebsiteFormFieldTypes.Text, "Budget range, if you have one"),
                    Field(WebsiteFormFieldTypes.Text, "How did you hear about us?")),
            };

            // 683 (audit 2026-11-26, D02-03, A03-06): a form was put back whenever its title was not in the table, at
            // every start of either app, so one SuperAdmin had deleted returned and one it had retitled got its
            // original back beside it. Each shipped form is now put in ONCE and recorded (SeedLedger): a recorded
            // form is left alone, there or not. One not recorded yet is recorded as it stands when it is already
            // there, and put in and recorded when it is missing (every shipped form at the first start after this
            // was built; afterwards only a form a later release adds).
            var recorded = await SeedLedger.RecordedAsync(db, SeedLedger.Forms);
            var unrecorded = desired.Where(t => !recorded.Contains(SeedLedger.Key(t.BusinessType, t.Title))).ToList();
            if (unrecorded.Count == 0) return;

            var missing = unrecorded.Where(t => !existingKeys.Contains((t.BusinessType, t.Title))).ToList();

            foreach (var template in missing)
            {
                var form = new WebsiteStarterForm
                {
                    BusinessType = template.BusinessType,
                    SystemKey = template.SystemKey,
                    Title = template.Title,
                    Description = template.Description,
                    SubmitButtonText = template.SubmitButtonText,
                    SuccessMessage = template.SuccessMessage,
                    SortOrder = template.SortOrder,
                    IsActive = true
                };
                db.WebsiteStarterForms.Add(form);
                await db.SaveChangesAsync();

                var fieldOrder = 0;
                foreach (var fieldSeed in template.Fields)
                {
                    var field = new WebsiteStarterFormField
                    {
                        WebsiteStarterFormId = form.Id,
                        FieldType = fieldSeed.FieldType,
                        Label = fieldSeed.Label,
                        Placeholder = fieldSeed.Placeholder,
                        HelpText = fieldSeed.HelpText,
                        IsRequired = fieldSeed.IsRequired,
                        SortOrder = fieldOrder++
                    };
                    db.WebsiteStarterFormFields.Add(field);
                    await db.SaveChangesAsync();

                    if (fieldSeed.Options.Length == 0) continue;

                    var optionOrder = 0;
                    foreach (var optionText in fieldSeed.Options)
                    {
                        db.WebsiteStarterFormFieldOptions.Add(new WebsiteStarterFormFieldOption
                        {
                            WebsiteStarterFormFieldId = field.Id,
                            Text = optionText,
                            SortOrder = optionOrder++
                        });
                    }
                    await db.SaveChangesAsync();
                }
            }

            // Recorded last, once every missing form is in with its fields: a start that stops part-way records
            // nothing, and the next one goes through the list again (a form it finds there is left as it is, as
            // it always was).
            SeedLedger.Record(db, SeedLedger.Forms, unrecorded.Select(t => SeedLedger.Key(t.BusinessType, t.Title)));
            await db.SaveChangesAsync();
        });

    private static FormTemplate Template(string businessType, string title, string description, int sortOrder, params FieldSeed[] fields) =>
        new(businessType, title, description, sortOrder, fields);

    // Vertical-specific fields go first; every meeting form then shares the same logistics tail
    // (format, preferred time, notes) so the family stays consistent as verticals are added.
    private static FormTemplate MeetingTemplate(string businessType, string description, params FieldSeed[] verticalFields) =>
        new(businessType, MeetingFormTitle, description, 2,
            verticalFields.Concat(new[]
            {
                Field(WebsiteFormFieldTypes.Dropdown, "Preferred meeting format", required: true,
                    options: new[] { "Video call (Zoom / Teams)", "Phone call", "In person at the office" }),
                Field(WebsiteFormFieldTypes.DateTime, "Preferred date & time", required: true,
                    helpText: "We will confirm or suggest the closest available time."),
                Field(WebsiteFormFieldTypes.Textarea, "Anything else we should know?",
                    placeholder: "Timelines, specific concerns, or anything you would like us to prepare for..."),
            }).ToArray())
        {
            SystemKey = WebsiteStarterForm.MeetingKey,
            SubmitButtonText = "Request my meeting",
            SuccessMessage = "Thank you - your meeting request is in. We will confirm the details by email within one business day."
        };

    // 816: a starter pack's request form. Found by its key, the address of the pack's request page, so SuperAdmin may
    // change its title.
    private static FormTemplate PackTemplate(string pack, string title, string description, params FieldSeed[] fields) =>
        new(pack, title, description, 0, fields)
        {
            SystemKey = StarterPacks.All.First(p => p.Name == pack).RequestSlug,
            SubmitButtonText = "Send request",
            SuccessMessage = "Thank you. Your request is in, and we will get back to you shortly."
        };

    private static FieldSeed ReachYou() =>
        Field(WebsiteFormFieldTypes.Dropdown, "Best way to reach you", options: new[] { "Phone call", "Text message", "Email" });

    // The title the meeting forms are shipped with. 683 (A03-06): no longer how one is found (that is
    // WebsiteStarterForm.MeetingKey, see WebsiteStarterPagesHelper.MeetingFormAsync); SuperAdmin may change it.
    public const string MeetingFormTitle = "Request a Meeting";

    // 683 (A03-06): the name the one-time step that gives the existing meeting forms their key is recorded under.
    private const string MeetingKeyFixUp = "683-meeting-form-key";

    private static FieldSeed Field(string fieldType, string label, string placeholder = "", string helpText = "", bool required = false, string[]? options = null) =>
        new(fieldType, label, placeholder, helpText, required, options ?? System.Array.Empty<string>());

    private record FormTemplate(string BusinessType, string Title, string Description, int SortOrder, FieldSeed[] Fields)
    {
        public string SystemKey { get; init; } = string.Empty;
        public string SubmitButtonText { get; init; } = "Submit";
        public string SuccessMessage { get; init; } = "Thank you. Your response was sent.";
    }

    private record FieldSeed(string FieldType, string Label, string Placeholder, string HelpText, bool IsRequired, string[] Options);
}
