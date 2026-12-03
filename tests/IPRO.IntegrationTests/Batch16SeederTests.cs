using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 16, group O: start-up steps that put back what SuperAdmin chose.
//   TODO 712 (1)  the website template step turned a Classic Sidebar set to "no sidebar" back on, and made a
//                 template the default again when SuperAdmin had un-ticked the last one; the admin page dropped the
//                 sidebar from every save.
//   TODO 712 (2)  the tax rate step brought back a province whose code SuperAdmin had changed, at the shipped rate.
//   TODO 712 (3)  the package step threw at every start when a shipped package was stored with other capitals.
//   D01-18        the package step's "one-time" corrections ran at every start and undid SuperAdmin's choices.
public class Batch16SeederTests
{
    // ---------------------------------------------------------------- TODO 712 (1): website templates

    [Fact]
    public async Task A_classic_sidebar_template_saved_with_no_sidebar_keeps_no_sidebar_at_the_next_start()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        // What the admin page's save writes: the whole design, sidebar included, here set to none.
        var classic = await db.WebsiteTemplates.SingleAsync(t => t.TemplateKey == WebsiteTemplateSeeder.ClassicSidebarTemplateKey);
        var design = WebsiteTemplateDesign.FromTemplate(classic);
        Assert.Equal("left", design.SidebarPosition);
        design.SidebarPosition = "none";
        classic.LayoutJson = design.ToLayoutJson();
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await WebsiteTemplateSeeder.SeedAsync(db);   // the next start-up
        db.ChangeTracker.Clear();

