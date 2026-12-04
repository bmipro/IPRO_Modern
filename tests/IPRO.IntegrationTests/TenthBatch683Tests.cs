using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: a tenth batch, the email, consent and send half (the public-site and
// platform half is in TenthBatch683SiteTests). Each finding was second-checked against the code first. Nearly
// every test of this half needs a class's own set-up and lives in that class:
//   EML-2    Ses531Tests (a late bounce from an address the client has left), AuditBatch1678Tests (the notice's tags)
//   W06-02   EmailConsentChannelTests (kept greetings end with a one-click, a complaint or a hard bounce)
//   W06-05   RateLimitByAction582Tests (the mail providers' report doors are not counted)
//   W05-13   EmailAndInvoiceFixes683Tests (Test Send, ten an hour)
//   W05-05   UnsubscribeWayBack543Tests (an unsubscribe pressed while the contact is deleted)
//   L01-02   EmailAndInvoiceFixes683Tests (Confirm Send pressed twice; scheduled once)
//   W06-07   EmailTrackingTests (the totals are counted by the database)
//   W06-08   EmailActivityList565Tests (the detail page asks for one send; Did You Know grouped in SQL)
//   W05-15   MarketingCalendarTimeZoneTests (a month asks for its own events)
//   D02-01   SendClaimsTests, SendThrottlePauseTests (a paused send with its attempts used)
//   D03-01   MoreFixes683Tests, EmailAndInvoiceFixes683Tests, AuditBatch1678Tests (names cut to the recipient row; the portal form)
// What stands alone is here:
//   TODO 694 (the owner's find, not an audit finding): a refused e-card or e-letter came back as an empty form
public class TenthBatch683Tests
{
    // ---------------------------------------------------------------- TODO 694

    // TODO 694: what the two send forms posted, kept for the one response that draws the form again.
    [Fact]
    public void What_a_send_form_posted_is_kept_as_it_was_posted()
    {
        var when = new DateTime(2026, 12, 24, 9, 5, 0);
        var later = PostedSend.Of("holiday", "Season's greetings", "Dear {{FirstName}},", new[] { 7, 9, 7 }, false, when);
        Assert.Equal(("holiday", "Season's greetings", "Dear {{FirstName}},"), (later.Design, later.Subject, later.Text));
        Assert.Equal(new[] { 7, 9 }, later.ClientIds.OrderBy(id => id).ToArray());
        Assert.False(later.SendNow);
        Assert.Equal(when, later.ScheduledAt);
        Assert.Equal("2026-12-24T09:05", later.ScheduledAtValue);   // the value a datetime-local box takes

        // "Send now" posts no date (its box is disabled) and the action receives the default: the form keeps its own.
        var now = PostedSend.Of(null, null, null, null, true, default);
        Assert.Equal((string.Empty, string.Empty, string.Empty), (now.Design, now.Subject, now.Text));
        Assert.Empty(now.ClientIds);
        Assert.True(now.SendNow);
        Assert.Null(now.ScheduledAt);
        Assert.Null(now.ScheduledAtValue);
    }

    // TODO 694: "select at least one client" answered with the letter the adviser had written gone, the ticks gone
    // and the date back at its default.
    [Fact]
    public async Task A_refused_letter_comes_back_with_what_was_written_who_was_ticked_and_when()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t694letters", "t694letters@example.test");
        await using var db = testDb.CreateContext();
        var noAddress = new Client { AgentUserId = agentId, FirstName = "No", LastName = "Address", Email = string.Empty };
        db.Clients.Add(noAddress);
        await db.SaveChangesAsync();
        var when = new DateTime(2027, 1, 15, 14, 30, 0);

        // Nobody ticked, to go later.
        var nobody = Letters(db, agentId);
        Assert.IsType<ViewResult>(await nobody.Create("welcome", " Welcome aboard ", " Dear {{FirstName}}, thank you. ", Array.Empty<int>(), when, false));
        Assert.Equal("Enter a subject and letter body, and select at least one client.", nobody.TempData["Error"]);
        var posted = Assert.IsType<PostedSend>((object)nobody.ViewBag.Posted);
        Assert.Equal(("welcome", "Welcome aboard", "Dear {{FirstName}}, thank you."), (posted.Design, posted.Subject, posted.Text));
        Assert.Empty(posted.ClientIds);
        Assert.False(posted.SendNow);
        Assert.Equal("2027-01-15T14:30", posted.ScheduledAtValue);

        // Someone ticked who has no address, to go now.
        var unreachable = Letters(db, agentId);
        Assert.IsType<ViewResult>(await unreachable.Create("welcome", "Welcome aboard", "Dear {{FirstName}}", new[] { noAddress.Id }, default, true));
        Assert.Equal("None of the selected clients have an email address on file.", unreachable.TempData["Error"]);
        posted = Assert.IsType<PostedSend>((object)unreachable.ViewBag.Posted);
        Assert.Equal(new[] { noAddress.Id }, posted.ClientIds.ToArray());
        Assert.Equal("Dear {{FirstName}}", posted.Text);
        Assert.True(posted.SendNow);
        Assert.Null(posted.ScheduledAtValue);

        Assert.False(await db.ELetters.AnyAsync());   // nothing was made either time
    }

    // TODO 694: the same for an e-card, whose form also has a design to keep.
    [Fact]
    public async Task A_refused_card_comes_back_with_its_design_its_message_and_who_was_ticked()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t694cards", "t694cards@example.test");
        await using var db = testDb.CreateContext();
        db.AddRange(
            new ECardDesign { Key = "t694-birthday", Name = "Birthday", Occasion = "Birthday", IsActive = true, SortOrder = 1 },
            new ECardDesign { Key = "t694-thanks", Name = "Thank you", Occasion = "Thank You", IsActive = true, SortOrder = 2 });
        var reachable = new Client { AgentUserId = agentId, FirstName = "Has", LastName = "Address", Email = "has.address@example.test" };
        var noAddress = new Client { AgentUserId = agentId, FirstName = "No", LastName = "Address", Email = string.Empty };
        db.Clients.AddRange(reachable, noAddress);
        await db.SaveChangesAsync();
        var when = new DateTime(2027, 2, 14, 8, 0, 0);

        // No subject: the second design, the message and the tick are all kept.
        var noSubject = Cards(db, agentId);
        Assert.IsType<ViewResult>(await noSubject.Create("t694-thanks", "  ", " Thank you for the referral. ", new[] { reachable.Id }, when, false));
        Assert.Equal("Enter a subject and select at least one client.", noSubject.TempData["Error"]);
        var posted = Assert.IsType<PostedSend>((object)noSubject.ViewBag.Posted);
        Assert.Equal(("t694-thanks", string.Empty, "Thank you for the referral."), (posted.Design, posted.Subject, posted.Text));
        Assert.Equal(new[] { reachable.Id }, posted.ClientIds.ToArray());
        Assert.False(posted.SendNow);
        Assert.Equal("2027-02-14T08:00", posted.ScheduledAtValue);

        // Only someone with no address ticked. (683 W05-27: a design not on offer is refused on its own; Batch19MarketingTests.)
        var unreachable = Cards(db, agentId);
        Assert.IsType<ViewResult>(await unreachable.Create("t694-birthday", "Happy birthday", "Many happy returns.", new[] { noAddress.Id }, default, true));
        Assert.Equal("None of the selected clients have an email address on file.", unreachable.TempData["Error"]);
        posted = Assert.IsType<PostedSend>((object)unreachable.ViewBag.Posted);
        Assert.Equal(("t694-birthday", "Happy birthday", "Many happy returns."), (posted.Design, posted.Subject, posted.Text));
        Assert.Equal(new[] { noAddress.Id }, posted.ClientIds.ToArray());
        Assert.True(posted.SendNow);
        Assert.Null(posted.ScheduledAt);

        Assert.False(await db.ECards.AnyAsync());
    }

    // TODO 694: the two refusals of each action hand the form what was posted, and each page draws from it.
    [Fact]
    public void Both_send_pages_are_drawn_again_from_what_was_posted()
    {
        foreach (var controller in new[] { @"src\IPRO.Web\Controllers\ELettersController.cs", @"src\IPRO.Web\Controllers\ECardsController.cs" })
            Assert.Equal(2, Read(controller).Split("ViewBag.Posted = PostedSend.Of(").Length - 1);

        var letter = Read(@"src\IPRO.Web\Views\ELetters\Create.cshtml");
        var card = Read(@"src\IPRO.Web\Views\ECards\Create.cshtml");
        foreach (var view in new[] { letter, card })
        {
            Assert.Contains("ViewBag.Posted as IPRO.Web.Infrastructure.PostedSend", view);
            Assert.Contains("checked=\"@(posted?.ClientIds.Contains(client.Id) == true ? \"checked\" : null)\"", view);
            Assert.Contains("value=\"@(posted?.ScheduledAtValue ?? scheduledDefaultValue)\"", view);
            Assert.Contains("id=\"sendLater\" value=\"false\" checked=\"@(sendLater ? \"checked\" : null)\"", view);
        }
        Assert.Contains("value=\"@(posted?.Subject ?? selected?.Subject)\"", letter);
        Assert.Contains(">@(posted?.Text ?? selected?.Body)</textarea>", letter);
        Assert.Contains("value=\"@(posted?.Subject)\"", card);
        Assert.Contains(">@(posted?.Text)</textarea>", card);
        Assert.Contains("checked=\"@(template.Key == chosenKey ? \"checked\" : null)\"", card);
    }

    // ---------------------------------------------------------------- harness

    // The dispatcher is never reached: both tests stop at a refusal, before anything is made.
    private static ELettersController Letters(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ELettersController(db, new Lock583.GrantAll(), null!), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));

    private static ECardsController Cards(IPRODbContext db, int agentId) =>
        Lock583.Prepare(new ECardsController(db, new Lock583.GrantAll(), null!), Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
