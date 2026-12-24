using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Web.Controllers;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 764 + 784 (decision 76, the owner 2026-12-23: "Approve the design"): a library of ready-made campaign series by
// profession, taken as a copy that is switched off; placeholders filled for each client; and a campaign that starts
// by itself a number of days before a client's date, for a date that comes once or every year.
public class CampaignLibrary764Tests
{
    // ---------------------------------------------------------------------------------------- the placeholders

    [Fact]
    public void A_placeholder_is_filled_for_the_client_and_a_missing_first_name_leaves_a_clean_greeting()
    {
        var adviser = new AgentUser { FirstName = "Sam", LastName = "Lee", CompanyName = "ABC & Co" };
        var day = new DateTime(2027, 3, 14);

        Assert.Equal("<p>Hello Ann,</p><p>Sam Lee<br>ABC &amp; Co</p><p>It is March 14, 2027.</p>",
            CampaignPlaceholders.Fill("<p>Hello [First name],</p><p>[Your name]<br>[Your business]</p><p>It is [Date].</p>", "Ann", adviser, day, html: true));

        // No first name on file: the placeholder goes with the space before it.
        Assert.Equal("<p>Hello,</p>", CampaignPlaceholders.Fill("<p>Hello [First name],</p>", "  ", adviser, null, html: true));
        // Enrolled by hand: there is no date, and the sentence still reads.
        Assert.Equal("Your renewal date is coming up.", CampaignPlaceholders.Fill("Your renewal date is [Date].", "Ann", adviser, null, html: false));
        // Any capitals, and the non-breaking space an editor may put between the words.
        Assert.Equal("Hi Ann from Sam Lee", CampaignPlaceholders.Fill("Hi [FIRST&nbsp;NAME] from [your\u00A0name]", "Ann", adviser, null, html: true));
        // No company name: the adviser's own name stands in.
        Assert.Equal("Sam Lee", CampaignPlaceholders.Fill("[Your business]", "Ann", new AgentUser { FirstName = "Sam", LastName = "Lee" }, null, html: false));
        // A client's name is encoded in a body and left as it is in a subject line.
        Assert.Equal("Hello &lt;b&gt;x&lt;/b&gt;", CampaignPlaceholders.Fill("Hello [First name]", "<b>x</b>", adviser, null, html: true));
        Assert.Equal("For O'Neil & Co", CampaignPlaceholders.Fill("For [First name]", "O'Neil & Co", adviser, null, html: false));
        // Text with nothing to fill comes back as it was, and other square brackets are left alone.
        Assert.Equal("See [1] below", CampaignPlaceholders.Fill("See [1] below", "Ann", adviser, day, html: true));
        Assert.True(CampaignPlaceholders.HasAny("Dear [first name]"));
        Assert.False(CampaignPlaceholders.HasAny("See [1] below"));
    }

    // -------------------------------------------------------------------------------------------- the library

