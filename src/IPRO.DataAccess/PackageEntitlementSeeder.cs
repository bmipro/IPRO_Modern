using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.DataAccess;

// Guarded by SeedGuard: check-then-insert on BillingRules.PackageName, run by both apps against the
// same database from the same push. BillingRules has no unique index on PackageName, so the race
// duplicates package rows rather than throwing at insert time -- and the duplicate is what does the
// damage, because EnsurePackagesAsync then builds a dictionary keyed on PackageName and a duplicate
// key throws ArgumentException there instead.
//
// That is worse than the 2026-07-29 outage it resembles: the bad rows persist, so EVERY subsequent
// start of BOTH apps throws in the same place. A one-time race becomes a permanent boot crash-loop
// that no restart clears. Hence two defences here -- the lock to stop it happening, and a
// duplicate-tolerant read below so an already-poisoned database can still boot.
public static class PackageEntitlementSeeder
{
    private const int Unlimited = -1;

    public static async Task SeedAsync(IPRODbContext db, ILogger? logger = null)
    {
        await SeedGuard.RunAsync(db, "PackageEntitlements", logger, async () =>
        {
            var packages = await EnsurePackagesAsync(db, logger);
            await EnsureFeaturesAsync(db, packages);
            await EnsureAnnouncementBarOnEveryPackageAsync(db);
            await EnsurePromotionalPopupOnEveryPackageAsync(db);
            // 683 (audit 2026-11-26, D01-18): these corrections said "once" but ran at every start of either app, so
            // a choice SuperAdmin made on the Packages screen (Google Calendar sync off for one package, a support
            // limit, a feature's wording, SMS) was undone at the next release. Each now runs once and is recorded
            // (SeedLedger.FixUps). Deleting withdrawn features still runs every time: SuperAdmin cannot make those.
            var fixUpsDone = await SeedLedger.RecordedAsync(db, SeedLedger.FixUps);
            await OnceAsync(db, fixUpsDone, GoogleCalendarSyncFixUp, () => RepairGoogleCalendarSyncEntitlementAsync(db, packages));
            await OnceAsync(db, fixUpsDone, SmsReminderFixUp, () => RepairSmsReminderEntitlementAsync(db));
            await RetireWithdrawnFeaturesAsync(db);
            await OnceAsync(db, fixUpsDone, FeatureNamesFixUp, () => RenameMisnamedFeaturesAsync(db));
            await OnceAsync(db, fixUpsDone, SupportRowFixUp, () => RepairSupportRowAsync(db));
        });
    }

    private const string GoogleCalendarSyncFixUp = "entitlements.gcal-sync";
    private const string SmsReminderFixUp = "entitlements.sms";
    private const string FeatureNamesFixUp = "entitlements.feature-names";
    private const string SupportRowFixUp = "entitlements.support-row";

    private static async Task OnceAsync(IPRODbContext db, HashSet<string> done, string key, Func<Task> repair)
    {
        if (done.Contains(key)) return;
        await repair();
        SeedLedger.Record(db, SeedLedger.FixUps, new[] { key });
        await db.SaveChangesAsync();
    }

    // The four packages iPro ships. (A static list since 683, A02-08, so their names can be read from outside.)
    private static readonly PackageDefinition[] ShippedPackages =
    {
        // Annual is priced at 10x monthly -- pay for the year, get two months free. Previously
        // 12x, which offered no reason to pay annually and read as a bad deal on the most
        // closely-read page on the site. Changing these values only affects a fresh database;
        // existing rows are edited in Super Admin -> Packages, and the PayPal plan MUST be
        // re-synced there afterwards or PayPal keeps billing the old plan's price.
        new PackageDefinition("IPro Silver", "Entry package for individual advisors.", 40m, 120m, 400m, 150m, 500, 12),
        new PackageDefinition("IPro Gold", "Everything in Silver, plus e-cards, e-letters, unlimited contacts and more storage.", 60m, 180m, 600m, 200m, Unlimited, Unlimited),
        new PackageDefinition("IPro Platinum", "Everything in Gold, plus the AI daily assistant, client portal, invoicing, blog and Google Calendar sync.", 90m, 270m, 900m, 400m, Unlimited, Unlimited),
        new PackageDefinition("Broker Package", "Broker/team package. Pricing, setup, and monthly fees vary.", 0m, 0m, 0m, 0m, Unlimited, Unlimited)
    };