        var after = await db.WebsiteTemplates.AsNoTracking().SingleAsync(t => t.TemplateKey == WebsiteTemplateSeeder.ClassicSidebarTemplateKey);
        Assert.Equal("none", WebsiteTemplateDesign.FromTemplate(after).SidebarPosition);
    }

    [Fact]
    public async Task A_classic_sidebar_template_stored_before_the_sidebar_setting_existed_still_gets_the_left_sidebar()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        // A LayoutJson written before sidebarPosition existed: no such property at all.
        await db.WebsiteTemplates.Where(t => t.TemplateKey == WebsiteTemplateSeeder.ClassicSidebarTemplateKey)
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.LayoutJson, "{ \"renderer\": \"classic-sidebar\", \"accentColor\": \"#315b46\" }"));
        db.ChangeTracker.Clear();

        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        var after = await db.WebsiteTemplates.AsNoTracking().SingleAsync(t => t.TemplateKey == WebsiteTemplateSeeder.ClassicSidebarTemplateKey);
        Assert.Equal("left", WebsiteTemplateDesign.FromTemplate(after).SidebarPosition);
        Assert.Equal("#315b46", WebsiteTemplateDesign.FromTemplate(after).AccentColor);
    }

    [Fact]
    public async Task A_template_list_with_no_default_stays_without_one_at_the_next_start()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await WebsiteTemplateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        // The first start makes the shipped template the default.
        Assert.Equal(WebsiteTemplateSeeder.DefaultTemplateKey,
            await db.WebsiteTemplates.Where(t => t.IsDefault).Select(t => t.TemplateKey).SingleAsync());

        // SuperAdmin un-ticks "Use as default template" on it.
        await db.WebsiteTemplates.ExecuteUpdateAsync(u => u.SetProperty(t => t.IsDefault, false));
        db.ChangeTracker.Clear();

        await WebsiteTemplateSeeder.SeedAsync(db);   // the next start-up
        db.ChangeTracker.Clear();

        Assert.Equal(0, await db.WebsiteTemplates.CountAsync(t => t.IsDefault));
    }

    [Fact]
    public void The_template_page_sends_the_sidebar_with_every_save_and_lets_SuperAdmin_choose_it()
    {
        // The page builds the saved design in the browser; before, it left the sidebar out, and the server read the
        // missing value as "none", so every save of Classic Sidebar switched the sidebar off.
        var view = File.ReadAllText(FindRepoFile(Path.Combine("src", "IPRO.Admin", "Views", "WebsiteTemplates", "Edit.cshtml")));
        Assert.Contains("sidebarPosition: document.getElementById('sidebarPosition')?.value || 'none',", view);
        Assert.Contains("<label for=\"sidebarPosition\" class=\"form-label fw-semibold\">Sidebar</label>", view);
        Assert.Contains("<select id=\"sidebarPosition\" class=\"form-select\">", view);
        Assert.Contains("<option value=\"left\" selected=\"@(design.SidebarPosition == \"left\")\">Sidebar on the left</option>", view);
        Assert.Contains("'buttonStyle', 'sidebarPosition'].forEach", view);
    }

    // ---------------------------------------------------------------- TODO 712 (2): tax rates

    [Fact]
    public async Task A_province_given_another_code_in_SuperAdmin_does_not_come_back_at_the_shipped_rate()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await TaxRateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        Assert.Equal(13, await db.ProvinceTaxRates.CountAsync());

        // SuperAdmin changes Quebec's code and rate on the Tax Rates screen.
        await db.ProvinceTaxRates.Where(t => t.ProvinceCode == "QC")
            .ExecuteUpdateAsync(u => u.SetProperty(t => t.ProvinceCode, "PQ").SetProperty(t => t.Rate, 0.15m));
        db.ChangeTracker.Clear();

        await TaxRateSeeder.SeedAsync(db);   // the next start-up
        db.ChangeTracker.Clear();

        Assert.Equal(0, await db.ProvinceTaxRates.CountAsync(t => t.ProvinceCode == "QC"));
        Assert.Equal(0.15m, await db.ProvinceTaxRates.Where(t => t.ProvinceCode == "PQ").Select(t => t.Rate).SingleAsync());
        Assert.Equal(13, await db.ProvinceTaxRates.CountAsync());
    }

    [Fact]
    public async Task An_empty_tax_rate_table_still_gets_every_province_and_territory()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await TaxRateSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        Assert.Equal(13, await db.ProvinceTaxRates.CountAsync(t => t.IsActive));
        Assert.Equal(0.13m, await db.ProvinceTaxRates.Where(t => t.ProvinceCode == "ON").Select(t => t.Rate).SingleAsync());
    }

    // ---------------------------------------------------------------- TODO 712 (3): package names in other capitals

    [Fact]
    public async Task A_shipped_package_stored_with_other_capitals_does_not_stop_the_start_up_step()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var silver = new BillingRule { PackageName = "iPro Silver", MonthlyPrice = 40m, AnnualPrice = 400m };
        db.Add(silver);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await PackageEntitlementSeeder.SeedAsync(db);   // threw KeyNotFoundException before
        db.ChangeTracker.Clear();

        // Found under its own spelling, not made again beside it.
        Assert.Equal(4, await db.BillingRules.CountAsync());
        Assert.Equal("iPro Silver", await db.BillingRules.Where(r => r.Id == silver.Id).Select(r => r.PackageName).SingleAsync());
        // Silver's feature rows are there, with Silver's values, and the steps after the feature table ran too.
        var contacts = await db.PackageFeatures.AsNoTracking()
            .SingleAsync(f => f.BillingRuleId == silver.Id && f.FeatureCode == PackageFeatureCodes.Contacts);
        Assert.Equal("500", contacts.LimitLabel);
        Assert.Equal(1, await db.PackageFeatures.CountAsync(f => f.BillingRuleId == silver.Id && f.FeatureCode == PackageFeatureCodes.AnnouncementBar));
        Assert.Equal(1, await db.PackageFeatures.CountAsync(f => f.BillingRuleId == silver.Id && f.FeatureCode == PackageFeatureCodes.PromotionalPopup));

        await PackageEntitlementSeeder.SeedAsync(db);   // and again at the next start
    }

    // ---------------------------------------------------------------- D01-18: the corrections run once

    [Fact]
    public async Task Google_calendar_sync_unticked_for_Broker_stays_unticked_at_the_next_start()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await PackageEntitlementSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        var broker = await db.BillingRules.AsNoTracking().SingleAsync(r => r.PackageName == "Broker Package");
        Assert.True(await db.PackageFeatures.Where(f => f.BillingRuleId == broker.Id && f.FeatureCode == PackageFeatureCodes.GoogleCalendarSync)
            .Select(f => f.IsIncluded).SingleAsync());

        // SuperAdmin -> Packages -> Broker: Google Calendar sync un-ticked.
        await db.PackageFeatures.Where(f => f.BillingRuleId == broker.Id && f.FeatureCode == PackageFeatureCodes.GoogleCalendarSync)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.IsIncluded, false));
        db.ChangeTracker.Clear();

        await PackageEntitlementSeeder.SeedAsync(db);   // the next start-up
        db.ChangeTracker.Clear();

        Assert.False(await db.PackageFeatures.Where(f => f.BillingRuleId == broker.Id && f.FeatureCode == PackageFeatureCodes.GoogleCalendarSync)
            .Select(f => f.IsIncluded).SingleAsync());
    }

    [Fact]
    public async Task A_support_limit_a_feature_name_and_an_SMS_tick_SuperAdmin_set_stay_at_the_next_start()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await PackageEntitlementSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();
        var silver = await db.BillingRules.AsNoTracking().SingleAsync(r => r.PackageName == "IPro Silver");

        await db.PackageFeatures.Where(f => f.BillingRuleId == silver.Id && f.FeatureCode == PackageFeatureCodes.SupportTraining)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.LimitLabel, "Email only"));
        await db.PackageFeatures.Where(f => f.FeatureCode == PackageFeatureCodes.EmailTracking)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.FeatureName, "Know who opened your email"));
        await db.PackageFeatures.Where(f => f.BillingRuleId == silver.Id && f.FeatureCode == PackageFeatureCodes.SmsReminder)
            .ExecuteUpdateAsync(u => u.SetProperty(f => f.IsIncluded, true));
        db.ChangeTracker.Clear();

        await PackageEntitlementSeeder.SeedAsync(db);   // the next start-up
        db.ChangeTracker.Clear();

        Assert.Equal("Email only", await db.PackageFeatures.Where(f => f.BillingRuleId == silver.Id && f.FeatureCode == PackageFeatureCodes.SupportTraining)
            .Select(f => f.LimitLabel).SingleAsync());
        Assert.All(await db.PackageFeatures.AsNoTracking().Where(f => f.FeatureCode == PackageFeatureCodes.EmailTracking).ToListAsync(),
            f => Assert.Equal("Know who opened your email", f.FeatureName));
        Assert.True(await db.PackageFeatures.Where(f => f.BillingRuleId == silver.Id && f.FeatureCode == PackageFeatureCodes.SmsReminder)
            .Select(f => f.IsIncluded).SingleAsync());
    }

    [Fact]
    public async Task Each_correction_is_recorded_once_and_a_withdrawn_feature_is_still_deleted_at_every_start()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        await PackageEntitlementSeeder.SeedAsync(db);
        await PackageEntitlementSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        var recorded = (await db.SeededItems.AsNoTracking().Where(s => s.Kind == SeedLedger.FixUps).Select(s => s.SeedKey).ToListAsync())
            .Where(k => k.StartsWith("entitlements.", StringComparison.Ordinal)).OrderBy(k => k, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "entitlements.feature-names", "entitlements.gcal-sync", "entitlements.sms", "entitlements.support-row" }, recorded);

        // The first start's rename reached the feature whose definition still carries the old wording.
        Assert.All(await db.PackageFeatures.AsNoTracking().Where(f => f.FeatureCode == PackageFeatureCodes.MultilingualEditor).ToListAsync(),
            f => Assert.Equal("Content in any language", f.FeatureName));

        var silver = await db.BillingRules.AsNoTracking().SingleAsync(r => r.PackageName == "IPro Silver");
        db.PackageFeatures.Add(new PackageFeature { BillingRuleId = silver.Id, FeatureCode = "mail_merge", FeatureName = "Mail merge", IsIncluded = true });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        await PackageEntitlementSeeder.SeedAsync(db);
        db.ChangeTracker.Clear();

        Assert.Equal(0, await db.PackageFeatures.CountAsync(f => f.FeatureCode == "mail_merge"));
    }

    private static string FindRepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(dir!, relative);
    }
}
