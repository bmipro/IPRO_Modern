using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: batch 31, group C (the sweeps of 2026-12-10).
//   X02-03  the one-to-one emails a button sends (portal invitation, testimonial request, Google review request,
//           invoice send, invoice reminder, support ticket and reply) are counted per account, per hour
//           (after the review: 200 an hour for invitations, invoices and reminders; one client is not sent the
//           same invitation or invoice twice in two minutes; a take with no pace asked is decided by the count alone)
//   X05-01  two contact imports (or two Creates) at once cannot store one address twice
//           (after the review: a lock that does not come free in time is an answer on the same screen)

//   X05-06  a Google delete that fails when a follow-up is deleted is logged
public class Batch31CTests
{
    // ================================================================ X02-03: portal invitations

    // The review of batch 31: 200 an hour, not 60 (an office invites its client list in one sitting). Each press here
    // is for another client: one client twice in two minutes is the next test's business.
    [Fact]
    public async Task Portal_invitations_stop_at_two_hundred_an_hour_for_the_account_and_a_team_members_sign_in_shares_the_count()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-inv", "b31c-inv@example.test");
        var otherId = await Lock583.SeedAgentAsync(testDb, "b31c-inv2", "b31c-inv2@example.test");
        var ivyId = await SeedClientAsync(testDb, agentId, "ivy-b31c@example.test");
        var noahId = await SeedClientAsync(testDb, agentId, "noah-b31c@example.test");
        var omarId = await SeedClientAsync(testDb, agentId, "omar-b31c@example.test");
        var theirClientId = await SeedClientAsync(testDb, otherId, "sam-b31c@example.test");
        Assert.Equal(200, AdviserSendAllowances.PortalInvitesAnHour);
        var refusal = AdviserSendAllowances.HourlyRefusal(200, "portal invitations");
        // Noah was invited ten minutes ago: that invitation must keep working when a new one is refused.
        await using (var db = testDb.CreateContext())
        {
            await db.Clients.Where(c => c.Id == noahId).ExecuteUpdateAsync(u => u
                .SetProperty(c => c.PortalInviteToken, "the-token-of-ten-minutes-ago")
                .SetProperty(c => c.PortalInviteEmailedAt, DateTime.UtcNow.AddMinutes(-10)));
        }
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.PortalInvite, AdviserSendAllowances.PortalInvitesAnHour - 1);
        var email = new RecordingEmail();

        // The two hundredth of the hour goes.
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(ivyId));
            Assert.Null(controller.TempData["Error"]);
            Assert.Equal("Portal invite sent to ivy-b31c@example.test.", controller.TempData["Success"]);
        }
        Assert.Single(email.To);
        Assert.Equal(200, await SentAsync(testDb, agentId, AdviserSendAllowances.PortalInvite));

        // The next is refused in plain words; nothing is sent, and the invitation already sent still works.
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            var back = Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(noahId));
            Assert.Equal(nameof(ClientsController.Details), back.ActionName);
            Assert.Equal(refusal, controller.TempData["Error"]);
            Assert.Null(controller.TempData["Success"]);
        }
        Assert.Single(email.To);
        Assert.Equal("the-token-of-ten-minutes-ago", await InviteTokenAsync(testDb, noahId));

        // A team member of the account, with the session the sign-in itself makes for one (PortalSignIn): it names
        // the OWNER as the adviser, so the count is the same one.
        var member = await TeamMemberSessionAsync(testDb, agentId);
        Assert.Equal(agentId.ToString(System.Globalization.CultureInfo.InvariantCulture), member.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.NotNull(member.FindFirstValue("TeamMemberId"));
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, member, email);
            Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(omarId));
            Assert.Equal(refusal, controller.TempData["Error"]);
        }
        Assert.Single(email.To);

        // Another account has its own two hundred.
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, otherId, email);
            Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(theirClientId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(2, email.To.Count);

        // When the hour is over the account may invite again (here the team member does).
        await using (var db = testDb.CreateContext())
        {
            await db.AdviserSendAllowances.Where(a => a.AgentUserId == agentId && a.Purpose == AdviserSendAllowances.PortalInvite)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.WindowStartedAt, DateTime.UtcNow.AddMinutes(-61)));
            var controller = Clients(db, member, email);
            Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(omarId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(3, email.To.Count);
        Assert.Equal(1, await SentAsync(testDb, agentId, AdviserSendAllowances.PortalInvite));
    }

    // The review of batch 31: what keeps ONE person from being mailed over and over.
    [Fact]
    public async Task One_client_is_not_emailed_an_invitation_twice_in_two_minutes_and_the_refused_press_costs_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-gap", "b31c-gap@example.test");
        var ivyId = await SeedClientAsync(testDb, agentId, "ivy-gap-b31c@example.test");
        var noahId = await SeedClientAsync(testDb, agentId, "noah-gap-b31c@example.test");
        Assert.Equal(TimeSpan.FromMinutes(2), AdviserSendAllowances.SameRecipientGap);
        var email = new RecordingEmail();

        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(ivyId));
            Assert.Null(controller.TempData["Error"]);
        }
        var firstToken = await InviteTokenAsync(testDb, ivyId);

        // Pressed again straight away: refused in a plain sentence, the first invitation still works, and the
        // hour's allowance is not touched.
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            var back = Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(ivyId));
            Assert.Equal(nameof(ClientsController.Details), back.ActionName);
            Assert.Equal("An invitation was emailed to this client a moment ago. Please wait two minutes before sending another.", controller.TempData["Error"]);
            Assert.Null(controller.TempData["Success"]);
        }
        Assert.Single(email.To);
        Assert.Equal(firstToken, await InviteTokenAsync(testDb, ivyId));
        Assert.Equal(1, await SentAsync(testDb, agentId, AdviserSendAllowances.PortalInvite));

        // Another client of the same account is not held back by it.
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(noahId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(2, email.To.Count);

        // Two minutes on, the same client can be sent a new one.
        await using (var db = testDb.CreateContext())
        {
            await db.Clients.Where(c => c.Id == ivyId).ExecuteUpdateAsync(u => u.SetProperty(c => c.PortalInviteEmailedAt, DateTime.UtcNow.AddMinutes(-2).AddSeconds(-1)));
            var controller = Clients(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(ivyId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(3, email.To.Count);
        Assert.NotEqual(firstToken, await InviteTokenAsync(testDb, ivyId));
    }

    // An invitation the provider refused is not "emailed a moment ago": the adviser corrects the address and sends again.
    [Fact]
    public async Task An_invitation_that_could_not_be_emailed_does_not_hold_the_next_one_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-gap2", "b31c-gap2@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "ivy-gap2-b31c@example.test");
        var email = new RecordingEmail { Refuse = true };

        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(clientId));
            Assert.StartsWith("The invite could not be emailed to", Assert.IsType<string>(controller.TempData["Error"]));
        }
        email.Refuse = false;
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(clientId));
            Assert.Null(controller.TempData["Error"]);
            Assert.Equal("Portal invite sent to ivy-gap2-b31c@example.test.", controller.TempData["Success"]);
        }
        Assert.Equal(2, email.To.Count);
    }

    // ================================================================ X02-03: the allowance itself

    // The review of batch 31: the hourly allowances ask for no pace, yet the statement still compared the row's last
    // send with this request's own clock. Of two presses in one instant, the one that ran second with the earlier
    // clock was refused, and its adviser read "you have sent 200 in the last hour" after two.
    [Fact]
    public async Task With_no_pace_asked_a_take_whose_clock_is_behind_the_last_send_still_goes_and_only_the_count_decides()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-clock", "b31c-clock@example.test");
        var now = DateTime.UtcNow;
        await using var db = testDb.CreateContext();
        db.AdviserSendAllowances.AddRange(
            // The other press of the same instant got there first, with a clock five seconds ahead of ours.
            new AdviserSendAllowance { AgentUserId = agentId, Purpose = "b31c-no-pace", WindowStartedAt = now.AddMinutes(-1), SentInWindow = 1, LastSentAt = now.AddSeconds(5) },
            new AdviserSendAllowance { AgentUserId = agentId, Purpose = "b31c-paced", WindowStartedAt = now.AddMinutes(-1), SentInWindow = 1, LastSentAt = now.AddSeconds(-30) });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        Assert.True(await AdviserSendAllowances.TryTakeHourlyAsync(db, agentId, "b31c-no-pace", 3, now));
        Assert.Equal(2, await AdviserSendAllowances.SentInWindowAsync(db, agentId, "b31c-no-pace"));
        // The count still decides: the third goes, the fourth does not.
        Assert.True(await AdviserSendAllowances.TryTakeHourlyAsync(db, agentId, "b31c-no-pace", 3, now));
        Assert.False(await AdviserSendAllowances.TryTakeHourlyAsync(db, agentId, "b31c-no-pace", 3, now.AddSeconds(10)));
        Assert.Equal(3, await AdviserSendAllowances.SentInWindowAsync(db, agentId, "b31c-no-pace"));

        // A caller that asks for a pace (a password-reset link, a team sign-in link) is held to it exactly as before.
        var aMinute = TimeSpan.FromMinutes(1);
        Assert.False(await AdviserSendAllowances.TryTakeAsync(db, agentId, "b31c-paced", aMinute, 10, TimeSpan.FromHours(1), now));
        Assert.Equal(1, await AdviserSendAllowances.SentInWindowAsync(db, agentId, "b31c-paced"));
        Assert.True(await AdviserSendAllowances.TryTakeAsync(db, agentId, "b31c-paced", aMinute, 10, TimeSpan.FromHours(1), now.AddSeconds(31)));
        Assert.False(await AdviserSendAllowances.TryTakeAsync(db, agentId, "b31c-paced", aMinute, 10, TimeSpan.FromHours(1), now.AddSeconds(40)));
        Assert.Equal(2, await AdviserSendAllowances.SentInWindowAsync(db, agentId, "b31c-paced"));
    }

    [Fact]
    public async Task An_invitation_refused_before_any_email_would_go_is_not_counted()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-noaddr", "b31c-noaddr@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "");
        var email = new RecordingEmail();

        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.InvitePortal(clientId));
            Assert.Equal("This client has no email address on file.", controller.TempData["Error"]);
        }

        Assert.Empty(email.To);
        Assert.Equal(0, await SentAsync(testDb, agentId, AdviserSendAllowances.PortalInvite));
    }

    [Fact]
    public void The_refusal_says_how_many_what_happened_and_when_to_try_again()
    {
        var refusal = AdviserSendAllowances.HourlyRefusal(200, "portal invitations");
        Assert.StartsWith("You have sent 200 portal invitations in the last hour", refusal);
        Assert.Contains("Nothing was sent this time.", refusal);
        Assert.EndsWith("Please try again in an hour or less.", refusal);
        Assert.StartsWith("You have sent 20 support messages in the last hour", SupportController.SupportRefusal);
        Assert.EndsWith("Please try again in an hour or less.", SupportController.SupportRefusal);
    }

    // ================================================================ X02-03: testimonial requests

    [Fact]
    public async Task A_testimonial_request_past_the_hours_sixty_is_refused_and_leaves_nothing_behind()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-tst", "b31c-tst@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "tess-b31c@example.test");
        Assert.Equal(60, AdviserSendAllowances.TestimonialRequestsAnHour);
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.TestimonialRequest, AdviserSendAllowances.TestimonialRequestsAnHour);
        var email = new RecordingEmail();

        await using var db = testDb.CreateContext();
        var consent = new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var controller = Lock583.Prepare(new TestimonialsController(db, new Lock583.GrantAll(), email, Lock583.Config, consent), Adviser(agentId));

        var back = Assert.IsType<RedirectToActionResult>(await controller.RequestFromClient(clientId));

        Assert.Equal("Details", back.ActionName);
        Assert.Equal(AdviserSendAllowances.HourlyRefusal(60, "testimonial requests"), controller.TempData["Error"]);
        Assert.Empty(email.To);
        Assert.Equal(0, await db.TestimonialSubmissions.CountAsync());
        // Its own count: the portal invitations of the same account are untouched.
        Assert.Equal(0, await SentAsync(testDb, agentId, AdviserSendAllowances.PortalInvite));
    }

    // ================================================================ X02-03: Google review requests

    [Fact]
    public async Task Google_review_requests_stop_at_sixty_an_hour_for_the_account_with_a_count_of_their_own()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-rev", "b31c-rev@example.test");
        var firstId = await SeedClientAsync(testDb, agentId, "rae-b31c@example.test");
        var secondId = await SeedClientAsync(testDb, agentId, "sol-b31c@example.test");
        await using (var seed = testDb.CreateContext())
            await GoogleReviewPreference.SetAsync(seed, agentId, "https://g.page/r/abc/review", true);
        Assert.Equal(60, AdviserSendAllowances.GoogleReviewRequestsAnHour);
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.GoogleReviewRequest, AdviserSendAllowances.GoogleReviewRequestsAnHour - 1);
        var email = new RecordingEmail();

        // The sixtieth of the hour goes, and is remembered for that client.
        await using (var db = testDb.CreateContext())
        {
            var controller = Testimonials(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.AskForGoogleReview(firstId));
            Assert.Null(controller.TempData["Error"]);
            Assert.Equal("Google review request sent to rae-b31c@example.test.", controller.TempData["Success"]);
        }
        Assert.Single(email.To);
        Assert.Equal(60, await SentAsync(testDb, agentId, AdviserSendAllowances.GoogleReviewRequest));

        // The next, to another client: refused in plain words, nothing sent, nothing remembered as asked.
        await using (var db = testDb.CreateContext())
        {
            var controller = Testimonials(db, agentId, email);
            var back = Assert.IsType<RedirectToActionResult>(await controller.AskForGoogleReview(secondId));
            Assert.Equal("Details", back.ActionName);
            Assert.Equal(AdviserSendAllowances.HourlyRefusal(60, "Google review requests"), controller.TempData["Error"]);
            Assert.Null(controller.TempData["Success"]);
            Assert.Equal(0, await db.ClientGoogleReviewRequests.CountAsync(r => r.ClientId == secondId));
            Assert.Equal(1, await db.ClientGoogleReviewRequests.CountAsync(r => r.ClientId == firstId));
        }
        Assert.Single(email.To);

        // The client asked a moment ago is turned down by their own day, before the hour's count is looked at.
        await using (var db = testDb.CreateContext())
        {
            var controller = Testimonials(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.AskForGoogleReview(firstId));
            Assert.Contains("less than a day ago", Assert.IsType<string>(controller.TempData["Warning"]));
            Assert.Null(controller.TempData["Error"]);
        }
        // Its own count: testimonial requests of the same account are untouched, and the other way round.
        Assert.Equal(0, await SentAsync(testDb, agentId, AdviserSendAllowances.TestimonialRequest));
        Assert.Equal(60, await SentAsync(testDb, agentId, AdviserSendAllowances.GoogleReviewRequest));

        // When the hour is over the second client can be asked.
        await using (var db = testDb.CreateContext())
        {
            await db.AdviserSendAllowances.Where(a => a.AgentUserId == agentId && a.Purpose == AdviserSendAllowances.GoogleReviewRequest)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.WindowStartedAt, DateTime.UtcNow.AddMinutes(-61)));
            var controller = Testimonials(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.AskForGoogleReview(secondId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(2, email.To.Count);
    }

    // ================================================================ X02-03: invoices

    [Fact]
    public async Task Invoice_emails_stop_at_two_hundred_an_hour_and_a_refused_one_stays_a_draft()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-bill", "b31c-bill@example.test");
        var firstId = await SeedInvoiceAsync(testDb, agentId, ClientInvoiceStatus.Draft, dueInDays: 20);
        var secondId = await SeedInvoiceAsync(testDb, agentId, ClientInvoiceStatus.Draft, dueInDays: 20);
        Assert.Equal(200, AdviserSendAllowances.InvoiceSendsAnHour);
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.InvoiceSend, AdviserSendAllowances.InvoiceSendsAnHour - 1);
        var email = new RecordingEmail();

        await using (var db = testDb.CreateContext())
        {
            var controller = Invoices(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Send(firstId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Single(email.To);

        await using (var db = testDb.CreateContext())
        {
            var controller = Invoices(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Send(secondId));
            Assert.Equal(AdviserSendAllowances.HourlyRefusal(200, "invoices and estimates"), controller.TempData["Error"]);
            Assert.Null(controller.TempData["Success"]);
        }
        Assert.Single(email.To);

        await using (var db = testDb.CreateContext())
        {
            Assert.Equal(ClientInvoiceStatus.Sent, await db.ClientInvoices.Where(i => i.Id == firstId).Select(i => i.Status).SingleAsync());
            Assert.Equal(ClientInvoiceStatus.Draft, await db.ClientInvoices.Where(i => i.Id == secondId).Select(i => i.Status).SingleAsync());
            Assert.Equal(0, await db.ClientInvoiceEmails.CountAsync(e => e.ClientInvoiceId == secondId));
        }
    }

    // The review of batch 31: what keeps ONE person from being mailed the same document over and over.
    [Fact]
    public async Task One_invoice_is_not_emailed_to_its_client_twice_in_two_minutes_and_the_refused_press_costs_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-copy", "b31c-copy@example.test");
        var invoiceId = await SeedInvoiceAsync(testDb, agentId, ClientInvoiceStatus.Draft, dueInDays: 20);
        var otherId = await SeedInvoiceAsync(testDb, agentId, ClientInvoiceStatus.Draft, dueInDays: 20);
        string number;
        await using (var db = testDb.CreateContext())
            number = await db.ClientInvoices.Where(i => i.Id == invoiceId).Select(i => i.DocumentNumber).SingleAsync();
        var email = new RecordingEmail();

        await using (var db = testDb.CreateContext())
        {
            var controller = Invoices(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Send(invoiceId));
            Assert.Null(controller.TempData["Error"]);
        }

        // "Resend email" straight away: refused in a plain sentence; nothing is sent, recorded or counted.
        await using (var db = testDb.CreateContext())
        {
            var controller = Invoices(db, agentId, email);
            var back = Assert.IsType<RedirectToActionResult>(await controller.Send(invoiceId));
            Assert.Equal(nameof(ClientInvoicesController.Details), back.ActionName);
            Assert.Equal($"Invoice {number} was emailed to this client a moment ago. Please wait two minutes before sending it again.", controller.TempData["Error"]);
            Assert.Null(controller.TempData["Success"]);
            Assert.Equal(1, await db.ClientInvoiceEmails.CountAsync(e => e.ClientInvoiceId == invoiceId));
        }
        Assert.Single(email.To);
        Assert.Equal(1, await SentAsync(testDb, agentId, AdviserSendAllowances.InvoiceSend));

        // Another invoice of the account is not held back by it (a month's invoices go one press each).
        await using (var db = testDb.CreateContext())
        {
            var controller = Invoices(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Send(otherId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(2, email.To.Count);

        // Two minutes on, a copy of the first can go.
        await using (var db = testDb.CreateContext())
        {
            await db.ClientInvoiceEmails.Where(e => e.ClientInvoiceId == invoiceId)
                .ExecuteUpdateAsync(u => u.SetProperty(e => e.SentAt, (DateTime?)DateTime.UtcNow.AddMinutes(-2).AddSeconds(-1)));
            var controller = Invoices(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Send(invoiceId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(3, email.To.Count);
    }

    // A copy the provider refused is not "emailed a moment ago": the adviser corrects the address and sends again.
    [Fact]
    public async Task An_invoice_email_that_failed_does_not_hold_the_next_one_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-copy2", "b31c-copy2@example.test");
        var invoiceId = await SeedInvoiceAsync(testDb, agentId, ClientInvoiceStatus.Draft, dueInDays: 20);
        var email = new RecordingEmail { Refuse = true };

        await using (var db = testDb.CreateContext())
        {
            var controller = Invoices(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Send(invoiceId));
            Assert.Contains("could not be sent to", Assert.IsType<string>(controller.TempData["Error"]));
        }
        email.Refuse = false;
        await using (var db = testDb.CreateContext())
        {
            var controller = Invoices(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Send(invoiceId));
            Assert.Null(controller.TempData["Error"]);
            Assert.Equal(ClientInvoiceStatus.Sent, await db.ClientInvoices.Where(i => i.Id == invoiceId).Select(i => i.Status).SingleAsync());
        }
        Assert.Equal(2, email.To.Count);
    }

    [Fact]
    public async Task A_reminder_past_the_hours_two_hundred_is_refused_and_the_invoice_keeps_its_day()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-rem", "b31c-rem@example.test");
        var invoiceId = await SeedInvoiceAsync(testDb, agentId, ClientInvoiceStatus.Sent, dueInDays: -5);
        Assert.Equal(200, AdviserSendAllowances.InvoiceRemindersAnHour);
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.InvoiceReminder, AdviserSendAllowances.InvoiceRemindersAnHour);
        var email = new RecordingEmail();

        await using (var db = testDb.CreateContext())
        {
            var controller = Invoices(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Remind(invoiceId));
            Assert.Equal(AdviserSendAllowances.HourlyRefusal(200, "invoice reminders"), controller.TempData["Error"]);
        }
        Assert.Empty(email.To);
        // The day this press claimed is given back, so the reminder can go once the hour is over.
        await using (var db = testDb.CreateContext())
            Assert.Null(await db.ClientInvoices.Where(i => i.Id == invoiceId).Select(i => i.LastReminderSentAt).SingleAsync());

        await using (var db = testDb.CreateContext())
        {
            await db.AdviserSendAllowances.Where(a => a.AgentUserId == agentId && a.Purpose == AdviserSendAllowances.InvoiceReminder)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.WindowStartedAt, DateTime.UtcNow.AddMinutes(-61)));
            var controller = Invoices(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Remind(invoiceId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Single(email.To);
    }

    // ================================================================ X02-03: support

    [Fact]
    public async Task Support_tickets_and_replies_share_twenty_an_hour_and_a_refused_one_is_not_saved()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-sup", "b31c-sup@example.test");
        Assert.Equal(20, AdviserSendAllowances.SupportMessagesAnHour);
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.SupportMessage, AdviserSendAllowances.SupportMessagesAnHour - 2);
        var email = new RecordingEmail();
        int ticketId;

        // The nineteenth: a new ticket. The twentieth: a reply on it.
        await using (var db = testDb.CreateContext())
        {
            Assert.IsType<RedirectToActionResult>(await Support(db, agentId, email, SupportConfig).Create("The banner will not upload", "It stops at half way."));
            ticketId = await db.SupportTickets.Where(t => t.AgentUserId == agentId).Select(t => t.Id).SingleAsync();
        }
        await using (var db = testDb.CreateContext())
        {
            var controller = Support(db, agentId, email, SupportConfig);
            Assert.IsType<RedirectToActionResult>(await controller.Reply(ticketId, "It is a PNG of 2 MB."));
            Assert.Equal("Your reply was sent.", controller.TempData["Success"]);
        }
        Assert.Equal(2, email.To.Count);
        Assert.All(email.To, to => Assert.Equal("support@example.test", to));

        // The twenty-first of the hour, as a new ticket: the form comes back as typed, nothing is saved or sent.
        await using (var db = testDb.CreateContext())
        {
            var controller = Support(db, agentId, email, SupportConfig);
            var form = Assert.IsType<ViewResult>(await controller.Create("One more thing", "Typed text that must not be lost."));
            Assert.False(controller.ModelState.IsValid);
            Assert.Contains(controller.ModelState.Values.SelectMany(v => v.Errors), e => e.ErrorMessage == SupportController.SupportRefusal);
            Assert.Equal("One more thing", (string)form.ViewData["Subject"]!);
            Assert.Equal("Typed text that must not be lost.", (string)form.ViewData["Message"]!);
            Assert.Equal(1, await db.SupportTickets.CountAsync(t => t.AgentUserId == agentId));
        }

        // And as a reply: refused, not added to the ticket.
        await using (var db = testDb.CreateContext())
        {
            var controller = Support(db, agentId, email, SupportConfig);
            Assert.IsType<RedirectToActionResult>(await controller.Reply(ticketId, "Hello?"));
            Assert.Equal(SupportController.SupportRefusal, controller.TempData["Error"]);
            Assert.Equal(2, await db.SupportTicketMessages.CountAsync(m => m.SupportTicketId == ticketId));
        }
        Assert.Equal(2, email.To.Count);
    }

    [Fact]
    public async Task With_no_support_mailbox_set_up_nothing_is_emailed_so_nothing_is_counted()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-sup0", "b31c-sup0@example.test");
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.SupportMessage, AdviserSendAllowances.SupportMessagesAnHour);
        var email = new RecordingEmail();

        await using var db = testDb.CreateContext();
        var controller = Support(db, agentId, email, new ConfigurationBuilder().Build());
        Assert.IsType<RedirectToActionResult>(await controller.Create("A question", "With no mailbox configured."));

        Assert.Empty(email.To);
        Assert.Equal(1, await db.SupportTickets.CountAsync(t => t.AgentUserId == agentId));
        Assert.Equal(AdviserSendAllowances.SupportMessagesAnHour, await SentAsync(testDb, agentId, AdviserSendAllowances.SupportMessage));
    }

    // ================================================================ X05-01: contacts added at once

    private const string ImportFile = "First Name,Last Name,Email\r\n" +
                                      "Pat,Lee,pat-x0501@example.com\r\n" +
                                      "Di,Fox,di-x0501@example.com\r\n";

    // Another request of the same account is in the middle of adding Pat (it holds the account's contact lock and
    // has not committed). The import must wait for it and then find Pat already there. Before the fix the import
    // read the address list straight away, saw no Pat, and stored a second one.
    [Fact]
    public async Task An_import_waits_for_the_accounts_other_contact_save_and_does_not_store_its_address_again()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-imp", "b31c-imp@example.test");

        await using var holder = testDb.CreateContext();
        var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {agentId} FOR UPDATE");
        holder.Clients.Add(new Client { AgentUserId = agentId, FirstName = "Pat", LastName = "Lee", Email = "pat-x0501@example.com", Country = "Canada" });
        await holder.SaveChangesAsync();

        await using var db = testDb.CreateContext();
        var controller = Clients(db, agentId, new RecordingEmail());
        var importing = controller.ImportCsv(Csv(ImportFile));
        await Task.Delay(1500);
        Assert.False(importing.IsCompleted, "the import did not wait for the account's contact lock");

        await held.CommitAsync();
        await held.DisposeAsync();
        Assert.IsType<RedirectToActionResult>(await importing);

        var message = Assert.IsType<string>(controller.TempData["Success"]);
        Assert.StartsWith("Import complete: 1 imported, 1 skipped, 0 errors.", message);
        await using var check = testDb.CreateContext();
        var saved = await check.Clients.AsNoTracking().Where(c => c.AgentUserId == agentId).OrderBy(c => c.Email).Select(c => c.Email).ToListAsync();
        Assert.Equal(new[] { "di-x0501@example.com", "pat-x0501@example.com" }, saved.ToArray());
    }

    // The double click itself: the same file posted twice at the same moment.
    [Fact]
    public async Task The_same_file_imported_twice_at_once_stores_each_contact_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-dbl", "b31c-dbl@example.test");
        var file = new StringBuilder("First Name,Last Name,Email\r\n");
        for (var i = 0; i < 200; i++) file.Append("Pat,Lee,pat").Append(i).Append("-x0501@example.com\r\n");

        await using var one = testDb.CreateContext();
        await using var two = testDb.CreateContext();
        var first = Clients(one, agentId, new RecordingEmail());
        var second = Clients(two, agentId, new RecordingEmail());
        var results = await Task.WhenAll(first.ImportCsv(Csv(file.ToString())), second.ImportCsv(Csv(file.ToString())));

        Assert.All(results, r => Assert.IsType<RedirectToActionResult>(r));
        await using var check = testDb.CreateContext();
        Assert.Equal(200, await check.Clients.CountAsync(c => c.AgentUserId == agentId));
        var messages = new[] { (string)first.TempData["Success"]!, (string)second.TempData["Success"]! };
        Assert.Contains(messages, m => m.StartsWith("Import complete: 200 imported, 0 skipped", StringComparison.Ordinal));
        Assert.Contains(messages, m => m.StartsWith("Import complete: 0 imported, 200 skipped", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_contact_waits_for_the_accounts_other_contact_save_and_is_told_the_address_exists()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-new", "b31c-new@example.test");

        await using var holder = testDb.CreateContext();
        var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {agentId} FOR UPDATE");
        holder.Clients.Add(new Client { AgentUserId = agentId, FirstName = "Pat", LastName = "Lee", Email = "pat-new-x0501@example.com", Country = "Canada" });
        await holder.SaveChangesAsync();

        await using var db = testDb.CreateContext();
        var controller = Clients(db, agentId, new RecordingEmail());
        var creating = controller.Create(new Client { FirstName = "Pat", LastName = "Lee", Email = "pat-new-x0501@example.com" }, Array.Empty<int>());
        await Task.Delay(1500);
        Assert.False(creating.IsCompleted, "the new contact did not wait for the account's contact lock");

        await held.CommitAsync();
        await held.DisposeAsync();
        Assert.IsType<ViewResult>(await creating);

        Assert.Contains(controller.ModelState.Values.SelectMany(v => v.Errors), e => e.ErrorMessage == "A client with this email already exists.");
        await using var check = testDb.CreateContext();
        Assert.Equal(1, await check.Clients.CountAsync(c => c.AgentUserId == agentId));
    }

    // An edit takes the same lock: it waits for the other save, and is then told the address it wanted is taken.
    [Fact]
    public async Task An_edit_waits_for_the_accounts_other_contact_save_and_is_told_the_address_exists()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-edw", "b31c-edw@example.test");
        var kimId = await SeedClientAsync(testDb, agentId, "kim-edit-x0501@example.com");

        await using var holder = testDb.CreateContext();
        var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {agentId} FOR UPDATE");
        holder.Clients.Add(new Client { AgentUserId = agentId, FirstName = "Pat", LastName = "Lee", Email = "pat-edit-x0501@example.com", Country = "Canada" });
        await holder.SaveChangesAsync();

        await using var db = testDb.CreateContext();
        var controller = Clients(db, agentId, new RecordingEmail());
        var editing = controller.Edit(new Client { Id = kimId, FirstName = "Kim", LastName = "Reader", Email = "pat-edit-x0501@example.com" }, Array.Empty<int>());
        await Task.Delay(1500);
        Assert.False(editing.IsCompleted, "the edit did not wait for the account's contact lock");

        await held.CommitAsync();
        await held.DisposeAsync();
        Assert.IsType<ViewResult>(await editing);

        Assert.Contains(controller.ModelState.Values.SelectMany(v => v.Errors), e => e.ErrorMessage == "A client with this email already exists.");
        await using var check = testDb.CreateContext();
        Assert.Equal("kim-edit-x0501@example.com", await check.Clients.AsNoTracking().Where(c => c.Id == kimId).Select(c => c.Email).SingleAsync());
    }

    // The review of batch 31: a lock that does not come free in time (a large import still being saved) ended the
    // request on the error page. It is now an answer on the same screen, with nothing saved and nothing lost.
    [Fact]
    public async Task An_import_that_cannot_get_the_contact_lock_in_time_says_so_and_imports_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-busy", "b31c-busy@example.test");

        await using var holder = testDb.CreateContext();
        var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {agentId} FOR UPDATE");

        await using var db = testDb.CreateContext();
        await WaitOneSecondForLocksAsync(db);
        var controller = Clients(db, agentId, new RecordingEmail());
        var back = Assert.IsType<RedirectToActionResult>(await controller.ImportCsv(Csv(ImportFile)));

        Assert.Equal(nameof(ClientsController.Index), back.ActionName);
        Assert.Equal("Another import or contact change on your account is still being saved. Nothing was imported this time; please try again in a minute.", controller.TempData["Error"]);
        Assert.Null(controller.TempData["Success"]);
        await held.RollbackAsync();
        await held.DisposeAsync();
        await using (var check = testDb.CreateContext())
            Assert.Equal(0, await check.Clients.CountAsync(c => c.AgentUserId == agentId));

        // Tried again once the other save is over, on the same connection: it goes through.
        var again = Clients(db, agentId, new RecordingEmail());
        Assert.IsType<RedirectToActionResult>(await again.ImportCsv(Csv(ImportFile)));
        Assert.StartsWith("Import complete: 2 imported, 0 skipped, 0 errors.", Assert.IsType<string>(again.TempData["Success"]));
    }

    [Fact]
    public async Task A_new_contact_or_an_edit_that_cannot_get_the_lock_in_time_comes_back_as_typed_with_the_reason()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-busy2", "b31c-busy2@example.test");
        var kimId = await SeedClientAsync(testDb, agentId, "kim-busy-x0501@example.com");
        const string reason = "Another import or contact change on your account is still being saved. This contact was not saved this time; please try again in a minute.";
        Assert.Equal(reason, ClientsController.ContactsBusyOnSave);

        await using var holder = testDb.CreateContext();
        var held = await holder.Database.BeginTransactionAsync();
        await holder.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {agentId} FOR UPDATE");

        await using (var db = testDb.CreateContext())
        {
            await WaitOneSecondForLocksAsync(db);
            var controller = Clients(db, agentId, new RecordingEmail());
            var typed = new Client { FirstName = "Ann", LastName = "Roe", Email = "ann-busy-x0501@example.com", Notes = "Met at the spring seminar." };
            var form = Assert.IsType<ViewResult>(await controller.Create(typed, Array.Empty<int>()));
            Assert.Same(typed, form.Model);
            Assert.Equal("Met at the spring seminar.", ((Client)form.Model!).Notes);
            Assert.Equal(reason, Assert.Single(controller.ModelState.Values.SelectMany(v => v.Errors)).ErrorMessage);
        }
        await using (var db = testDb.CreateContext())
        {
            await WaitOneSecondForLocksAsync(db);
            var controller = Clients(db, agentId, new RecordingEmail());
            var typed = new Client { Id = kimId, FirstName = "Kim", LastName = "Reader-Lane", Email = "kim-busy-x0501@example.com" };
            var form = Assert.IsType<ViewResult>(await controller.Edit(typed, Array.Empty<int>()));
            Assert.Same(typed, form.Model);
            Assert.Equal(reason, Assert.Single(controller.ModelState.Values.SelectMany(v => v.Errors)).ErrorMessage);
        }
        await held.RollbackAsync();
        await held.DisposeAsync();

        // Nothing was saved by either: no Ann, and Kim as she was.
        await using var check = testDb.CreateContext();
        var saved = await check.Clients.AsNoTracking().Where(c => c.AgentUserId == agentId).Select(c => new { c.Email, c.LastName }).ToListAsync();
        var kim = Assert.Single(saved);
        Assert.Equal("kim-busy-x0501@example.com", kim.Email);
        Assert.Equal("Reader", kim.LastName);
    }

    // Only "the lock did not come free" is answered this way; any other database error still goes up.
    [Fact]
    public async Task Only_a_lock_that_did_not_come_free_counts_as_the_contact_lock_being_busy()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var holder = testDb.CreateContext();
        await using var waiter = testDb.CreateContext();
        await holder.Database.ExecuteSqlRawAsync("CREATE TABLE `LockProbeB31C` (`Id` int NOT NULL PRIMARY KEY, `V` int NOT NULL)");
        await holder.Database.ExecuteSqlRawAsync("INSERT INTO `LockProbeB31C` (`Id`, `V`) VALUES (1, 0)");

        var duplicate = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => waiter.Database.ExecuteSqlRawAsync("INSERT INTO `LockProbeB31C` (`Id`, `V`) VALUES (1, 0)"));
        Assert.False(ClientsController.IsContactLockWait(duplicate));
        var noTable = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => waiter.Database.ExecuteSqlRawAsync("SELECT `Id` FROM `NoSuchTableB31C` FOR UPDATE"));
        Assert.False(ClientsController.IsContactLockWait(noTable));
        Assert.False(ClientsController.IsContactLockWait(new InvalidOperationException("not the database")));

        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync("UPDATE `LockProbeB31C` SET `V` = 1 WHERE `Id` = 1");
            await WaitOneSecondForLocksAsync(waiter);
            var waited = await Assert.ThrowsAnyAsync<System.Data.Common.DbException>(() => waiter.Database.ExecuteSqlRawAsync("SELECT `Id` FROM `LockProbeB31C` WHERE `Id` = 1 FOR UPDATE"));
            Assert.True(ClientsController.IsContactLockWait(waited), waited.Message);
            await held.RollbackAsync();
        }
    }

    [Fact]
    public async Task A_new_contact_and_an_edit_still_save_and_an_edit_cannot_take_another_contacts_address()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-edit", "b31c-edit@example.test");
        var kimId = await SeedClientAsync(testDb, agentId, "kim-x0501@example.com");

        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, new RecordingEmail());
            Assert.IsType<RedirectToActionResult>(await controller.Create(new Client { FirstName = "Ann", LastName = "Roe", Email = "ann-x0501@example.com" }, Array.Empty<int>()));
            Assert.Equal("Ann Roe added successfully.", controller.TempData["Success"]);
        }
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, new RecordingEmail());
            Assert.IsType<RedirectToActionResult>(await controller.Edit(
                new Client { Id = kimId, FirstName = "Kim", LastName = "Reader", Email = "kim2-x0501@example.com" }, Array.Empty<int>()));
        }
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, new RecordingEmail());
            Assert.IsType<ViewResult>(await controller.Edit(
                new Client { Id = kimId, FirstName = "Kim", LastName = "Reader", Email = "ann-x0501@example.com" }, Array.Empty<int>()));
            Assert.Contains(controller.ModelState.Values.SelectMany(v => v.Errors), e => e.ErrorMessage == "A client with this email already exists.");
        }

        await using var check = testDb.CreateContext();
        var saved = await check.Clients.AsNoTracking().Where(c => c.AgentUserId == agentId).OrderBy(c => c.Email).Select(c => c.Email).ToListAsync();
        Assert.Equal(new[] { "ann-x0501@example.com", "kim2-x0501@example.com" }, saved.ToArray());
    }

    // Nothing here can press a button twice: the page's own script is read.
    [Fact]
    public void The_import_button_takes_one_press_and_says_it_is_working()
    {
        var page = Lock583.Read(@"src\IPRO.Web\Views\Clients\Index.cshtml");
        Assert.Contains("id=\"importNow\" data-pressed=\"Importing...\"", page);
        Assert.Contains("importNow.disabled = true;", page);
        Assert.Contains("importNow.textContent = importNow.dataset.pressed;", page);
        Assert.Contains("window.addEventListener('pageshow'", page);
    }

    // ================================================================ X05-06: the Google delete that fails

    [Fact]
    public async Task A_follow_up_whose_google_delete_fails_is_still_deleted_and_the_failure_is_logged_with_ids_only()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-cal", "b31c-cal@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "cal-client-b31c@example.test");
        int followUpId;
        await using (var seed = testDb.CreateContext())
        {
            var followUp = new ClientFollowUp { ClientId = clientId, Title = "Review meeting", DueAt = DateTime.UtcNow.AddDays(3), GoogleEventId = "evt-x0506" };
            seed.ClientFollowUps.Add(followUp);
            // The stored token cannot be opened, so the delete fails before Google is asked: the same catch a
            // Google 5xx or a failed token refresh ends in.
            seed.GoogleCalendarConnections.Add(new GoogleCalendarConnection
            {
                AgentUserId = agentId, GoogleAccountEmail = "calendar@example.test", EncryptedAccessToken = "not-a-sealed-token",
                EncryptedRefreshToken = "not-a-sealed-token", AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1), IsActive = true
            });
            await seed.SaveChangesAsync();
            followUpId = followUp.Id;
        }
        var log = new RecordingLogger();

        await using var db = testDb.CreateContext();
        var controller = Clients(db, agentId, new RecordingEmail());
        controller.HttpContext.RequestServices = new ServiceCollection()
            .AddSingleton<ILogger<ClientsController>>(log.For<ClientsController>())
            .BuildServiceProvider();
        Assert.IsType<RedirectToActionResult>(await controller.DeleteFollowUp(followUpId));

        Assert.Equal("Follow-up deleted.", controller.TempData["Warning"]);
        Assert.Equal(0, await db.ClientFollowUps.CountAsync(f => f.Id == followUpId));
        var line = Assert.Single(log.Lines);
        Assert.Equal(LogLevel.Warning, line.Level);
        Assert.Contains("evt-x0506", line.Text);
        Assert.Contains($"follow-up {followUpId} ", line.Text);
        Assert.Contains($"(agent {agentId})", line.Text);
        Assert.DoesNotContain("example.test", line.Text);
    }

    // A controller with no logger to hand (as most tests build it) must not fail the delete because of the log line.
    [Fact]
    public async Task The_log_line_never_stops_the_delete_when_no_logger_is_registered()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b31c-cal2", "b31c-cal2@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "cal2-client-b31c@example.test");
        int followUpId;
        await using (var seed = testDb.CreateContext())
        {
            var followUp = new ClientFollowUp { ClientId = clientId, Title = "Call back", DueAt = DateTime.UtcNow.AddDays(1), GoogleEventId = "evt-x0506-b" };
            seed.ClientFollowUps.Add(followUp);
            seed.GoogleCalendarConnections.Add(new GoogleCalendarConnection
            {
                AgentUserId = agentId, GoogleAccountEmail = "calendar@example.test", EncryptedAccessToken = "not-a-sealed-token",
                EncryptedRefreshToken = "not-a-sealed-token", AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1), IsActive = true
            });
            await seed.SaveChangesAsync();
            followUpId = followUp.Id;
        }

        await using var db = testDb.CreateContext();
        var controller = Clients(db, agentId, new RecordingEmail());
        Assert.IsType<RedirectToActionResult>(await controller.DeleteFollowUp(followUpId));
        Assert.Equal(0, await db.ClientFollowUps.CountAsync(f => f.Id == followUpId));
    }

    // ================================================================ the harness

    private static readonly IConfiguration SupportConfig = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["Support:NotificationEmail"] = "support@example.test" })
        .Build();

    private static ClaimsPrincipal Adviser(int agentId, params Claim[] more) =>
        Lock583.User(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString(System.Globalization.CultureInfo.InvariantCulture)) }.Concat(more).ToArray());

    // The adviser's Clients pages with the real importer, signed in as `agentId`.
    private static ClientsController Clients(IPRODbContext db, int agentId, IEmailService email, params Claim[] more) =>
        Clients(db, Adviser(agentId, more), email);

    // The same pages for a session made elsewhere (a team member's, from TeamMemberSessionAsync).
    private static ClientsController Clients(IPRODbContext db, ClaimsPrincipal signedIn, IEmailService email) =>
        Lock583.Prepare(new ClientsController(new ClientService(new UnitOfWork(db), db), new ContactImporter(NullLogger<ContactImporter>.Instance),
                new UnitOfWork(db), db, new Lock583.GrantAll(), email, null!, null!, new EphemeralDataProtectionProvider(), Lock583.Config,
                new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>())),
            signedIn);

    private static TestimonialsController Testimonials(IPRODbContext db, int agentId, IEmailService email) =>
        Lock583.Prepare(new TestimonialsController(db, new Lock583.GrantAll(), email, Lock583.Config,
            new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>())), Adviser(agentId));

    // The session cookie the portal's own sign-in makes for a team member of `agentId` (PortalSignIn.TeamMemberAsync,
    // which AccountController calls once the member's password is accepted): a new member, signed in.
    private static async Task<ClaimsPrincipal> TeamMemberSessionAsync(TestDatabase testDb, int agentId)
    {
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, agentId, $"helper-{agentId}@example.test");
        await using var db = testDb.CreateContext();
        var member = await db.TeamMembers.AsNoTracking().SingleAsync(t => t.Id == memberId);
        var owner = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId);
        var recorder = new SignInRecorder();
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<Microsoft.AspNetCore.Authentication.IAuthenticationService>(recorder).BuildServiceProvider()
        };
        await IPRO.Web.Infrastructure.PortalSignIn.TeamMemberAsync(http, member, owner, IPRO.Web.Infrastructure.PortalSignIn.Session(rememberMe: false), null);
        var session = Assert.IsType<ClaimsPrincipal>(recorder.SignedIn);
        Assert.Equal(memberId.ToString(System.Globalization.CultureInfo.InvariantCulture), session.FindFirstValue("TeamMemberId"));
        return session;
    }

    // Keeps the session a sign-in makes, in place of writing a cookie.
    private sealed class SignInRecorder : Microsoft.AspNetCore.Authentication.IAuthenticationService
    {
        public ClaimsPrincipal? SignedIn { get; private set; }

        public Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) =>
            Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, Microsoft.AspNetCore.Authentication.AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, Microsoft.AspNetCore.Authentication.AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, Microsoft.AspNetCore.Authentication.AuthenticationProperties? properties)
        {
            SignedIn = principal;
            return Task.CompletedTask;
        }
        public Task SignOutAsync(HttpContext context, string? scheme, Microsoft.AspNetCore.Authentication.AuthenticationProperties? properties) => Task.CompletedTask;
    }

    // This connection gives up on a row lock after one second, in place of the server's 50 (as a busy save would
    // make it do, only sooner). The connection is kept open so the setting stays with it.
    private static async Task WaitOneSecondForLocksAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("SET SESSION innodb_lock_wait_timeout = 1");
    }

    private static ClientInvoicesController Invoices(IPRODbContext db, int agentId, IEmailService email) =>
        Lock583.Prepare(new ClientInvoicesController(db, new Lock583.GrantAll(), new ClientInvoiceService(new UnitOfWork(db)), email,
            new ConfigurationBuilder().Build()), Adviser(agentId));

    private static SupportController Support(IPRODbContext db, int agentId, IEmailService email, IConfiguration config) =>
        Lock583.Prepare(new SupportController(db, email, config, NullLogger<SupportController>.Instance), Adviser(agentId));

    private static IFormFile Csv(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return new FormFile(new MemoryStream(bytes), 0, bytes.Length, "file", "clients.csv");
    }

    private static async Task<int> SeedClientAsync(TestDatabase testDb, int agentId, string email)
    {
        await using var db = testDb.CreateContext();
        var client = new Client { AgentUserId = agentId, FirstName = "Kim", LastName = "Reader", Email = email, Country = "Canada" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    // An invoice of a new client: a draft not yet sent, or (Sent, due in the past) one a reminder can go for.
    private static async Task<int> SeedInvoiceAsync(TestDatabase testDb, int agentId, ClientInvoiceStatus status, int dueInDays)
    {
        await using var db = testDb.CreateContext();
        var client = new Client { AgentUserId = agentId, FirstName = "Ava", LastName = "Example", Email = $"{Guid.NewGuid():N}"[..12] + "@example.test", Country = "Canada" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        var invoice = new ClientInvoice
        {
            AgentUserId = agentId, ClientId = client.Id,
            DocumentType = ClientInvoiceDocumentType.Invoice, Status = status,
            DocumentNumber = $"B31-{Guid.NewGuid():N}"[..20], Total = 120m, Currency = "CAD",
            ViewToken = Guid.NewGuid().ToString("N"),
            IssueDate = DateTime.UtcNow.Date.AddDays(-15), DueDate = DateTime.UtcNow.Date.AddDays(dueInDays),
            SentAt = status == ClientInvoiceStatus.Sent ? DateTime.UtcNow.AddDays(-15) : null
        };
        db.ClientInvoices.Add(invoice);
        await db.SaveChangesAsync();
        return invoice.Id;
    }

    // The account has already sent `sent` of this purpose in the hour that began a minute ago.
    private static async Task UseUpAsync(TestDatabase testDb, int agentId, string purpose, int sent)
    {
        await using var db = testDb.CreateContext();
        db.AdviserSendAllowances.Add(new AdviserSendAllowance
        {
            AgentUserId = agentId, Purpose = purpose, WindowStartedAt = DateTime.UtcNow.AddMinutes(-1),
            SentInWindow = sent, LastSentAt = DateTime.UtcNow.AddMinutes(-1)
        });
        await db.SaveChangesAsync();
    }

    private static async Task<int> SentAsync(TestDatabase testDb, int agentId, string purpose)
    {
        await using var db = testDb.CreateContext();
        return await AdviserSendAllowances.SentInWindowAsync(db, agentId, purpose);
    }

    private static async Task<string?> InviteTokenAsync(TestDatabase testDb, int clientId)
    {
        await using var db = testDb.CreateContext();
        return await db.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => c.PortalInviteToken).SingleAsync();
    }

    private sealed class RecordingEmail : IEmailService
    {
        public List<string> To { get; } = new();
        // The provider says no (a mailbox that does not exist): asked, recorded here, not sent.
        public bool Refuse { get; set; }
        public async Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            (await SendDetailedAsync(toEmail, toName, subject, htmlBody, textBody, customArgs, replyToEmail, replyToName, listUnsubscribeUrl)).Success;
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            To.Add(toEmail);
            return Task.FromResult(Refuse ? EmailSendResult.Failed("The mailbox does not exist.") : EmailSendResult.Sent($"test-{To.Count}"));

        }
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }
}