    // 683 (audit 2026-11-26, A02-08): the names of those four, exactly as this step looks for them at every
    // start of either app. A package found under none of them is made again here (active, at the default
    // prices, with no PayPal plan), and the tier order, the old package numbers and the feature table all go by
    // these names too. So SuperAdmin's Packages screen refuses to rename one of the four (PackagesController.Edit
    // reads this list; the names are written nowhere else for that purpose).
    public static IReadOnlyList<string> ShippedPackageNames { get; } = ShippedPackages.Select(d => d.Name).ToArray();

    private static async Task<Dictionary<string, BillingRule>> EnsurePackagesAsync(IPRODbContext db, ILogger? logger)
    {
        var packageDefinitions = ShippedPackages;

        foreach (var definition in packageDefinitions)
        {
            var existing = await db.BillingRules.FirstOrDefaultAsync(p => p.PackageName == definition.Name);
            if (existing == null)
            {
                existing = new BillingRule
                {
                    PackageName = definition.Name,
                    Description = definition.Description,
                    MonthlyPrice = definition.MonthlyPrice,
                    QuarterlyPrice = definition.QuarterlyPrice,
                    AnnualPrice = definition.AnnualPrice,
                    SetupFee = definition.SetupFee,
                    MaxClients = definition.MaxClients,
                    MaxNewsletters = definition.MaxNewsletters,
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow
                };
                await db.BillingRules.AddAsync(existing);
            }
            else
            {
                existing.Description = string.IsNullOrWhiteSpace(existing.Description) ? definition.Description : existing.Description;
                // 496: the two descriptions seeded before 2026-08-28 name features withdrawn since (banners,
                // coupons, mail tools; managed content, SEO), and the preview prints the description under
                // "the plan this preview is showing". Only the exact old seeded text is replaced; a
                // description the owner wrote in SuperAdmin is never touched.
                if (StaleSeededDescriptions.TryGetValue(existing.Description ?? string.Empty, out var currentDescription))
                {
                    existing.Description = currentDescription;
                }
                // 683 (audit 2026-11-26, A02-01): a package that exists keeps its setup fee and its limits. This
                // step used to read 0 as "not set" and write the seeded 150 / 200 / 400 back at every start of
                // either app, so a setup fee SuperAdmin had set to $0 returned by itself. The defaults are for a
                // package being made (above), never for one already there.
            }
        }

        await db.SaveChangesAsync();

        // Duplicate-tolerant on purpose. ToDictionaryAsync(p => p.PackageName) throws
        // ArgumentException the moment two rows share a name, and because the rows persist that
        // turns one race into a permanent boot crash-loop on both apps. Group and take the lowest
        // Id -- the original -- so a poisoned database still starts and stays deterministic about
        // which row wins.
        var names = packageDefinitions.Select(d => d.Name).ToArray();
        var rows = await db.BillingRules
            .Where(p => names.Contains(p.PackageName))
            .ToListAsync();
        // The column's collation can match more than case (accents); only a name equal to a shipped one but for case
        // is taken for it.
        rows = rows.Where(p => names.Any(n => string.Equals(n, p.PackageName, StringComparison.OrdinalIgnoreCase))).ToList();

        // 683 (audit 2026-11-26, TODO 712): the lookup above matches a row stored with other capitals ("iPro Silver"),
        // because the column ignores case, but the grouping here did not: the feature table, keyed by the shipped
        // spelling, then threw at every start and the steps after it never ran. Rows are grouped, and the result is
        // keyed, by the shipped spelling, ignoring case.
        var duplicated = rows.GroupBy(p => p.PackageName, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1).ToList();
        if (duplicated.Count > 0)
        {
            logger?.LogWarning(
                "BillingRules has duplicate package rows for {Names}. Using the earliest of each; " +
                "clean up the extras, as agents may be pointed at the wrong row.",
                string.Join(", ", duplicated.Select(g => $"{g.Key} x{g.Count()}")));
        }

        return rows
            .GroupBy(p => p.PackageName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => names.First(n => string.Equals(n, g.Key, StringComparison.OrdinalIgnoreCase)),
                g => g.OrderBy(p => p.Id).First(),
                StringComparer.OrdinalIgnoreCase);
    }