    [Fact]
    public void The_library_holds_the_ten_approved_series_and_offers_each_profession_its_own()
    {
        Assert.Equal(10, CampaignLibrary.All.Count);
        Assert.Equal(CampaignLibrary.All.Count, CampaignLibrary.All.Select(s => s.Key).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(26, CampaignLibrary.All.Sum(s => s.EmailCount));

        string[] Keys(string? businessType) => CampaignLibrary.For(businessType).Select(s => s.Key).ToArray();
        var everyone = new[] { "welcome-new-client", "have-not-spoken", "thank-you-review", "anniversary" };
        Assert.Equal(everyone.Concat(new[] { "policy-renewal", "yearly-review" }), Keys(Professions.InsuranceFinancial));
        Assert.Equal(everyone.Concat(new[] { "tax-season-documents", "year-end-incorporated" }), Keys(Professions.Accountants));
        Assert.Equal(everyone.Concat(new[] { "mortgage-renewal" }), Keys(Professions.Mortgage));
        Assert.Equal(everyone.Concat(new[] { "seasonal-check-up" }), Keys("Generic"));
        Assert.Equal(Keys("Generic"), Keys(null));   // a business type nobody knows is treated as "other"

        var welcome = CampaignLibrary.Find("WELCOME-new-client")!;
        Assert.Equal(new[] { 0, 3, 14 }, welcome.Days);
        Assert.Equal(new[] { 0, 30, 60, 90 }, CampaignLibrary.Find("mortgage-renewal")!.Days);   // 120, 90, 60 and 30 days before
        Assert.Equal((ClientLifeEventType.PolicyRenewal, 120), (CampaignLibrary.Find("mortgage-renewal")!.StartsFrom!.Value, CampaignLibrary.Find("mortgage-renewal")!.DaysBefore));
        // An accountant's series speaks of a year-end, so the date kind carries that name on their screens.
        Assert.Equal("Year-end", BusinessWords.For(Professions.Accountants).RenewalName);
        Assert.Null(CampaignLibrary.Find("no-such-series"));
    }

    [Fact]
    public void Every_library_email_keeps_the_rules_the_texts_were_approved_under()
    {
        var known = CampaignPlaceholders.All.Select(p => p.Token).ToHashSet(StringComparer.Ordinal);
        // No rates, no promises, no advice, and nothing about the adviser that the adviser did not say.
        var forbidden = new Regex(@"%|\$|guarantee|promise|lowest|best rate|save you|savings|award|certified|expert|years of experience|our team|you should|we recommend|i recommend",
            RegexOptions.IgnoreCase);

        foreach (var series in CampaignLibrary.All)
        {
            Assert.InRange(series.Steps.Count, 1, 6);
            Assert.False(string.IsNullOrWhiteSpace(series.Name));
            Assert.False(string.IsNullOrWhiteSpace(series.Description));
            Assert.True(series.Key.Length <= 60 && Regex.IsMatch(series.Key, "^[a-z0-9-]+$"), series.Key);
            Assert.InRange(series.DaysBefore, 0, DripCampaign.MaxAutoStartDaysBefore);
            if (series.StartsFrom == null) Assert.Equal(0, series.DaysBefore);
            // A series that starts from a date ends before the date: the last email is not after it.
            if (series.StartsFrom != null && series.Key != "year-end-incorporated") Assert.True(series.Days[^1] <= series.DaysBefore, series.Key);

            foreach (var step in series.Steps)
            {
                var where = $"{series.Key}: {step.Subject}";
                Assert.True(step.DelayDays >= 0, where);
                Assert.InRange(step.Subject.Length, 5, 70);
                Assert.StartsWith("<p>Hello [First name],</p>", step.Html);
                Assert.EndsWith("<p>[Your name]<br>[Your business]</p>", step.Html);
                // What the sanitiser keeps is what was written: nothing in a library email is stripped on the way out.
                Assert.Equal(step.Html, HtmlContentSanitizer.Sanitize(step.Html));
                // The owner, 2026-12-23: no email invites a paper by ordinary email. Both wordings of an email that
                // asks for papers say so; the portal is named only to an adviser whose package has it.
                var portalHtml = step.HtmlFor(true);
                Assert.Equal(portalHtml, HtmlContentSanitizer.Sanitize(portalHtml));
                Assert.StartsWith("<p>Hello [First name],</p>", portalHtml);
                Assert.EndsWith("<p>[Your name]<br>[Your business]</p>", portalHtml);
                Assert.DoesNotContain("portal", step.Html, StringComparison.OrdinalIgnoreCase);
                foreach (var html in new[] { step.Html, portalHtml })
                {
                    Assert.DoesNotMatch(@"(?i)send (it|them|what you have|whatever)[^.]*\b(by|in) (a |an )?(reply|email)|by replying to this email", html);
                    Assert.DoesNotContain("{how}", html);
                    Assert.DoesNotContain("{again}", html);
                    Assert.DoesNotContain("{paper}", html);
                }
                // Accountants' emails that ask for papers, and the mortgage and insurance emails whose reader may
                // want to send one: each says not by email, and the portal wording names the document request.
                var asksOrMayGetPapers = series.Key is "tax-season-documents"
                    || (series.Key == "year-end-incorporated" && step.DelayDays > 0)
                    || (series.Key is "policy-renewal" or "yearly-review" && step.DelayDays == 0)
                    || (series.Key == "mortgage-renewal" && step.Subject is "Your mortgage renewal is coming up" or "Two months to your mortgage renewal");
                Assert.Equal(asksOrMayGetPapers, step.HtmlWithPortal != null);
                if (asksOrMayGetPapers)
                {
                    const string notByEmail = "do not (send these as email attachments|attach (them|it) to an email)";
                    Assert.Matches(notByEmail, step.Html);
                    Assert.Matches(notByEmail, portalHtml);
                    Assert.Contains("document request", portalHtml);
                    Assert.Contains("client portal", portalHtml);
                    Assert.DoesNotContain("document request", step.Html);
                }
                foreach (var text in new[] { step.Subject, step.Html, portalHtml })
                {
                    Assert.False(forbidden.IsMatch(text), where + " -> " + forbidden.Match(text).Value);
                    foreach (Match token in Regex.Matches(text, @"\[[^\]]*\]")) Assert.Contains(token.Value, known);
                    Assert.DoesNotMatch(@"[^\x00-\x7F]", text);
                }
                // [Date] only where there is a date to give, and always as "... is [Date]" so "coming up" reads too.
                if (step.Html.Contains(CampaignPlaceholders.Date))
                {
                    Assert.NotNull(series.StartsFrom);
                    Assert.Matches(@" is \[Date\]", step.Html);
                }
            }
        }
    }

    [Fact]
    public async Task Taking_a_series_makes_a_copy_that_is_switched_off_and_only_from_the_advisers_own_profession()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var adviserId = await SeedAdviserAsync(db, Professions.Mortgage);
        var controller = NewController(db, adviserId);

        Assert.IsType<RedirectToActionResult>(await controller.StartFromLibrary("mortgage-renewal"));
        var campaign = await db.DripCampaigns.AsNoTracking().Include(c => c.Steps).SingleAsync(c => c.AgentUserId == adviserId);
        Assert.False(campaign.IsActive);                 // nothing is sent by taking one
        Assert.False(campaign.AutoStartOn);              // and it does not start by itself until the adviser says so
        Assert.Equal(("mortgage-renewal", "Mortgage renewal coming up", ClientLifeEventType.PolicyRenewal, 120),
            (campaign.LibraryKey, campaign.Name, campaign.AutoStartEventType!.Value, campaign.AutoStartDaysBefore));
        var steps = campaign.Steps.OrderBy(s => s.SortOrder).ToList();
        Assert.Equal(new[] { 0, 30, 30, 30 }, steps.Select(s => s.DelayDays));
        // This adviser's package has the client portal, so the copy carries the wording that names the document request.
        Assert.Equal(CampaignLibrary.Find("mortgage-renewal")!.Steps.Select(s => s.HtmlFor(true)), steps.Select(s => s.HtmlBody));
        Assert.Contains(steps, s => s.HtmlBody.Contains("document request"));
        Assert.Empty(await db.DripCampaignEnrollments.AsNoTracking().ToListAsync());

        // An adviser without the client portal gets the other wording: the office, and no portal they do not have.
        var officeId = await SeedAdviserAsync(db, Professions.Mortgage);
        var noPortal = new Plan();
        noPortal.Without.Add(PackageFeatureCodes.ClientPortal);
        await NewController(db, officeId, noPortal).StartFromLibrary("mortgage-renewal");
        var officeSteps = (await db.DripCampaigns.AsNoTracking().Include(c => c.Steps).SingleAsync(c => c.AgentUserId == officeId)).Steps.OrderBy(s => s.SortOrder).ToList();
        Assert.Equal(CampaignLibrary.Find("mortgage-renewal")!.Steps.Select(s => s.Html), officeSteps.Select(s => s.HtmlBody));
        Assert.DoesNotContain(officeSteps, s => s.HtmlBody.Contains("portal", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(officeSteps, s => s.HtmlBody.Contains("do not attach it to an email"));

        // Another profession's series, and a key nobody has: refused, and nothing is made.
        await controller.StartFromLibrary("tax-season-documents");
        await controller.StartFromLibrary("nonsense");
        Assert.Equal(1, await db.DripCampaigns.AsNoTracking().CountAsync(c => c.AgentUserId == adviserId));

        // A series for everyone can be taken by anyone, and taken twice: each copy is its own campaign.
        await controller.StartFromLibrary("welcome-new-client");
        await controller.StartFromLibrary("welcome-new-client");
        Assert.Equal(2, await db.DripCampaigns.AsNoTracking().CountAsync(c => c.AgentUserId == adviserId && c.LibraryKey == "welcome-new-client" && !c.IsActive));
    }

    [Fact]
    public async Task A_campaign_email_carries_the_clients_name_the_advisers_and_the_date_it_started_from()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var adviserId = await SeedAdviserAsync(db, Professions.Mortgage);
        var campaign = new DripCampaign { AgentUserId = adviserId, Name = "Renewal", IsActive = true };
        campaign.Steps.Add(new DripCampaignStep
        {
            SortOrder = 10, DelayDays = 0, Subject = "[First name], your renewal with [Your business]",
            HtmlBody = "<p>Hello [First name],</p><p>Your mortgage renewal date is [Date].</p><p>[Your name]<br>[Your business]</p>"
        });
        db.Add(campaign);
        var ann = new Client { AgentUserId = adviserId, FirstName = "Ann", LastName = "Arbour", Email = "ann764@example.com" };
        var nameless = new Client { AgentUserId = adviserId, FirstName = "", LastName = "", Email = "nameless764@example.com" };
        db.AddRange(ann, nameless);
        await db.SaveChangesAsync();
        DripCampaignEnrollment Enrol(Client client, DateTime? date) => new()
        {
            AgentUserId = adviserId, DripCampaignId = campaign.Id, ClientId = client.Id, Status = DripCampaignEnrollmentStatus.Active,
            StartedAt = DateTime.UtcNow, NextSendAt = DateTime.UtcNow.AddMinutes(-1), UnsubscribeToken = Guid.NewGuid().ToString("N"), EventDate = date
        };
        var forAnn = Enrol(ann, new DateTime(2027, 6, 1));
        var forNameless = Enrol(nameless, null);
        db.AddRange(forAnn, forNameless);
        await db.SaveChangesAsync();

        var email = new Recorder();
        var dispatcher = new NewsLetterDispatcher(new UnitOfWork(db), db, email, new ConfigurationBuilder().AddInMemoryCollection().Build(), NullLogger<NewsLetterDispatcher>.Instance);
        Assert.True((await dispatcher.DispatchDripStepAsync(campaign.Id, 0, ann.Email, "Ann Arbour", forAnn.UnsubscribeToken, forAnn.Id))!.Success);
        Assert.True((await dispatcher.DispatchDripStepAsync(campaign.Id, 0, nameless.Email, nameless.Email, forNameless.UnsubscribeToken, forNameless.Id))!.Success);

        var toAnn = email.Sent.Single(s => s.To == ann.Email);
        Assert.Contains("Ann, your renewal with Reid Mortgages", toAnn.Subject);
        Assert.Contains("<p>Hello Ann,</p><p>Your mortgage renewal date is June 1, 2027.</p><p>Morgan Reid<br>Reid Mortgages</p>", toAnn.Html);
        Assert.Contains("Hello Ann,", toAnn.Text);

        var toNameless = email.Sent.Single(s => s.To == nameless.Email);
        Assert.Contains("<p>Hello,</p><p>Your mortgage renewal date is coming up.</p>", toNameless.Html);
        Assert.DoesNotContain("[", toNameless.Subject + toNameless.Html.Split("Unsubscribe")[0]);
    }

    // --------------------------------------------------------------------------- starting from a client's date

    [Fact]
    public void A_date_comes_every_year_or_once_and_a_campaign_starts_on_its_day_or_just_after()
    {
        var today = new DateTime(2027, 3, 1);
        Assert.Equal(new DateTime(2027, 6, 15), ClientLifeEvent.ComingOccurrence(new DateTime(2019, 6, 15), true, today));
        Assert.Equal(new DateTime(2028, 2, 10), ClientLifeEvent.ComingOccurrence(new DateTime(2019, 2, 10), true, today));
        Assert.Equal(today, ClientLifeEvent.ComingOccurrence(new DateTime(2019, 3, 1), true, today));
        Assert.Equal(new DateTime(2027, 2, 28), ClientLifeEvent.ComingOccurrence(new DateTime(2024, 2, 29), true, new DateTime(2027, 1, 5)));
        Assert.Equal(new DateTime(2029, 6, 15), ClientLifeEvent.ComingOccurrence(new DateTime(2029, 6, 15), false, today));
        Assert.Null(ClientLifeEvent.ComingOccurrence(new DateTime(2026, 6, 15), false, today));   // once, and gone

        var renewal = new DateTime(2027, 6, 29);   // 120 days after March 1
        Assert.True(CampaignAutoStartJob.StartsNow(renewal, 120, today));
        Assert.True(CampaignAutoStartJob.StartsNow(renewal, 120, today.AddDays(CampaignAutoStartJob.CatchUpDays)));    // a missed run is caught up
        Assert.False(CampaignAutoStartJob.StartsNow(renewal, 120, today.AddDays(CampaignAutoStartJob.CatchUpDays + 1))); // too late: it would open out of step
        Assert.False(CampaignAutoStartJob.StartsNow(renewal, 120, today.AddDays(-1)));                                   // not yet
        Assert.True(CampaignAutoStartJob.StartsNow(today, 0, today));                                                    // "on the day"
        Assert.False(CampaignAutoStartJob.StartsNow(today.AddDays(-1), 0, today));

        // The adviser's reminder for a date that comes once: inside its window, up to the day, and never after it.
        var once = new DateTime(2027, 3, 5);
        Assert.True(ClientLifeEventReminderJob.IsDue(once, 7, null, today, repeatsYearly: false));
        Assert.False(ClientLifeEventReminderJob.IsDue(once, 7, 2027, today, repeatsYearly: false));
        Assert.False(ClientLifeEventReminderJob.IsDue(once, 7, null, once.AddDays(1), repeatsYearly: false));
        Assert.False(ClientLifeEventReminderJob.IsDue(new DateTime(2026, 3, 5), 7, null, today, repeatsYearly: false));
        Assert.True(ClientLifeEventReminderJob.IsDue(new DateTime(2026, 3, 5), 7, null, today, repeatsYearly: true));   // every year: as before
    }

    [Fact]
    public async Task A_campaign_switched_on_adds_the_client_whose_date_is_that_many_days_away_once_and_nobody_else()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var adviserId = await SeedAdviserAsync(db, Professions.Mortgage);
        var otherAdviserId = await SeedAdviserAsync(db, Professions.Mortgage);
        var now = new DateTime(2027, 3, 1, 13, 20, 0, DateTimeKind.Utc);
        var today = now.Date;

        var campaign = new DripCampaign
        {
            AgentUserId = adviserId, Name = "Mortgage renewal coming up", IsActive = true,
            AutoStartEventType = ClientLifeEventType.PolicyRenewal, AutoStartDaysBefore = 120, AutoStartOn = true
        };
        campaign.Steps.Add(new DripCampaignStep { SortOrder = 10, DelayDays = 0, Subject = "Step 1", HtmlBody = "<p>Hello [First name],</p>" });
        db.Add(campaign);
        await db.SaveChangesAsync();

        async Task<Client> ClientWithDateAsync(string name, int adviser, DateTime date, ClientLifeEventType type = ClientLifeEventType.PolicyRenewal,
            bool yearly = false, bool active = true, string? email = null, bool optedOut = false)
        {
            var client = new Client { AgentUserId = adviser, FirstName = name, LastName = "T764", Email = email ?? $"{name.ToLowerInvariant()}764@example.com", EmailOptOutAt = optedOut ? DateTime.UtcNow : null };
            db.Add(client);
            await db.SaveChangesAsync();
            db.Add(new ClientLifeEvent { ClientId = client.Id, EventType = type, Label = "Mortgage Renewal", EventDate = date, RepeatsYearly = yearly, IsActive = active });
            await db.SaveChangesAsync();
            return client;
        }

        var due = await ClientWithDateAsync("Due", adviserId, today.AddDays(120));
        var yearly = await ClientWithDateAsync("Yearly", adviserId, today.AddDays(120).AddYears(-3), yearly: true);
        var late = await ClientWithDateAsync("Late", adviserId, today.AddDays(118));           // start day fell two days ago: caught up
        await ClientWithDateAsync("Soon", adviserId, today.AddDays(20));                        // closer than 120 days: not added
        await ClientWithDateAsync("Far", adviserId, today.AddDays(200));                        // not yet
        await ClientWithDateAsync("Gone", adviserId, today.AddDays(120).AddYears(-1));          // a once-only date in the past
        await ClientWithDateAsync("Anniv", adviserId, today.AddDays(120), ClientLifeEventType.Anniversary);
        await ClientWithDateAsync("Inactive", adviserId, today.AddDays(120), active: false);
        await ClientWithDateAsync("NoEmail", adviserId, today.AddDays(120), email: "");
        await ClientWithDateAsync("OptedOut", adviserId, today.AddDays(120), optedOut: true);
        await ClientWithDateAsync("Theirs", otherAdviserId, today.AddDays(120));               // another adviser's client

        var plan = new Plan();
        CampaignAutoStartJob Job() => new(db, plan, new EmailConsentService(db, new ConfigurationBuilder().AddInMemoryCollection().Build(),
            NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>()), NullLogger<CampaignAutoStartJob>.Instance);

        // A package without client dates (or without campaigns): nothing is written.
        plan.Without.Add(PackageFeatureCodes.LifeEventReminders);
        Assert.Equal(0, await Job().RunForDayAsync(now));
        plan.Without.Clear();

        Assert.Equal(3, await Job().RunForDayAsync(now));
        var added = await db.DripCampaignEnrollments.AsNoTracking().Where(e => e.DripCampaignId == campaign.Id).ToListAsync();
        Assert.Equal(new[] { due.Id, late.Id, yearly.Id }.OrderBy(i => i), added.Select(e => e.ClientId).OrderBy(i => i));
        Assert.All(added, e => Assert.Equal((adviserId, DripCampaignEnrollmentStatus.Active, 0, now), (e.AgentUserId, e.Status, e.NextStepIndex, e.NextSendAt)));
        Assert.All(added, e => Assert.False(string.IsNullOrEmpty(e.UnsubscribeToken)));
        Assert.Equal(today.AddDays(120), added.Single(e => e.ClientId == due.Id).EventDate);
        Assert.Equal(today.AddDays(120), added.Single(e => e.ClientId == yearly.Id).EventDate);   // this year's occurrence
        Assert.Equal(today.AddDays(118), added.Single(e => e.ClientId == late.Id).EventDate);
        Assert.All(added, e => Assert.NotNull(e.ClientLifeEventId));

        // The next mornings: nobody twice, even once the series has finished for them.
        Assert.Equal(0, await Job().RunForDayAsync(now.AddDays(1)));
        await db.DripCampaignEnrollments.Where(e => e.DripCampaignId == campaign.Id).ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, DripCampaignEnrollmentStatus.Completed));
        Assert.Equal(0, await Job().RunForDayAsync(now.AddDays(2)));

        // Next year the yearly date comes round again and starts the series again; the once-only one does not.
        Assert.Equal(1, await Job().RunForDayAsync(now.AddYears(1)));
        Assert.Equal(2, await db.DripCampaignEnrollments.AsNoTracking().CountAsync(e => e.DripCampaignId == campaign.Id && e.ClientId == yearly.Id));

        // Switched off, or paused: nobody is added.
        var mine = await db.DripCampaigns.SingleAsync(c => c.Id == campaign.Id);
        await ClientWithDateAsync("Later", adviserId, today.AddDays(130));
        mine.AutoStartOn = false;
        await db.SaveChangesAsync();
        Assert.Equal(0, await Job().RunForDayAsync(now.AddDays(10)));
        mine.AutoStartOn = true;
        mine.IsActive = false;
        await db.SaveChangesAsync();
        Assert.Equal(0, await Job().RunForDayAsync(now.AddDays(10)));
        mine.IsActive = true;
        await db.SaveChangesAsync();
        Assert.Equal(1, await Job().RunForDayAsync(now.AddDays(10)));
    }

    [Fact]
    public async Task The_adviser_sets_the_start_from_a_date_and_a_package_without_client_dates_cannot()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var adviserId = await SeedAdviserAsync(db, Professions.InsuranceFinancial);
        var otherAdviserId = await SeedAdviserAsync(db, Professions.InsuranceFinancial);
        var campaign = new DripCampaign { AgentUserId = adviserId, Name = "Mine", IsActive = true };
        var theirs = new DripCampaign { AgentUserId = otherAdviserId, Name = "Theirs", IsActive = true };
        db.AddRange(campaign, theirs);
        await db.SaveChangesAsync();

        var plan = new Plan();
        await NewController(db, adviserId, plan).SetAutoStart(campaign.Id, (int)ClientLifeEventType.PolicyRenewal, 9999, on: true);
        var row = await db.DripCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaign.Id);
        Assert.Equal((ClientLifeEventType.PolicyRenewal, DripCampaign.MaxAutoStartDaysBefore, true), (row.AutoStartEventType!.Value, row.AutoStartDaysBefore, row.AutoStartOn));

        // "None" clears it, whatever else was posted; "Other" dates never start a campaign.
        await NewController(db, adviserId, plan).SetAutoStart(campaign.Id, (int)ClientLifeEventType.Other, 30, on: true);
        row = await db.DripCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaign.Id);
        Assert.Equal((null, 0, false), ((ClientLifeEventType?)row.AutoStartEventType, row.AutoStartDaysBefore, row.AutoStartOn));

        // Another adviser's campaign is not found.
        Assert.IsType<NotFoundResult>(await NewController(db, adviserId, plan).SetAutoStart(theirs.Id, (int)ClientLifeEventType.Anniversary, 0, on: true));
        Assert.False((await db.DripCampaigns.AsNoTracking().SingleAsync(c => c.Id == theirs.Id)).AutoStartOn);

        // A package without client dates: refused, nothing saved.
        plan.Without.Add(PackageFeatureCodes.LifeEventReminders);
        await NewController(db, adviserId, plan).SetAutoStart(campaign.Id, (int)ClientLifeEventType.Anniversary, 0, on: true);
        Assert.False((await db.DripCampaigns.AsNoTracking().SingleAsync(c => c.Id == campaign.Id)).AutoStartOn);
    }

    // ------------------------------------------------------------------------------------------- the screens

    [Fact]
    public async Task The_campaigns_screen_offers_the_series_and_a_campaigns_page_says_who_is_coming_up()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var adviserId = await SeedAdviserAsync(db, Professions.Mortgage);
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, adviserId.ToString()) }, "test"));

        var index = await Accessibility.PortalScreens637Tests.RenderAsync("~/Views/Campaigns/Index.cshtml", "/portal/Campaigns",
            new CampaignIndexViewModel { Library = CampaignLibrary.For(Professions.Mortgage), Words = BusinessWords.For(Professions.Mortgage), DatesIncluded = true },
            new Dictionary<string, object?>(), user: user, database: testDb);
        Assert.Contains("Start from a ready-made series", index);
        Assert.Contains("Mortgage renewal coming up", index);
        Assert.Contains("Can start by itself 120 days before a client's Renewal date", index);
        Assert.Contains("Starts when you add a client", index);
        Assert.Contains("Email 2, day 3", index);
        Assert.Contains("name=\"key\" value=\"mortgage-renewal\"", index);
        Assert.DoesNotContain("Tax season", index);                      // another profession's series
        Assert.Contains("<code>[First name]</code>", index);
        Assert.DoesNotContain("your package does not include", index);

        var campaign = new DripCampaign
        {
            Id = 5, AgentUserId = adviserId, Name = "Mortgage renewal coming up", IsActive = false, LibraryKey = "mortgage-renewal",
            AutoStartEventType = ClientLifeEventType.PolicyRenewal, AutoStartDaysBefore = 120, AutoStartOn = false
        };
        var model = new CampaignDetailsViewModel
        {
            Campaign = campaign, Words = BusinessWords.For(Professions.Mortgage), DatesIncluded = true, TooCloseCount = 2, ComingStartCount = 9,
            ComingStarts = new List<CampaignComingStart> { new(7, "Ann Arbour", new DateTime(2027, 3, 4), new DateTime(2027, 7, 2)) }
        };
        async Task<string> DetailsAsync() => await Accessibility.PortalScreens637Tests.RenderAsync("~/Views/Campaigns/Details.cshtml", "/portal/Campaigns/Details/5",
            model, new Dictionary<string, object?>(), user: user, database: testDb);

        var off = await DetailsAsync();
        Assert.Contains("your own copy of a ready-made series", off);
        Assert.Contains("Start by itself from a client's date", off);
        Assert.Contains("Off. Nobody is added by itself.", off);
        Assert.Contains("Would be added, if this were on", off);
        Assert.Contains("Ann Arbour</a>: added Mar 4, for Jul 2, 2027", off);
        Assert.Contains("and 8 more in the next 60 days", off);
        Assert.Contains("2 clients have this date closer than 120 days away", off);
        Assert.Contains("<code>[First name]</code>", off);

        campaign.IsActive = true;
        campaign.AutoStartOn = true;
        var on = await DetailsAsync();
        Assert.DoesNotContain("your own copy of a ready-made series", on);
        Assert.Contains("On. Each morning iPro adds the clients whose Renewal date is 120 days away.", on);
        Assert.Contains("Coming up", on);

        // A package without client dates: the card says so and offers no form.
        model.DatesIncluded = false;
        model.DatesUpgradeMessage = "Client dates are part of Platinum.";
        var without = await DetailsAsync();
        Assert.Contains("Client dates are part of Platinum.", without);
        Assert.DoesNotContain("name=\"daysBefore\"", without);
    }

    [Fact]
    public void The_morning_run_is_registered_and_the_client_page_asks_whether_a_date_comes_once()
    {
        var root = Path.Combine(Accessibility.PublicSitePages.RepoRoot(), "src");
        var program = File.ReadAllText(Path.Combine(root, "IPRO.Web", "Program.cs"));
        Assert.Contains("RecurringJob.AddOrUpdate<CampaignAutoStartJob>(\"campaign-auto-start\", job => job.RunAsync(), \"20 13 * * *\");", program);

        var clientPage = File.ReadAllText(Path.Combine(root, "IPRO.Web", "Views", "Clients", "Details.cshtml"));
        Assert.Contains("name=\"repeatsYearly\"", clientPage);
        Assert.Contains("<option value=\"false\" selected=\"@onceByDefault\">Once</option>", clientPage);

        var repair = File.ReadAllText(Path.Combine(root, "IPRO.DataAccess", "StartupSchemaRepair.cs"));
        foreach (var column in new[] { "`LibraryKey`", "`AutoStartEventType`", "`AutoStartDaysBefore`", "`AutoStartOn`", "`ClientLifeEventId`", "`EventDate` datetime(6) NULL", "`ComesOnce` tinyint(1) NOT NULL DEFAULT FALSE" })
            Assert.Contains("ADD COLUMN " + column, repair);
    }

    // ------------------------------------------------------------------------------------------- plumbing

    private static async Task<int> SeedAdviserAsync(IPRODbContext db, string businessType)
    {
        var rule = new BillingRule { PackageName = ($"T764-{Guid.NewGuid():N}")[..20], MonthlyPrice = 40m, IsActive = true };
        db.Add(rule);
        await db.SaveChangesAsync();
        var adviser = new AgentUser
        {
            UserName = ($"t764-{Guid.NewGuid():N}")[..20], Email = $"t764-{Guid.NewGuid():N}"[..14] + "@example.test",
            FirstName = "Morgan", LastName = "Reid", CompanyName = "Reid Mortgages", BusinessType = businessType,
            DomainName = ($"t764-{Guid.NewGuid():N}")[..24], CompanyAddress = "123 Main Street", City = "Toronto",
            Province = "Ontario", PostalCode = "M5V 1A1", Country = "Canada", TimeZone = "America/Toronto",
            PackageId = rule.Id, IsActive = true, TrialEndsAt = DateTime.UtcNow.AddDays(30)
        };
        db.Add(adviser);
        await db.SaveChangesAsync();
        return adviser.Id;
    }

    private static CampaignsController NewController(IPRODbContext db, int adviserId, Plan? plan = null)
    {
        var controller = new CampaignsController(db, plan ?? new Plan(), null!, null!);
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, adviserId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(context, new NoTempData());
        return controller;
    }

    private sealed class Plan : IPackageEntitlementService
    {
        public HashSet<string> Without { get; } = new();
        public Task<PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = !Without.Contains(featureCode) });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(!Without.Contains(featureCode));
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(id => id, _ => !Without.Contains(featureCode)));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    private sealed class NoTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }

    private sealed class Recorder : IEmailService
    {
        public List<(string To, string Subject, string Html, string? Text)> Sent { get; } = new();

        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            Sent.Add((toEmail, subject, htmlBody, textBody));
            return Task.FromResult(EmailSendResult.Sent($"msg-{Sent.Count}"));
        }

        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;

        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);

        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }
}
