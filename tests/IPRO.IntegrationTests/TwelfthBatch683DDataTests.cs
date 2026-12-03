using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.IntegrationTests.Accessibility;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 683, batch 12, group D, against MySQL: what is stored and what is enrolled. (The rules, the lists and the
// pages are in TwelfthBatch683DTests.)
//
//   L01-03   the one-time correction of stored countries; what the client forms store; the client's page; a
//            recurring invoice made with nobody looking.
//   W05-08   Enroll Group: the subscribers by default, the others when the adviser includes them, and never
//            someone who opted out of all email.
public class TwelfthBatch683DDataTests
{
    // ================================================================ L01-03: the stored rows, corrected once

    // A country as it may be stored; whether the tax rule reads it as Canada (ClientCountries.MeansCanada); and
    // whether the start-up step rewrites it to "Canada". The step is NARROWER than the rule, on the owner's word:
    // only Canada in any capitals, CAN and CDN (spaces around, full stops at the end). "CA" stays as typed (an
    // adviser may have meant California, and the text prints on documents) and so does "<something>, Canada"
    // ("Ontario, Canada" on a record with no province is the only place that says Ontario).
    private static readonly (string Stored, bool Reads, bool Corrected)[] Spellings =
    {
        // Rewritten.
        ("CAN", true, true), ("can", true, true), ("CAN.", true, true), ("cdn.", true, true), ("Cdn", true, true), ("CDN", true, true),
        (" canada ", true, true), ("CANADA", true, true), ("cAnAdA", true, true), ("canada..", true, true), ("Canada..", true, true), ("Canada .", true, true),
        // Read as Canada by the rule, and left as typed by the step: already right, the CA forms, the comma forms.
        ("Canada", true, false),
        ("CA", true, false), ("ca", true, false), ("Ca.", true, false),
        ("Ontario, Canada", true, false), ("Toronto, ON, Canada.", true, false), ("Ontario,Canada", true, false), ("Ontario , CANADA", true, false), (", Canada", true, false),
        // Not Canada to the rule, and left as typed.
        ("Canada, Ontario", false, false), ("Kanada", false, false), ("France", false, false), ("", false, false), ("C.A.N.", false, false),
        ("Cana", false, false), ("Canadian", false, false), ("Canada Inc", false, false), ("CAN, USA", false, false), ("Ontario, CA", false, false),
        ("USA", false, false), ("United States", false, false), ("Other", false, false),
    };

    private static readonly DateTime Stamp = new(2026, 11, 20, 15, 30, 0, DateTimeKind.Utc);

    private static bool IsCaForm(string stored) => string.Equals(stored.Trim().TrimEnd('.').Trim(), "CA", StringComparison.OrdinalIgnoreCase);

    [Fact]
    public async Task The_start_up_step_stores_Canada_for_Canada_CAN_and_CDN_and_leaves_CA_the_comma_forms_and_every_other_value_as_typed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "country12", "country12@example.com");
        var otherAgent = await Lock583.SeedAgentAsync(testDb, "country12b", "country12b@example.com");
        await using (var db = testDb.CreateContext())
        {
            for (var i = 0; i < Spellings.Length; i++)
            {
                db.Clients.Add(new Client
                {
                    AgentUserId = agentId, FirstName = "Row", LastName = i.ToString(CultureInfo.InvariantCulture), Email = $"row{i}@example.test",
                    Province = string.Empty, Country = Spellings[i].Stored, CreatedAt = Stamp, UpdatedAt = Stamp
                });
            }
            db.Clients.Add(new Client { AgentUserId = otherAgent, FirstName = "Other", LastName = "Adviser", Email = "other@example.test", Country = "cdn", CreatedAt = Stamp, UpdatedAt = Stamp });
            await db.SaveChangesAsync();
        }

        // What is true of the rule and the step, spelling by spelling:
        foreach (var (stored, reads, corrected) in Spellings)
        {
            // the table says of each spelling what the rule says;
            Assert.True(reads == ClientCountries.MeansCanada(stored), $"\"{stored}\": MeansCanada says {ClientCountries.MeansCanada(stored)}");
            // every row the step rewrites is one the rule reads as Canada (it never makes Canada of anything else);
            Assert.True(!corrected || reads, $"\"{stored}\": rewritten but not read as Canada");
            // and the rows the rule reads as Canada that the step leaves are exactly: "Canada" itself, the CA forms, the comma forms.
            var leftOnPurpose = stored == "Canada" || IsCaForm(stored) || stored.Contains(',');
            Assert.True(!reads || corrected != leftOnPurpose, $"\"{stored}\": read as Canada, so it is rewritten unless it is Canada already, a CA form or a comma form");
        }

        int changed;
        Dictionary<string, DateTime> updatedBefore;
        await using (var db = testDb.CreateContext())
        {
            updatedBefore = await db.Clients.AsNoTracking().Where(c => c.AgentUserId == agentId).ToDictionaryAsync(c => c.Email, c => c.UpdatedAt);
            changed = await StartupSchemaRepair.CorrectClientCountriesThatMeanCanadaAsync(db);
        }

        // The statement changed exactly the rows the table marks, and another adviser's "cdn".
        Assert.Equal(Spellings.Count(s => s.Corrected) + 1, changed);
        await using (var db = testDb.CreateContext())
        {
            var rows = await db.Clients.AsNoTracking().Where(c => c.AgentUserId == agentId).ToListAsync();
            Assert.Equal(Spellings.Length, rows.Count);
            for (var i = 0; i < Spellings.Length; i++)
            {
                var row = rows.Single(c => c.Email == $"row{i}@example.test");
                var (stored, _, corrected) = Spellings[i];
                var expected = corrected ? "Canada" : stored;
                // Compared letter for letter: "CANADA" and " canada " come out as "Canada"; "CA", "Ontario, Canada" and "Kanada" as they were.
                Assert.True(string.Equals(expected, row.Country, StringComparison.Ordinal), $"\"{stored}\" is stored as \"{row.Country}\", expected \"{expected}\"");
                Assert.Equal(string.Empty, row.Province);                       // the step never touches the province
                Assert.Equal(updatedBefore[row.Email], row.UpdatedAt);          // the adviser changed nothing
            }
            Assert.Equal("Canada", (await db.Clients.AsNoTracking().SingleAsync(c => c.AgentUserId == otherAgent)).Country);
        }

        // A second start: nothing left to correct, nothing changed.
        await using (var db = testDb.CreateContext())
        {
            Assert.Equal(0, await StartupSchemaRepair.CorrectClientCountriesThatMeanCanadaAsync(db));
            var again = await db.Clients.AsNoTracking().Where(c => c.AgentUserId == agentId).ToListAsync();
            for (var i = 0; i < Spellings.Length; i++)
                Assert.True(string.Equals(Spellings[i].Corrected ? "Canada" : Spellings[i].Stored, again.Single(c => c.Email == $"row{i}@example.test").Country, StringComparison.Ordinal));
        }

        // The rows the step leaves are still read as Canada by the rule: "CA" and "Ontario, Canada" are taxed as before.
        Assert.True(ClientCountries.MeansCanada("CA"));
        Assert.True(ClientCountries.MeansCanada("Ontario, Canada"));
    }

    // ================================================================ L01-03: what the forms store

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static ClaimsPrincipal Adviser(int agentId) => Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString(CultureInfo.InvariantCulture)));

    // As PostedFields588Tests builds it.
    private static ClientsController Clients(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ClientsController(new ClientService(new UnitOfWork(db), db), null!, new UnitOfWork(db), db, new Lock583.GrantAll(), null!, null!, null!,
                new EphemeralDataProtectionProvider(), Lock583.Config, Consent(db)),
            Adviser(agentId));

    private static async Task<string> StoredCountryAsync(TestDatabase testDb, int agentId, string email)
    {
        await using var db = testDb.CreateContext();
        return (await db.Clients.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId && c.Email == email)).Country;
    }

    [Fact]
    public async Task The_client_forms_store_Canada_for_a_spelling_that_means_it_and_do_not_lose_a_country_that_is_not_on_the_list()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "forms12", "forms12@example.com");

        // Add Client. (A browser posts a list entry or the as-typed value; a crafted post can send anything.)
        foreach (var (email, posted, stored) in new[]
        {
            ("cdn@example.test", "cdn.", "Canada"),                             // before: stored as "cdn." and every invoice untaxed
            ("comma@example.test", " Ontario, Canada ", "Canada"),
            ("canada@example.test", "Canada", "Canada"),
            ("france@example.test", "France", "France"),
            ("kanada@example.test", " Kanada ", "Kanada"),                      // unclear: kept as typed, trimmed as before
            ("none@example.test", "", "Canada"),                                // nothing chosen: Canada, as before
        })
        {
            await using (var db = testDb.CreateContext())
            {
                var model = new Client { FirstName = "New", LastName = "Client", Email = email, Province = "ON", Country = posted };
                Assert.IsType<RedirectToActionResult>(await Clients(db, agentId).Create(model, Array.Empty<int>()));
            }
            Assert.True(string.Equals(stored, await StoredCountryAsync(testDb, agentId, email), StringComparison.Ordinal), $"\"{posted}\" was stored as \"{await StoredCountryAsync(testDb, agentId, email)}\"");
        }

        // Edit Client: a client saved before the list existed, with a country that is not on it.
        int clientId;
        await using (var db = testDb.CreateContext())
        {
            var old = new Client { AgentUserId = agentId, FirstName = "Old", LastName = "Record", Email = "old@example.test", Province = "ON", Country = "Kanada" };
            db.Clients.Add(old);
            await db.SaveChangesAsync();
            clientId = old.Id;
        }
        async Task EditAsync(string country)
        {
            await using var db = testDb.CreateContext();
            var model = new Client { Id = clientId, FirstName = "Old", LastName = "Record", Email = "old@example.test", Province = "ON", Country = country };
            Assert.IsType<RedirectToActionResult>(await Clients(db, agentId).Edit(model, Array.Empty<int>()));
        }

        // The page opens with the stored value, and saving it untouched (the as-typed option posts it back) keeps it.
        await using (var db = testDb.CreateContext())
        {
            var view = Assert.IsType<ViewResult>(await Clients(db, agentId).Edit(clientId));
            Assert.Equal("Kanada", Assert.IsType<Client>(view.Model).Country);
        }
        await EditAsync("Kanada");
        Assert.Equal("Kanada", await StoredCountryAsync(testDb, agentId, "old@example.test"));
        // A spelling that means Canada is stored as Canada; a country from the list as it is.
        await EditAsync("CAN");
        Assert.Equal("Canada", await StoredCountryAsync(testDb, agentId, "old@example.test"));
        await EditAsync("United States");
        Assert.Equal("United States", await StoredCountryAsync(testDb, agentId, "old@example.test"));
    }

    private static async Task<(string Country, string Province)> StoredPlaceAsync(TestDatabase testDb, int agentId, string email)
    {
        await using var db = testDb.CreateContext();
        var client = await db.Clients.AsNoTracking().SingleAsync(c => c.AgentUserId == agentId && c.Email == email);
        return (client.Country, client.Province);
    }

    // The review of 2026-12-01: "Ontario, Canada" is stored as "Canada". On a record with no province those words
    // were the only place that said Ontario, and the tax then fell to the ADVISER's own province.
    [Fact]
    public async Task A_country_that_names_a_province_keeps_it_when_the_record_has_none_and_never_changes_one_that_is_there()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "province12", "province12@example.com");

        // Add Client.
        foreach (var (email, province, country, expected) in new[]
        {
            ("hal@example.test", "", "Ontario, Canada", ("Canada", "ON")),          // before: Canada with no province
            ("ivy@example.test", " ", " quebec , canada. ", ("Canada", "QC")),
            ("jon@example.test", "", "Toronto, Canada", ("Canada", "")),            // a city is not a province: nothing is guessed
            ("kay@example.test", "AB", "Ontario, Canada", ("Canada", "AB")),        // a province that was given is never changed
            ("max@example.test", "", "CAN", ("Canada", "")),
            ("fra@example.test", "", "Ontario, France", ("Ontario, France", "")),   // not Canada: nothing is read from it
        })
        {
            await using (var db = testDb.CreateContext())
            {
                var model = new Client { FirstName = "New", LastName = "Client", Email = email, Province = province, Country = country };
                Assert.IsType<RedirectToActionResult>(await Clients(db, agentId).Create(model, Array.Empty<int>()));
            }
            Assert.Equal(expected, await StoredPlaceAsync(testDb, agentId, email));
        }

        // Edit Client, for rows as the start-up step leaves them: "Ontario, Canada" is NOT rewritten there, so the
        // adviser's next save is where it becomes "Canada". The Country list shows such a row as Canada and posts
        // "Canada", so the province is read from the STORED country.
        async Task<int> OldRecordAsync(string email, string country, string province)
        {
            await using var db = testDb.CreateContext();
            var old = new Client { AgentUserId = agentId, FirstName = "Old", LastName = "Record", Email = email, Province = province, Country = country };
            db.Clients.Add(old);
            await db.SaveChangesAsync();
            return old.Id;
        }
        async Task SaveAsync(int clientId, string email, string country, string province)
        {
            await using var db = testDb.CreateContext();
            var model = new Client { Id = clientId, FirstName = "Old", LastName = "Record", Email = email, Province = province, Country = country };
            Assert.IsType<RedirectToActionResult>(await Clients(db, agentId).Edit(model, Array.Empty<int>()));
        }

        // Saved untouched: Canada, and the province the stored country named.
        var untouched = await OldRecordAsync("old1@example.test", "Ontario, Canada", "");
        await using (var db = testDb.CreateContext())
        {
            // Opening the page changes nothing.
            var opened = Assert.IsType<Client>(Assert.IsType<ViewResult>(await Clients(db, agentId).Edit(untouched)).Model);
            Assert.Equal(("Ontario, Canada", ""), (opened.Country, opened.Province));
        }
        Assert.Equal(("Ontario, Canada", ""), await StoredPlaceAsync(testDb, agentId, "old1@example.test"));
        await SaveAsync(untouched, "old1@example.test", "Canada", "");
        Assert.Equal(("Canada", "ON"), await StoredPlaceAsync(testDb, agentId, "old1@example.test"));
        // And saved again: it stays.
        await SaveAsync(untouched, "old1@example.test", "Canada", "ON");
        Assert.Equal(("Canada", "ON"), await StoredPlaceAsync(testDb, agentId, "old1@example.test"));

        // The adviser chose a province on the page: theirs is kept.
        var chosen = await OldRecordAsync("old2@example.test", "Ontario, Canada", "");
        await SaveAsync(chosen, "old2@example.test", "Canada", "BC");
        Assert.Equal(("Canada", "BC"), await StoredPlaceAsync(testDb, agentId, "old2@example.test"));

        // The adviser chose another country: nothing is filled in.
        var moved = await OldRecordAsync("old3@example.test", "Ontario, Canada", "");
        await SaveAsync(moved, "old3@example.test", "France", "");
        Assert.Equal(("France", ""), await StoredPlaceAsync(testDb, agentId, "old3@example.test"));

        // A stored country that names no province: Canada, and no province guessed.
        var city = await OldRecordAsync("old4@example.test", "Toronto, Canada", "");
        await SaveAsync(city, "old4@example.test", "Canada", "");
        Assert.Equal(("Canada", ""), await StoredPlaceAsync(testDb, agentId, "old4@example.test"));

        // A record that had a province keeps it when the page posts none only if the stored country names one;
        // a plain Canadian record whose province is cleared on the page stays cleared, as before.
        var cleared = await OldRecordAsync("old5@example.test", "Canada", "ON");
        await SaveAsync(cleared, "old5@example.test", "Canada", "");
        Assert.Equal(("Canada", ""), await StoredPlaceAsync(testDb, agentId, "old5@example.test"));
    }

    [Fact]
    public async Task The_clients_page_says_the_country_needs_correcting_only_when_the_province_is_deciding_the_tax()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "page12", "page12@example.com");
        var ids = new Dictionary<string, int>();
        await using (var db = testDb.CreateContext())
        {
            foreach (var (key, country, province) in new[] { ("unread", "Kanada", "ON"), ("canada", "CAN", "ON"), ("abroad", "France", "ON"), ("nowhere", "Kanada", "") })
            {
                var client = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = key, Email = key + "@example.test", Country = country, Province = province };
                db.Clients.Add(client);
                await db.SaveChangesAsync();
                ids[key] = client.Id;
            }
        }

        async Task<string> PageAsync(string key)
        {
            await using var db = testDb.CreateContext();
            var controller = Clients(db, agentId);
            var view = Assert.IsType<ViewResult>(await controller.Details(ids[key]));
            return await PortalScreens637Tests.RenderAsync("~/Views/Clients/Details.cshtml", "/portal/Clients/Details/" + ids[key].ToString(CultureInfo.InvariantCulture),
                Assert.IsType<Client>(view.Model), view.ViewData.ToDictionary(pair => pair.Key, pair => pair.Value), user: controller.HttpContext.User);
        }

        var unread = await PageAsync("unread");
        Assert.Contains("is not one iPro recognises, so the province on the record (ON) decides the tax on their invoices.", unread);
        Assert.Contains($"<a href=\"/portal/Clients/Edit/{ids["unread"]}\">Edit client</a>", unread);
        Assert.Contains("Kanada", unread);                                      // the address still shows the country as it is stored

        foreach (var key in new[] { "canada", "abroad", "nowhere" })
            Assert.DoesNotContain("is not one iPro recognises", await PageAsync(key));
    }

    // ================================================================ L01-03: a recurring invoice, nobody looking

    [Fact]
    public async Task A_recurring_invoice_is_taxed_for_a_client_whose_country_means_Canada_or_cannot_be_read_and_not_for_one_abroad()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "recurring12", "recurring12@example.com");
        var ids = new Dictionary<string, int>();
        await using (var db = testDb.CreateContext())
        {
            if (!await db.ProvinceTaxRates.AnyAsync(t => t.ProvinceCode == "ON"))
                db.Add(new ProvinceTaxRate { ProvinceCode = "ON", ProvinceName = "Ontario", Rate = 0.13m, TaxLabel = "13% HST", IsActive = true });
            await db.SaveChangesAsync();
            foreach (var (key, country) in new[] { ("spelled", "CAN"), ("comma", "Ontario, Canada"), ("unread", "Kanada"), ("canada", "Canada"), ("abroad", "France") })
            {
                var client = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = key, Email = key + "@example.test", Country = country, Province = "ON" };
                db.Clients.Add(client);
                await db.SaveChangesAsync();
                ids[key] = client.Id;
                db.RecurringInvoiceSchedules.Add(new RecurringInvoiceSchedule
                {
                    AgentUserId = agentId, ClientId = client.Id, Frequency = RecurringInvoiceFrequency.Monthly,
                    NextRunDate = DateTime.UtcNow.Date.AddDays(-1) /* due on any adviser's calendar, as TaxableLines563Tests sets it */, DueInDays = 15, IsActive = true,
                    LineItems = { new RecurringInvoiceLineItem { Description = "Monthly retainer", Quantity = 1, UnitPrice = 100m, IsTaxable = true, SortOrder = 0 } }
                });
            }
            await db.SaveChangesAsync();
        }

        await using (var db = testDb.CreateContext())
        {
            await new IPRO.Scheduler.RecurringClientInvoiceJob(db, new ClientInvoiceService(new UnitOfWork(db)), new Lock583.GrantAll(), NullLogger<IPRO.Scheduler.RecurringClientInvoiceJob>.Instance).RunAsync();
        }

        await using var fresh = testDb.CreateContext();
        var invoices = await fresh.ClientInvoices.AsNoTracking().Where(i => i.AgentUserId == agentId).ToListAsync();
        Assert.Equal(5, invoices.Count);
        (decimal Rate, decimal Tax, decimal Total, string Region) Of(string key)
        {
            var invoice = invoices.Single(i => i.ClientId == ids[key]);
            return (invoice.TaxRate, invoice.TaxAmount, invoice.Total, invoice.TaxRegion);
        }
        // Before: "CAN" and "Ontario, Canada" were "outside Canada", and these drafts were made untaxed with nobody looking.
        Assert.Equal((0.13m, 13.00m, 113.00m, "ON 13% HST"), Of("spelled"));
        Assert.Equal((0.13m, 13.00m, 113.00m, "ON 13% HST"), Of("comma"));
        // A country that cannot be read: the Canadian province wins.
        Assert.Equal((0.13m, 13.00m, 113.00m, "ON 13% HST"), Of("unread"));
        // As before: Canada taxed, a country iPro knows untaxed.
        Assert.Equal((0.13m, 13.00m, 113.00m, "ON 13% HST"), Of("canada"));
        Assert.Equal((0m, 0m, 100.00m, "France"), Of("abroad"));
        Assert.All(invoices, i => Assert.Equal(ClientInvoiceStatus.Draft, i.Status));
    }

    // ================================================================ W05-08: Enroll Group

    private static CampaignsController Campaigns(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new CampaignsController(db, new Lock583.GrantAll(), Consent(db), new RecordingJobClient()), Adviser(agentId));

    private sealed record Seeded(int AgentId, int CampaignId, int GroupId, Dictionary<string, int> Ids);

    // An adviser, a campaign (with one step unless told otherwise) and a group whose members are named by a key.
    private static async Task<Seeded> SeedGroupAsync(TestDatabase testDb, string name, bool withStep, params (string Key, bool Subscribed, bool OptedOut)[] members)
    {
        var agentId = await Lock583.SeedAgentAsync(testDb, name, name + "@example.com");
        await using var db = testDb.CreateContext();
        var campaign = new DripCampaign { AgentUserId = agentId, Name = "Welcome series", IsActive = true, CreatedAt = DateTime.UtcNow };
        db.Add(campaign);
        await db.SaveChangesAsync();
        // A day's wait before the first email, so enrolling queues nothing to send in the test.
        if (withStep) db.Add(new DripCampaignStep { DripCampaignId = campaign.Id, SortOrder = 0, Subject = "Welcome", HtmlBody = "<p>Welcome</p>", DelayDays = 1 });
        var group = new ClientCategory { AgentUserId = agentId, Name = "Renewals" };
        var clients = new Dictionary<string, Client>();
        foreach (var (key, subscribed, optedOut) in members)
        {
            var client = new Client
            {
                AgentUserId = agentId, FirstName = key, LastName = "Member", Email = key.ToLowerInvariant() + "@example.test", IsNewsletterSubscribed = subscribed,
                EmailOptOutAt = optedOut ? DateTime.UtcNow.AddDays(-3) : null, EmailOptOutSource = optedOut ? "link" : string.Empty
            };
            group.Clients.Add(client);
            clients[key] = client;
        }
        db.Add(group);
        await db.SaveChangesAsync();
        return new Seeded(agentId, campaign.Id, group.Id, clients.ToDictionary(pair => pair.Key, pair => pair.Value.Id));
    }

    // Who is running in the campaign, by the members' keys.
    private static async Task<List<string>> RunningAsync(TestDatabase testDb, Seeded seed)
    {
        await using var db = testDb.CreateContext();
        var clientIds = await db.DripCampaignEnrollments.AsNoTracking()
            .Where(e => e.DripCampaignId == seed.CampaignId && e.Status == DripCampaignEnrollmentStatus.Active)
            .Select(e => e.ClientId)
            .ToListAsync();
        Assert.Equal(clientIds.Count, clientIds.Distinct().Count());            // nobody twice
        return seed.Ids.Where(pair => clientIds.Contains(pair.Value)).Select(pair => pair.Key).OrderBy(key => key, StringComparer.Ordinal).ToList();
    }

    private const string Notice = CampaignsController.LeftOutNoticeKey;
    private const string NoticeGroup = CampaignsController.LeftOutGroupKey;

    [Fact]
    public async Task Enroll_Group_enrols_the_subscribers_says_how_many_it_left_out_and_enrols_those_too_when_the_adviser_says_so()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedGroupAsync(testDb, "group12", withStep: true,
            ("S1", true, false), ("S2", true, false), ("N1", false, false), ("N2", false, false), ("Out", false, true));

        // The group action: the two subscribers. Before, it enrolled N1 and N2 too (everyone who had not opted out).
        await using (var db = testDb.CreateContext())
        {
            var controller = Campaigns(db, seed.AgentId);
            Assert.IsType<RedirectToActionResult>(await controller.EnrollGroup(seed.CampaignId, seed.GroupId));
            Assert.Equal("2 clients enrolled in Welcome series.", controller.TempData["Success"]);
            // "these 4": the members who could be reached (the one who opted out is not among them).
            Assert.Equal("2 of these 4 have not subscribed to your mailings, so they were not enrolled.", controller.TempData[Notice]);
            Assert.Equal(seed.GroupId.ToString(CultureInfo.InvariantCulture), controller.TempData[NoticeGroup]);
            // The person who opted out is counted and said as before.
            Assert.Equal("1 client was not enrolled because they have unsubscribed from email.", controller.TempData["Warning"]);
            Assert.False(controller.TempData.ContainsKey("Error"));
        }
        Assert.Equal(new[] { "S1", "S2" }, await RunningAsync(testDb, seed));

        // The adviser includes them (the notice's button): the two others, and still not the one who opted out.
        await using (var db = testDb.CreateContext())
        {
            var controller = Campaigns(db, seed.AgentId);
            Assert.IsType<RedirectToActionResult>(await controller.EnrollGroup(seed.CampaignId, seed.GroupId, includeNotSubscribed: true));
            Assert.Equal("2 clients enrolled in Welcome series.", controller.TempData["Success"]);
            Assert.False(controller.TempData.ContainsKey(Notice));
            Assert.False(controller.TempData.ContainsKey(NoticeGroup));
            Assert.Equal("1 client was not enrolled because they have unsubscribed from email.", controller.TempData["Warning"]);
        }
        Assert.Equal(new[] { "N1", "N2", "S1", "S2" }, await RunningAsync(testDb, seed));

        // Either way again: nothing more, nobody twice, and never the one who opted out.
        await using (var db = testDb.CreateContext())
            await Campaigns(db, seed.AgentId).EnrollGroup(seed.CampaignId, seed.GroupId, includeNotSubscribed: true);
        await using (var db = testDb.CreateContext())
        {
            var controller = Campaigns(db, seed.AgentId);
            await controller.EnrollGroup(seed.CampaignId, seed.GroupId);
            Assert.False(controller.TempData.ContainsKey("Success"));
            Assert.False(controller.TempData.ContainsKey(Notice));              // N1 and N2 are running already: nobody is left out now
        }
        Assert.Equal(new[] { "N1", "N2", "S1", "S2" }, await RunningAsync(testDb, seed));
    }

    [Fact]
    public async Task Someone_who_opted_out_of_all_email_is_never_enrolled_by_the_group_action_included_or_not()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var seed = await SeedGroupAsync(testDb, "optout12", withStep: true, ("Out1", false, true), ("Out2", false, true), ("S1", true, false));

        foreach (var include in new[] { false, true })
        {
            await using var db = testDb.CreateContext();
            var controller = Campaigns(db, seed.AgentId);
            await controller.EnrollGroup(seed.CampaignId, seed.GroupId, include);
            Assert.Equal("2 clients were not enrolled because they have unsubscribed from email.", controller.TempData["Warning"]);
            // They are not "left out": no notice offers to include them.
            Assert.False(controller.TempData.ContainsKey(Notice));
        }
        Assert.Equal(new[] { "S1" }, await RunningAsync(testDb, seed));
    }

    [Fact]
    public async Task The_notice_counts_the_people_Enroll_them_too_would_add()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);

        // One left out: said in the singular.
        var one = await SeedGroupAsync(testDb, "one12", withStep: true, ("S1", true, false), ("N1", false, false));
        await using (var db = testDb.CreateContext())
        {
            var controller = Campaigns(db, one.AgentId);
            await controller.EnrollGroup(one.CampaignId, one.GroupId);
            Assert.Equal("1 client enrolled in Welcome series.", controller.TempData["Success"]);
            Assert.Equal("1 of these 2 has not subscribed to your mailings, so they were not enrolled.", controller.TempData[Notice]);
        }
        Assert.Equal(new[] { "S1" }, await RunningAsync(testDb, one));

        // Nobody in the group subscribed: nobody enrolled, and the reason is the notice's, not "may already be active".
        var none = await SeedGroupAsync(testDb, "none12", withStep: true, ("N1", false, false), ("N2", false, false));
        await using (var db = testDb.CreateContext())
        {
            var controller = Campaigns(db, none.AgentId);
            await controller.EnrollGroup(none.CampaignId, none.GroupId);
            Assert.False(controller.TempData.ContainsKey("Success"));
            Assert.Equal("No new clients were enrolled.", controller.TempData["Warning"]);
            Assert.Equal("2 of these 2 have not subscribed to your mailings, so they were not enrolled.", controller.TempData[Notice]);
        }
        Assert.Empty(await RunningAsync(testDb, none));

        // One client enrolled by name works for a non-subscriber, as it always did...
        var named = await SeedGroupAsync(testDb, "named12", withStep: true, ("S1", true, false), ("N1", false, false), ("N2", false, false));
        await using (var db = testDb.CreateContext())
        {
            var controller = Campaigns(db, named.AgentId);
            await controller.EnrollClient(named.CampaignId, named.Ids["N1"]);
            Assert.Equal("Client enrolled in campaign.", controller.TempData["Success"]);
            Assert.False(controller.TempData.ContainsKey(Notice));
        }
        Assert.Equal(new[] { "N1" }, await RunningAsync(testDb, named));
        // ...and is then not counted as left out by the group action: only N2 is.
        await using (var db = testDb.CreateContext())
        {
            var controller = Campaigns(db, named.AgentId);
            await controller.EnrollGroup(named.CampaignId, named.GroupId);
            Assert.Equal("1 client enrolled in Welcome series.", controller.TempData["Success"]);
            Assert.Equal("1 of these 3 has not subscribed to your mailings, so they were not enrolled.", controller.TempData[Notice]);
        }
        Assert.Equal(new[] { "N1", "S1" }, await RunningAsync(testDb, named));

        // A group of subscribers, pressed twice: the old sentence, word for word, and no notice.
        var all = await SeedGroupAsync(testDb, "all12", withStep: true, ("S1", true, false), ("S2", true, false));
        await using (var db = testDb.CreateContext())
        {
            var controller = Campaigns(db, all.AgentId);
            await controller.EnrollGroup(all.CampaignId, all.GroupId);
            Assert.Equal("2 clients enrolled in Welcome series.", controller.TempData["Success"]);
            Assert.False(controller.TempData.ContainsKey(Notice));
        }
        await using (var db = testDb.CreateContext())
        {
            var controller = Campaigns(db, all.AgentId);
            await controller.EnrollGroup(all.CampaignId, all.GroupId);
            Assert.Equal("No new clients were enrolled. They may already be active in this campaign.", controller.TempData["Warning"]);
            Assert.False(controller.TempData.ContainsKey(Notice));
        }

        // A campaign with no step yet: the old refusal, and no notice beside it.
        var noStep = await SeedGroupAsync(testDb, "nostep12", withStep: false, ("S1", true, false), ("N1", false, false));
        await using (var db = testDb.CreateContext())
        {
            var controller = Campaigns(db, noStep.AgentId);
            await controller.EnrollGroup(noStep.CampaignId, noStep.GroupId);
            Assert.Equal("Add at least one campaign step before enrolling clients.", controller.TempData["Error"]);
            Assert.False(controller.TempData.ContainsKey(Notice));
            Assert.False(controller.TempData.ContainsKey("Success"));
        }
        Assert.Empty(await RunningAsync(testDb, noStep));
    }
}