    private static async Task EnsureFeaturesAsync(IPRODbContext db, IReadOnlyDictionary<string, BillingRule> packages)
    {
        var definitions = BuildFeatureDefinitions();
        var existingFeatures = await db.PackageFeatures.ToListAsync();

        foreach (var definition in definitions)
        {
            foreach (var packageName in packages.Keys)
            {
                var value = definition.Values[packageName];
                var billingRuleId = packages[packageName].Id;
                var existing = existingFeatures.FirstOrDefault(f =>
                    f.BillingRuleId == billingRuleId && f.FeatureCode == definition.Code);

                if (existing == null)
                {
                    await db.PackageFeatures.AddAsync(new PackageFeature
                    {
                        BillingRuleId = billingRuleId,
                        FeatureCode = definition.Code,
                        FeatureName = definition.Name,
                        IsIncluded = value.IsIncluded,
                        LimitValue = value.LimitValue,
                        LimitLabel = value.LimitLabel,
                        SortOrder = definition.SortOrder,
                        CreatedAt = DateTime.UtcNow
                    });
                }
                else
                {
                    existing.FeatureName = string.IsNullOrWhiteSpace(existing.FeatureName) ? definition.Name : existing.FeatureName;
                    existing.SortOrder = existing.SortOrder == 0 ? definition.SortOrder : existing.SortOrder;
                }
            }
        }

        await db.SaveChangesAsync();
    }

    // 528: the owner's "every plan gets it" -- also the packages EnsureFeaturesAsync does not know (trials,
    // packages SuperAdmin made, a renamed one), which would otherwise have no row and so no bar. A package
    // that already has a row keeps it as it is: unticking it in SuperAdmin -> Packages writes a row with
    // IsIncluded false, and that is never put back.
    private static async Task EnsureAnnouncementBarOnEveryPackageAsync(IPRODbContext db)
    {
        var withRow = await db.PackageFeatures
            .Where(f => f.FeatureCode == PackageFeatureCodes.AnnouncementBar)
            .Select(f => f.BillingRuleId)
            .ToListAsync();
        var missing = await db.BillingRules.Where(r => !withRow.Contains(r.Id)).Select(r => r.Id).ToListAsync();
        if (missing.Count == 0) return;

        foreach (var billingRuleId in missing)
        {
            await db.PackageFeatures.AddAsync(new PackageFeature
            {
                BillingRuleId = billingRuleId,
                FeatureCode = PackageFeatureCodes.AnnouncementBar,
                FeatureName = "Announcement bar across the top of your website",
                IsIncluded = true,
                LimitLabel = string.Empty,
                SortOrder = 180,
                CreatedAt = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync();
    }

    // 529: the same for the promotional pop-up (the owner, 2026-11-19: "every plan gets it"): every package,
    // trials and SuperAdmin's own included; a row SuperAdmin unticked is never put back.
    private static async Task EnsurePromotionalPopupOnEveryPackageAsync(IPRODbContext db)
    {
        var withRow = await db.PackageFeatures
            .Where(f => f.FeatureCode == PackageFeatureCodes.PromotionalPopup)
            .Select(f => f.BillingRuleId)
            .ToListAsync();
        var missing = await db.BillingRules.Where(r => !withRow.Contains(r.Id)).Select(r => r.Id).ToListAsync();
        if (missing.Count == 0) return;

        foreach (var billingRuleId in missing)
        {
            await db.PackageFeatures.AddAsync(new PackageFeature
            {
                BillingRuleId = billingRuleId,
                FeatureCode = PackageFeatureCodes.PromotionalPopup,
                FeatureName = "Promotional pop-up on your website",
                IsIncluded = true,
                LimitLabel = string.Empty,
                SortOrder = 185,
                CreatedAt = DateTime.UtcNow
            });
        }
        await db.SaveChangesAsync();
    }

    // One-time data repair, not a schema change: the GoogleCalendarSync row above was originally
    // seeded with every package denied (no,no,no,no) -- a configuration bug, not an intentional
    // launch state, since GoogleCalendarController actively gates on it and the sync job has run
    // on a recurring schedule since 2026-07-19. EnsureFeaturesAsync deliberately never re-syncs
    // IsIncluded on a PackageFeature row that already exists (SuperAdmin can hand-edit entitlements
    // per package via the Packages screen, and a blind re-sync on every startup would silently
    // clobber that), so correcting the definition above only fixes fresh installs -- any
    // already-seeded database keeps the wrong value until corrected here. Narrowly scoped to this
    // one feature/package combination so it can't touch a real SuperAdmin customization elsewhere;
    // becomes a permanent no-op the first time it runs against a database where this is fixed.
    private static async Task RepairGoogleCalendarSyncEntitlementAsync(IPRODbContext db, IReadOnlyDictionary<string, BillingRule> packages)
    {
        var changed = false;
        foreach (var packageName in new[] { "IPro Platinum", "Broker Package" })
        {
            if (!packages.TryGetValue(packageName, out var package)) continue;
            var feature = await db.PackageFeatures.FirstOrDefaultAsync(f =>
                f.BillingRuleId == package.Id && f.FeatureCode == PackageFeatureCodes.GoogleCalendarSync);
            if (feature != null && !feature.IsIncluded)
            {
                feature.IsIncluded = true;
                feature.LimitValue = null;
                feature.LimitLabel = "";
                changed = true;
            }
        }

        if (changed)
        {
            await db.SaveChangesAsync();
        }
    }

    // The mirror image of the repair above, for the opposite mistake: SMS reminders were seeded as
    // INCLUDED on all four packages and the feature does not exist. Nothing sends an SMS anywhere in
    // this codebase; it sits in DOCS/TODO.md as backlog. The consequence was public: the pricing
    // page's feature comparison table showed "Mobile SMS reminder" with a tick against every plan,
    // so the cheapest tier advertised a capability that cannot fire.
    //
    // As above, EnsureFeaturesAsync never re-syncs IsIncluded on an existing row, so fixing the
    // definition only helps fresh installs. This corrects databases seeded before 15 Aug 2026.
    // Scoped to this one feature code, and a permanent no-op once it has run.
    //
    // If SMS is ever built: flip the definition in BuildFeatureDefinitions, and DELETE this method
    // rather than leaving it to switch the feature back off on every startup.
    // Owner decision 2026-08-28: four features were sold in every package's comparison table with
    // no implementation anywhere in the codebase -- rotating banner, newsboard, mail merge and
    // printable label creator. They are WITHDRAWN, not deferred: their definitions are gone from
    // BuildFeatureDefinitions above, and this deletes the rows an existing database already has.
    //
    // Deleting rather than un-ticking is deliberate. The homepage comparison table renders one row
    // per PackageFeature that exists, so an un-ticked row would still show the feature name with a
    // dash against every plan -- advertising something we do not build. The row has to go.
    //
    // The fifth, MultilingualEditor, is KEPT and RENAMED. The capability is real but it is not an
    // editor we ship: an agent writes in whatever editor they like and pastes the content in, and
    // it renders correctly -- bahmanmotamed.247advisers.com/article is a live Farsi article created
    // exactly that way. "Multilingual editor support" implied a product feature; the new wording
    // describes what actually happens.
    //
    // Same reasoning as RepairSmsReminderEntitlementAsync below: EnsureFeaturesAsync only ever ADDS
    // missing rows and never re-syncs an existing row's name or IsIncluded, so changing the
    // definitions alone would fix fresh installs and leave production selling all five forever.
    //
    // A permanent no-op once it has run. If any of the four is ever built, re-add its definition
    // and DELETE its code from RetiredFeatureCodes rather than leaving this to delete the rows on
    // every startup.
    private static readonly Dictionary<string, string> StaleSeededDescriptions = new(StringComparer.Ordinal)
    {
        ["Expanded package with marketing, banners, coupons, and mail tools."] =
            "Everything in Silver, plus e-cards, e-letters, unlimited contacts and more storage.",
        ["Premium package with managed content, SEO, and PayPal tools."] =
            "Everything in Gold, plus the AI daily assistant, client portal, invoicing, blog and Google Calendar sync."
    };

    private static readonly string[] RetiredFeatureCodes =
    {
        "rotating_banner", "newsboard", "mail_merge", "printable_label_creator",
        // Retired 2026-08-28 in the same decision round. A general "frame any URL" block was
        // judged not worth building: most sites send X-Frame-Options/CSP that refuse framing, so
        // it would silently render blank for many URLs, and framing arbitrary sites is a phishing
        // surface. The embeds that matter -- Video and Maps -- already exist as their own blocks.
        "framed_link_manager",
        // Withdrawn 2026-08-28, same round: both promised ongoing HUMAN work ("Managed SEO for all
        // pages"; "Designated support") that the business is not committing to at launch. The SEO
        // TOOLING that exists (meta descriptions, sitemap, robots) stays sold as the built-in SEO
        // tool row; a support commitment can return as package data if it is ever made for real.
        "managed_seo", "designated_support",
        // Owner decision 2026-09-08 (TODO 464), from the public package table: four rows for things
        // the product does not offer, none of whose codes is checked anywhere in the code. The
        // Calculator block exists but computes mortgage, refinance, rent-vs-buy, retirement, tax
        // comparison, loan amortisation and APR -- there is no needs-analysis calculator. Promotion
        // codes are a SuperAdmin signup tool, not an agent-facing coupon manager. The Did You Know
        // block is gated by Newsletters. A quote request is any custom form.
        "coupon_manager", "needs_analysis_calculator", "did_you_know_manager", "quote_form"
        // "email_reminder" was here for a few hours on 2026-09-18: 496 withdrew the row because its
        // only job had been removed on 2026-09-09 and nothing read the code; 498 built the daily
        // follow-ups email the same day (FollowUpReminderJob, which DOES read the code), so the
        // definition is back below and the code is out of this list, as the note above asks.
    };

    internal const string MultilingualFeatureName = "Content in any language"; // shortened 2026-09-08

    // Features that are REAL but were sold under a name that overstated or misdescribed them.
    // Renamed rather than withdrawn: the capability exists, only the wording was wrong.
    //   custom_home_buttons -- the CallToAction block. It carries the agent's own ButtonText and
    //     ButtonUrl in three layouts (banner/card/split), so "custom buttons" is fair -- but it is
    //     a call-to-action SECTION and works on any page, not just the home page.
    internal static readonly (string Code, string Name)[] RenamedFeatures =
    {
        (PackageFeatureCodes.MultilingualEditor, MultilingualFeatureName),
        (PackageFeatureCodes.CustomHomeButtons, "Call-to-action sections with your own button text and link"),
        //   managed_blog -- the code name is historical. The feature USED to promise "one unique blog
        //     per month written and managed", a service that was never delivered and which the
        //     homepage audit flagged. As of 2026-08-28 it is a real product feature instead: the Blog
        //     block, which lists the agent's own published articles on their site. AI drafting help
        //     is NOT part of this row -- that is gated by AiDailyAssistant, so the two can be
        //     unbundled later.
        (PackageFeatureCodes.ManagedBlog, "Blog on your website - publish your own articles"),
        //   prospect_manager -- the Website Leads inbox: every form submission on the site becomes a
        //     lead there. Real, but "Prospect manager" was the marketing name and nobody recognised it.
        //   social_media_integration -- Social Posts: draft a post, check each platform's limits, track
        //     it. There is no auto-posting or feed embed, so "integration" overstated it (2026-09-08).
        (PackageFeatureCodes.ProspectManager, "Website leads inbox"),
        (PackageFeatureCodes.SocialMediaIntegration, "Social posts: draft and track"),
        //   Owner, 2026-09-08: the list wants three to five words a row, like its neighbours. These
        //   three were real but wordy or dated; the detail is in the help guides.
        (PackageFeatureCodes.MenuCreator, "Website menu editor (3 levels)"),
        (PackageFeatureCodes.SeoTool, "Built-in SEO and sitemap"),
        (PackageFeatureCodes.EmailTracking, "Email delivery tracking"),
        (PackageFeatureCodes.VisitorTracking, "Website analytics"),
        // 496: what exists behind this row is the Payment Link on the adviser's profile, shown as a
        // Pay Now button on their client invoices -- a Platinum feature, as the row's ticks say.
        (PackageFeatureCodes.PayPalIntegration, "Pay Now link on client invoices"),
        // 496: see RepairSupportRowAsync.
        (PackageFeatureCodes.SupportTraining, "Support by phone, email and portal tickets"),
        // 498: a database that never ran 496's removal still carries this row as "Email reminder".
        (PackageFeatureCodes.EmailReminder, "Daily follow-up reminder email")
    };

    private static async Task RetireWithdrawnFeaturesAsync(IPRODbContext db)
    {
        var withdrawn = await db.PackageFeatures
            .Where(f => RetiredFeatureCodes.Contains(f.FeatureCode))
            .ToListAsync();

        if (withdrawn.Count > 0)
        {
            db.PackageFeatures.RemoveRange(withdrawn);
            await db.SaveChangesAsync();
        }
    }

    // The renames above, once (D01-18): after that a name SuperAdmin types on the Packages screen stays.
    private static async Task RenameMisnamedFeaturesAsync(IPRODbContext db)
    {
        var changed = false;
        foreach (var (code, name) in RenamedFeatures)
        {
            var rows = await db.PackageFeatures.Where(f => f.FeatureCode == code).ToListAsync();
            foreach (var feature in rows)
            {
                if (feature.FeatureName != name)
                {
                    feature.FeatureName = name;
                    changed = true;
                }
            }
        }

        if (changed)
        {
            await db.SaveChangesAsync();
        }
    }

    // 496: the support row read "Limited" on Silver and "Unlimited" above it. Neither word was defined
    // anywhere, and SupportController makes no distinction between plans: every adviser can open a
    // ticket, write or call. The same class as "Designated support", withdrawn 2026-08-28. The rename
    // is in RenamedFeatures; this clears the undefined labels on rows that already exist, which
    // EnsureFeaturesAsync never re-syncs. A no-op once it has run.
    private static async Task RepairSupportRowAsync(IPRODbContext db)
    {
        var rows = await db.PackageFeatures
            .Where(f => f.FeatureCode == PackageFeatureCodes.SupportTraining)
            .ToListAsync();

        var changed = false;
        foreach (var feature in rows)
        {
            if (!feature.IsIncluded || feature.LimitValue.HasValue || !string.IsNullOrEmpty(feature.LimitLabel))
            {
                feature.IsIncluded = true;
                feature.LimitValue = null;
                feature.LimitLabel = string.Empty;
                changed = true;
            }
        }

        if (changed)
        {
            await db.SaveChangesAsync();
        }
    }

    private static async Task RepairSmsReminderEntitlementAsync(IPRODbContext db)
    {
        var rows = await db.PackageFeatures
            .Where(f => f.FeatureCode == PackageFeatureCodes.SmsReminder)
            .ToListAsync();

        var changed = false;
        foreach (var feature in rows)
        {
            if (feature.IsIncluded)
            {
                feature.IsIncluded = false;
                changed = true;
            }
            if (feature.FeatureName == "Mobile SMS reminder")
            {
                feature.FeatureName = "Mobile SMS reminder (not yet available)";
                changed = true;
            }
        }

        if (changed)
        {
            await db.SaveChangesAsync();
        }
    }

    private static IReadOnlyList<FeatureDefinition> BuildFeatureDefinitions()
    {
        var all = new FeatureValue(true);
        var no = new FeatureValue(false);
        var limited = new FeatureValue(true, null, "Limited");
        var unlimited = new FeatureValue(true, Unlimited, "Unlimited");

        return new List<FeatureDefinition>
        {
            Feature(10, PackageFeatureCodes.InstantWebsite, "Self managed instant website with full content", all, all, all, all),
            // 580 (2026-10-15): a catalogue line the owner asked for, not something the code gates on --
            // every website gets 578's accessibility work and 579's statement, whatever the package. Second
            // in the table so the collapsed comparison (six rows) shows it.
            Feature(15, PackageFeatureCodes.Accessibility, "Accessible to visitors with disabilities", all, all, all, all),
            Feature(20, PackageFeatureCodes.LeadGenerator, "Automated lead generator", all, all, all, all),
            Feature(30, PackageFeatureCodes.CalendarScheduler, "Calendar scheduler", all, all, all, all),
            // 498: one email each morning listing the follow-ups due and overdue (FollowUpReminderJob).
            Feature(40, PackageFeatureCodes.EmailReminder, "Daily follow-up reminder email", all, all, all, all),
            // SMS IS NOT BUILT. Seeded as excluded on every package so a fresh database never
            // advertises it on the public pricing comparison, and no agent is entitled to a
            // feature that cannot fire. It stays in the catalogue rather than being deleted so the
            // feature code keeps its identity if SMS is ever implemented -- flip the values then.
            // NOTE: this seeder only fills blank names and never rewrites IsIncluded on existing
            // rows, so databases seeded before 15 Aug 2026 still have this ticked on all four
            // packages and must be corrected in Super Admin -> Packages. See DOCS/TODO.md.
            Feature(50, PackageFeatureCodes.SmsReminder, "Mobile SMS reminder (not yet available)", no, no, no, no),
            Feature(60, PackageFeatureCodes.PreDesignedECard, "Pre-designed e-card", no, all, all, all),
            Feature(70, PackageFeatureCodes.PreDesignedELetters, "Pre-designed e-letters", no, all, all, all),
            Feature(80, PackageFeatureCodes.MarketingCampaign, "Automated marketing campaign", all, all, all, all),
            Feature(90, PackageFeatureCodes.Contacts, "Contacts", new FeatureValue(true, 500, "500"), unlimited, unlimited, unlimited),
            Feature(100, PackageFeatureCodes.WebsiteDesign, "Pre-formatted website design", all, all, all, all),
            Feature(110, PackageFeatureCodes.Newsletters, "Create and send newsletters", all, all, all, all),
            Feature(120, PackageFeatureCodes.SupportTraining, "Support by phone, email and portal tickets", all, all, all, all),
            Feature(150, PackageFeatureCodes.FileUploadCapacity, "File upload capacity", new FeatureValue(true, 50, "50 MB"), new FeatureValue(true, 500, "500 MB"), new FeatureValue(true, 1000, "1000 MB"), new FeatureValue(true, 1000, "1000 MB/per user")),
            Feature(170, PackageFeatureCodes.MultiDomainSupport, "Multi domain support", new FeatureValue(true, 2, "2"), unlimited, unlimited, unlimited),
            // 525 (2026-09-27): true on every package -- each hosted domain gets an Azure managed certificate
            // that renews itself. A catalogue line the owner asked for, not something the code gates on.
            Feature(175, PackageFeatureCodes.SslCertificate, "SSL certificate for every domain we host, renewed automatically", all, all, all, all),
            // 528 (2026-11-18): on every plan (the owner), and SuperAdmin can take it off one. Every other
            // package -- trials, ones SuperAdmin made -- gets it from EnsureAnnouncementBarOnEveryPackageAsync.
            Feature(180, PackageFeatureCodes.AnnouncementBar, "Announcement bar across the top of your website", all, all, all, all),
            // 529 (2026-11-19): on every plan too; other packages get it from EnsurePromotionalPopupOnEveryPackageAsync.
            Feature(185, PackageFeatureCodes.PromotionalPopup, "Promotional pop-up on your website", all, all, all, all),
            Feature(200, PackageFeatureCodes.CustomHomeButtons, "Call-to-action sections with your own button text and link", all, all, all, all),
            Feature(220, PackageFeatureCodes.SeoTool, "Built-in SEO and sitemap", all, all, all, all),
            Feature(250, PackageFeatureCodes.MeetingRequestForm, "Request meeting form with email function", all, all, all, all),
            Feature(260, PackageFeatureCodes.OutlookImport, "Import contact list from Outlook", all, all, all, all),
            Feature(270, PackageFeatureCodes.EmailTracking, "Email delivery tracking", all, all, all, all),
            Feature(280, PackageFeatureCodes.VisitorTracking, "Website analytics", all, all, all, all),
            Feature(290, PackageFeatureCodes.CustomWebPages, "Custom web pages", all, all, all, all),
            Feature(300, PackageFeatureCodes.SocialMediaIntegration, "Social posts: draft and track", all, all, all, all),
            // 465 (2026-09-08): the Social links block -- the footer's social profiles shown in the page body.
            Feature(310, PackageFeatureCodes.SocialLinksBlock, "Social links on your website", all, all, all, all),
            Feature(320, PackageFeatureCodes.MenuCreator, "Website menu editor (3 levels)", all, all, all, all),
            Feature(330, PackageFeatureCodes.TestimonialManager, "Testimonial manager", all, all, all, all),
            Feature(340, PackageFeatureCodes.MultilingualEditor, "Supports multilingual content (paste from any editor)", all, all, all, all),
            Feature(350, PackageFeatureCodes.ProspectManager, "Website leads inbox", all, all, all, all),
            Feature(360, PackageFeatureCodes.ManagedBlog, "Blog on your website - publish your own articles", no, no, all, all),
            Feature(380, PackageFeatureCodes.PayPalIntegration, "Pay Now link on client invoices", no, no, all, all),
            Feature(400, PackageFeatureCodes.ClientInvoicing, "Client invoicing and estimates", no, no, all, all),
            Feature(410, PackageFeatureCodes.ClientPortal, "Client portal (login, messages, documents, appointments)", no, no, all, all),
            Feature(420, PackageFeatureCodes.GoogleCalendarSync, "Google Calendar two-way sync", no, no, all, all),
            Feature(430, PackageFeatureCodes.LifeEventReminders, "Client life-event reminders (birthdays, renewals, anniversaries)", no, no, all, all),
            Feature(440, PackageFeatureCodes.PollSurveys, "Poll and survey builder", all, all, all, all),
            Feature(450, PackageFeatureCodes.LeadMagnet, "Lead magnet download block", all, all, all, all),
            Feature(460, PackageFeatureCodes.AiDailyAssistant, "AI Assistant features", no, no, all, all),
            Feature(470, PackageFeatureCodes.CustomForms, "Custom form builder", all, all, all, all),
            Feature(480, PackageFeatureCodes.TeamMembers, "Team member logins",
                new FeatureValue(true, 1, "1"), new FeatureValue(true, 2, "2"),
                new FeatureValue(true, 5, "5"), new FeatureValue(true, 10, "10"))
        };
    }

    private static FeatureDefinition Feature(int sortOrder, string code, string name, FeatureValue silver, FeatureValue gold, FeatureValue platinum, FeatureValue broker) =>
        new(sortOrder, code, name, new Dictionary<string, FeatureValue>
        {
            ["IPro Silver"] = silver,
            ["IPro Gold"] = gold,
            ["IPro Platinum"] = platinum,
            ["Broker Package"] = broker
        });

    private sealed record PackageDefinition(string Name, string Description, decimal MonthlyPrice, decimal QuarterlyPrice, decimal AnnualPrice, decimal SetupFee, int MaxClients, int MaxNewsletters);
    private sealed record FeatureDefinition(int SortOrder, string Code, string Name, IReadOnlyDictionary<string, FeatureValue> Values);
    private sealed record FeatureValue(bool IsIncluded, int? LimitValue = null, string LimitLabel = "");
}
