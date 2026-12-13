using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.ApplicationInsights.DataContracts;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using H = IPRO.IntegrationTests.SiteHandoverReturn572Tests;
using MemoryBlob = IPRO.IntegrationTests.BuilderImport571Tests.MemoryBlob;

namespace IPRO.IntegrationTests;

// TODO 748: what four findings of the whole-code audit (683, 2026-11-26) still had open after batch 31.
//   X02-03  the one-to-one emails batch 31 left uncounted: the answer to a client's appointment request, the
//           owner's "payment details changed" email, the old address told of a client's new portal email, the
//           notice to iPro's staff of a site sent from the builder; and one client is not sent a testimonial
//           request twice in two minutes
//   X03-01  a client's own name is saved from the portal without control characters
//   X04-02  an email address in text on its way to the monitoring logs becomes "[email]"; the drip step's log
//           line names its recipient by the masked form
//   X04-03  log lines print what the provider answered, not the sentence an adviser reads
public class Remainders748EmailTests
{
    // ================================================================ X02-03: testimonial requests, per client

    [Fact]
    public async Task One_client_is_not_emailed_a_testimonial_request_twice_in_two_minutes_and_another_client_is_not_held_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "r748-tst", "r748-tst@example.test");
        var ivyId = await SeedClientAsync(testDb, agentId, "ivy-r748@example.test");
        var noahId = await SeedClientAsync(testDb, agentId, "noah-r748@example.test");
        var email = new TestEmailRecorder();

        await using (var db = testDb.CreateContext())
        {
            var controller = Testimonials(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.RequestFromClient(ivyId));
            Assert.Null(controller.TempData["Error"]);
            Assert.Equal("Testimonial request sent to ivy-r748@example.test.", controller.TempData["Success"]);
        }
        Assert.Single(email.Sent);

        // Pressed again straight away: refused in a plain sentence, nothing sent, and the hour's count not touched.
        await using (var db = testDb.CreateContext())
        {
            var controller = Testimonials(db, agentId, email);
            var back = Assert.IsType<RedirectToActionResult>(await controller.RequestFromClient(ivyId));
            Assert.Equal("Details", back.ActionName);
            Assert.Equal("A testimonial request was emailed to this client a moment ago. Please wait two minutes before sending another.", controller.TempData["Error"]);
            Assert.Null(controller.TempData["Success"]);
        }
        Assert.Single(email.Sent);
        Assert.Equal(1, await SentAsync(testDb, agentId, AdviserSendAllowances.TestimonialRequest));

        // Another client of the same account is asked at once.
        await using (var db = testDb.CreateContext())
        {
            var controller = Testimonials(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.RequestFromClient(noahId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(2, email.Sent.Count);
        Assert.Equal("noah-r748@example.test", email.Sent[1].To);

        // Two minutes on, the first client can be asked again.
        await AWhileAgoAsync(testDb, agentId, AdviserSendAllowances.TestimonialRequestTo(ivyId), AdviserSendAllowances.SameRecipientGap + TimeSpan.FromSeconds(1));
        await using (var db = testDb.CreateContext())
        {
            var controller = Testimonials(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.RequestFromClient(ivyId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(3, email.Sent.Count);
        Assert.Equal(3, await SentAsync(testDb, agentId, AdviserSendAllowances.TestimonialRequest));
    }

    [Fact]
    public async Task A_testimonial_request_that_did_not_go_does_not_hold_the_next_one_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "r748-tst2", "r748-tst2@example.test");
        var refusedId = await SeedClientAsync(testDb, agentId, "tess-r748@example.test");
        var overId = await SeedClientAsync(testDb, agentId, "uma-r748@example.test");

        // The provider refuses it: the adviser corrects the address and sends again without waiting.
        var refusing = new TestEmailRecorder { Answer = EmailSendResult.Failed(EmailSendText.Refused, "Status: 400 InvalidRecipient") };
        await using (var db = testDb.CreateContext())
        {
            var controller = Testimonials(db, agentId, refusing);
            Assert.IsType<RedirectToActionResult>(await controller.RequestFromClient(refusedId));
            var said = Assert.IsType<string>(controller.TempData["Error"]);
            Assert.StartsWith("The testimonial request could not be sent to", said);
            Assert.DoesNotContain("InvalidRecipient", said);   // the provider's own words are for the logs
        }
        var email = new TestEmailRecorder();
        await using (var db = testDb.CreateContext())
        {
            var controller = Testimonials(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.RequestFromClient(refusedId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Single(email.Sent);

        // The hour's sixty used up: refused for that, and when the hour is over the client is asked at once
        // (the refused press did not start their two minutes).
        await using (var db = testDb.CreateContext())
        {
            await db.AdviserSendAllowances.Where(a => a.AgentUserId == agentId && a.Purpose == AdviserSendAllowances.TestimonialRequest)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.SentInWindow, AdviserSendAllowances.TestimonialRequestsAnHour));
            var controller = Testimonials(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.RequestFromClient(overId));
            Assert.Equal(AdviserSendAllowances.HourlyRefusal(60, "testimonial requests"), controller.TempData["Error"]);
        }
        Assert.Single(email.Sent);
        await AWhileAgoAsync(testDb, agentId, AdviserSendAllowances.TestimonialRequest, TimeSpan.FromMinutes(61));
        await using (var db = testDb.CreateContext())
        {
            var controller = Testimonials(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.RequestFromClient(overId));
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(2, email.Sent.Count);
    }

    [Fact]
    public void The_two_minutes_of_one_client_are_kept_on_a_row_of_their_own_that_fits_the_column()
    {
        Assert.Equal("testimonial-request-c42", AdviserSendAllowances.TestimonialRequestTo(42));
        Assert.NotEqual(AdviserSendAllowances.TestimonialRequestTo(1), AdviserSendAllowances.TestimonialRequestTo(11));
        // Purpose is varchar(40): the longest id still fits.
        Assert.InRange(AdviserSendAllowances.TestimonialRequestTo(int.MaxValue).Length, 1, 40);
        Assert.InRange(AdviserSendAllowances.PortalEmailChange(int.MaxValue).Length, 1, 40);
        foreach (var purpose in new[] { AdviserSendAllowances.PortalRequestReply, AdviserSendAllowances.PaymentChangeNotice, AdviserSendAllowances.BuilderStaffNotice })
            Assert.InRange(purpose.Length, 1, 40);
    }

    // ================================================================ X02-03: answers to appointment requests

    [Fact]
    public async Task Answers_to_appointment_requests_stop_being_emailed_at_two_hundred_an_hour_and_the_answer_itself_stands()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "r748-req", "r748-req@example.test");
        var otherId = await Lock583.SeedAgentAsync(testDb, "r748-req2", "r748-req2@example.test");
        var avaId = await SeedClientAsync(testDb, agentId, "ava-r748@example.test");
        var benId = await SeedClientAsync(testDb, agentId, "ben-r748@example.test");
        var calId = await SeedClientAsync(testDb, agentId, "cal-r748@example.test");
        var theirClientId = await SeedClientAsync(testDb, otherId, "dee-r748@example.test");
        var avaFirst = await SeedRequestAsync(testDb, avaId);
        var avaSecond = await SeedRequestAsync(testDb, avaId);
        var bens = await SeedRequestAsync(testDb, benId);
        var cals = await SeedRequestAsync(testDb, calId);
        var theirs = await SeedRequestAsync(testDb, theirClientId);
        Assert.Equal(200, AdviserSendAllowances.PortalRequestRepliesAnHour);
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.PortalRequestReply, AdviserSendAllowances.PortalRequestRepliesAnHour - 2);
        var when = new DateTime(2027, 1, 12, 10, 0, 0);
        var email = new TestEmailRecorder();

        // Two requests of ONE client answered one after the other: each is one press and one email, and neither is
        // held back (there is no wait between answers to the same client).
        foreach (var requestId in new[] { avaFirst, avaSecond })
        {
            await using var db = testDb.CreateContext();
            var controller = Requests(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Schedule(requestId, when));
            Assert.Equal("Appointment scheduled.", controller.TempData["Success"]);
            Assert.Null(controller.TempData["Warning"]);
        }
        Assert.Equal(2, email.Sent.Count);
        Assert.Equal(200, await SentAsync(testDb, agentId, AdviserSendAllowances.PortalRequestReply));

        // Past the hour's number: the appointment is scheduled all the same, no email goes, and the adviser is told.
        await using (var db = testDb.CreateContext())
        {
            var controller = Requests(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Schedule(bens, when));
            var said = Assert.IsType<string>(controller.TempData["Warning"]);
            Assert.StartsWith("Appointment scheduled. No confirmation was emailed: your account has emailed 200 answers to appointment requests in the last hour", said);
            Assert.Contains(PortalRequestsController.RepliesUsedUp, said);
            Assert.EndsWith("Let Kim know another way.", said);
            Assert.Null(controller.TempData["Success"]);
            Assert.Null(controller.TempData["Error"]);
        }
        Assert.Equal(2, email.Sent.Count);
        Assert.Equal(PortalAppointmentRequestStatus.Scheduled, await StatusAsync(testDb, bens));

        // A refusal is counted with the confirmations, and the request stays declined.
        await using (var db = testDb.CreateContext())
        {
            var controller = Requests(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Decline(cals));
            var said = Assert.IsType<string>(controller.TempData["Warning"]);
            Assert.StartsWith("Request declined. No email was sent: your account has emailed 200", said);
            Assert.Null(controller.TempData["Success"]);
        }
        Assert.Equal(2, email.Sent.Count);
        Assert.Equal(PortalAppointmentRequestStatus.Declined, await StatusAsync(testDb, cals));

        // Another account has its own two hundred.
        await using (var db = testDb.CreateContext())
        {
            var controller = Requests(db, otherId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Schedule(theirs, when));
            Assert.Equal("Appointment scheduled.", controller.TempData["Success"]);
        }
        Assert.Equal(3, email.Sent.Count);
        Assert.Equal("dee-r748@example.test", email.Sent[2].To);

        // When the hour is over the account's answers are emailed again.
        await AWhileAgoAsync(testDb, agentId, AdviserSendAllowances.PortalRequestReply, TimeSpan.FromMinutes(61));
        var later = await SeedRequestAsync(testDb, benId);
        await using (var db = testDb.CreateContext())
        {
            var controller = Requests(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.Decline(later));
            Assert.Equal("Request declined.", controller.TempData["Success"]);
        }
        Assert.Equal(4, email.Sent.Count);
    }

    // ================================================================ X02-03: the owner's payment-details email

    [Fact]
    public async Task The_owners_payment_change_email_stops_at_twenty_an_hour_and_the_save_still_stands()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "r748-pay", "r748-pay@example.test");
        var otherId = await Lock583.SeedAgentAsync(testDb, "r748-pay2", "r748-pay2@example.test");
        Assert.Equal(20, AdviserSendAllowances.PaymentChangeNoticesAnHour);
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.PaymentChangeNotice, AdviserSendAllowances.PaymentChangeNoticesAnHour - 1);
        var email = new TestEmailRecorder();
        var log = new RecordingLogger();

        // The twentieth change of the hour is told.
        await using (var db = testDb.CreateContext())
        {
            var controller = Payments(db, agentId, email, log);
            Assert.IsType<RedirectToActionResult>(await controller.Save(new PaymentsForm { ETransferEmail = "first-r748@example.test" }));
            Assert.NotNull(controller.TempData["Success"]);
        }
        Assert.Single(email.Sent);
        Assert.Equal("r748-pay@example.test", email.Sent[0].To);

        // The next change straight after is saved, and not emailed; the log says why.
        await using (var db = testDb.CreateContext())
        {
            var controller = Payments(db, agentId, email, log);
            Assert.IsType<RedirectToActionResult>(await controller.Save(new PaymentsForm { ETransferEmail = "second-r748@example.test" }));
            Assert.NotNull(controller.TempData["Success"]);
            Assert.Null(controller.TempData["Error"]);
            Assert.Equal("second-r748@example.test", await db.AgentPaymentMethods.AsNoTracking()
                .Where(m => m.AgentUserId == agentId && m.Method == PaymentMethodKinds.ETransfer).Select(m => m.Value).SingleAsync());
        }
        Assert.Single(email.Sent);
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("was not sent: the account has had 20 of them in the last hour"));

        // Another account's change is told.
        await using (var db = testDb.CreateContext())
        {
            var controller = Payments(db, otherId, email, log);
            Assert.IsType<RedirectToActionResult>(await controller.Save(new PaymentsForm { ETransferEmail = "third-r748@example.test" }));
        }
        Assert.Equal(2, email.Sent.Count);
        Assert.Equal("r748-pay2@example.test", email.Sent[1].To);

        // When the hour is over the first account is told again.
        await AWhileAgoAsync(testDb, agentId, AdviserSendAllowances.PaymentChangeNotice, TimeSpan.FromMinutes(61));
        await using (var db = testDb.CreateContext())
        {
            var controller = Payments(db, agentId, email, log);
            Assert.IsType<RedirectToActionResult>(await controller.Save(new PaymentsForm { ETransferEmail = "fourth-r748@example.test" }));
        }
        Assert.Equal(3, email.Sent.Count);
    }

    // ================================================================ X02-03: a client's portal email

    [Fact]
    public async Task A_client_changes_their_portal_email_three_times_an_hour_at_most_and_a_refused_change_changes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "r748-prof", "r748-prof@example.test");
        const string password = "Portal-Pass-748";
        var kimId = await Lock583.SeedClientAsync(testDb, agentId, "kim-r748@example.test", password);
        var noahId = await Lock583.SeedClientAsync(testDb, agentId, "noah-p-r748@example.test", password);
        Assert.Equal(3, AdviserSendAllowances.PortalEmailChangesAnHour);
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.PortalEmailChange(kimId), AdviserSendAllowances.PortalEmailChangesAnHour - 1);
        var email = new TestEmailRecorder();

        // The third change of the hour goes, and the address being left is told.
        await using (var db = testDb.CreateContext())
        {
            var result = await Profile(db, kimId, email).Index(Form("kim-b-r748@example.test", password));
            Assert.IsType<RedirectToActionResult>(result);
        }
        Assert.Single(email.Sent);
        Assert.Equal("kim-r748@example.test", email.Sent[0].To);

        // The fourth is refused in a plain sentence: the sign-in address stays, and nobody is emailed.
        await using (var db = testDb.CreateContext())
        {
            var result = await Profile(db, kimId, email).Index(Form("someone-else-r748@example.test", password));
            Assert.IsType<ViewResult>(result);
            Assert.Equal(ClientPortalProfileController.TooManyEmailChanges, Lock583.Error(result));
            Assert.StartsWith("Your email was changed a few times in the last hour", ClientPortalProfileController.TooManyEmailChanges);
        }
        Assert.Single(email.Sent);
        Assert.Equal("kim-b-r748@example.test", await ClientEmailAsync(testDb, kimId));

        // Saving the rest of the page with the email as it is still works, and is not counted.
        await using (var db = testDb.CreateContext())
        {
            var form = Form("kim-b-r748@example.test", null);
            form.City = "Guelph";
            Assert.IsType<RedirectToActionResult>(await Profile(db, kimId, email).Index(form));
        }
        Assert.Equal(3, await SentAsync(testDb, agentId, AdviserSendAllowances.PortalEmailChange(kimId)));

        // Another client of the same adviser has their own three.
        await using (var db = testDb.CreateContext())
        {
            Assert.IsType<RedirectToActionResult>(await Profile(db, noahId, email).Index(Form("noah-q-r748@example.test", password)));
        }
        Assert.Equal(2, email.Sent.Count);
        Assert.Equal("noah-p-r748@example.test", email.Sent[1].To);

        // A wrong password is turned down for that, and does not use up a change.
        await using (var db = testDb.CreateContext())
        {
            var result = await Profile(db, noahId, email).Index(Form("noah-z-r748@example.test", "not-the-password"));
            Assert.Equal("Enter your current password to change your email.", Lock583.Error(result));
        }
        Assert.Equal(1, await SentAsync(testDb, agentId, AdviserSendAllowances.PortalEmailChange(noahId)));

        // When the hour is over the first client can change it again.
        await AWhileAgoAsync(testDb, agentId, AdviserSendAllowances.PortalEmailChange(kimId), TimeSpan.FromMinutes(61));
        await using (var db = testDb.CreateContext())
        {
            Assert.IsType<RedirectToActionResult>(await Profile(db, kimId, email).Index(Form("kim-c-r748@example.test", password)));
        }
        Assert.Equal("kim-c-r748@example.test", await ClientEmailAsync(testDb, kimId));
        Assert.Equal(3, email.Sent.Count);
    }

    // ================================================================ X03-01: the client's own name

    [Fact]
    public async Task A_name_saved_from_the_client_portal_has_no_control_characters_and_a_name_of_nothing_else_is_asked_for()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "r748-name", "r748-name@example.test");
        var clientId = await Lock583.SeedClientAsync(testDb, agentId, "kim-n-r748@example.test", "Portal-Pass-748");
        var email = new TestEmailRecorder();
        // Built from their numbers, so no editor or tool turns them into something else on the way here.
        string cr = ((char)13).ToString(), lf = ((char)10).ToString(), tab = ((char)9).ToString(), soh = ((char)1).ToString();
        var lineSeparator = ((char)0x2028).ToString();

        await using (var db = testDb.CreateContext())
        {
            var form = Form("kim-n-r748@example.test", null);
            form.FirstName = "  Kim" + cr + lf + "Bcc: x  ";
            form.LastName = "Rea" + tab + "der" + lineSeparator + "Jr" + soh;
            Assert.IsType<RedirectToActionResult>(await Profile(db, clientId, email).Index(form));
        }
        await using (var db = testDb.CreateContext())
        {
            var saved = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
            Assert.Equal("Kim  Bcc: x", saved.FirstName);   // each one became a space; the ends are trimmed
            Assert.Equal("Rea der Jr", saved.LastName);
            Assert.False((saved.FirstName + saved.LastName).Any(c => char.IsControl(c)));
        }

        // A name with nothing in it but such characters is not saved as an empty one.
        await using (var db = testDb.CreateContext())
        {
            var form = Form("kim-n-r748@example.test", null);
            form.FirstName = soh + tab;
            var result = await Profile(db, clientId, email).Index(form);
            Assert.IsType<ViewResult>(result);
            Assert.Equal("Enter your first name.", Lock583.Error(result));
        }
        await using (var db = testDb.CreateContext())
            Assert.Equal("Kim  Bcc: x", (await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId)).FirstName);

        // An ordinary name is saved as typed.
        await using (var db = testDb.CreateContext())
        {
            var form = Form("kim-n-r748@example.test", null);
            form.FirstName = "Mary-Jo";
            form.LastName = "O'Neil Smith";
            Assert.IsType<RedirectToActionResult>(await Profile(db, clientId, email).Index(form));
        }
        await using (var db = testDb.CreateContext())
        {
            var saved = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
            Assert.Equal(("Mary-Jo", "O'Neil Smith"), (saved.FirstName, saved.LastName));
        }
        Assert.Empty(email.Sent);
    }

    // ================================================================ X02-03: the builder's notice to iPro's staff

    [Fact]
    public async Task The_staff_notice_of_a_site_sent_from_the_builder_is_counted_for_the_account_and_the_package_waits_either_way()
    {
        Assert.Equal(6, AdviserSendAllowances.BuilderStaffNoticesAnHour);

        // The sixth of the hour: iPro's mailbox is told.
        var told = await SendFromBuilderAsync(AdviserSendAllowances.BuilderStaffNoticesAnHour - 1);
        Assert.Equal(StatusCodes.Status202Accepted, told.Status);
        Assert.Single(told.Email.Sent);
        Assert.Equal("staff@example.test", told.Email.Sent[0].To);
        Assert.Equal(6, told.Counted);
        Assert.Equal(1, told.Waiting);

        // Past it: the adviser's send is accepted exactly as before and the package waits for review; only the
        // email is not sent, and the log says so.
        var quiet = await SendFromBuilderAsync(AdviserSendAllowances.BuilderStaffNoticesAnHour);
        Assert.Equal(StatusCodes.Status202Accepted, quiet.Status);
        Assert.Empty(quiet.Email.Sent);
        Assert.Equal(1, quiet.Waiting);
        Assert.Contains(quiet.Log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("was not sent: agent") && l.Text.Contains("has had 6 of them in the last hour"));
    }

    // ================================================================ X04-02: addresses in scrubbed text

    [Theory]
    [InlineData("Mailbox jane.doe+tag@mail.example.co.uk does not exist.", "Mailbox [email] does not exist.")]
    [InlineData("Recipient <kim_lee@example.test>, rejected", "Recipient <[email]>, rejected")]
    [InlineData("Azure.RequestFailedException: Invalid recipient 'pat-o@example.test'. Status: 400 (Bad Request)", "Azure.RequestFailedException: Invalid recipient '[email]'. Status: 400 (Bad Request)")]
    [InlineData("to=first@example.test;second@example.test", "to=[email];[email]")]
    [InlineData("Sent to kim@example.test.", "Sent to [email].")]
    [InlineData("KIM@EXAMPLE.TEST", "[email]")]
    [InlineData("(a.b%c@x-y.example.test)", "([email])")]
    [InlineData("smtp; 550 5.1.1 <no.such.user@example.test>: Recipient address rejected", "smtp; 550 5.1.1 <[email]>: Recipient address rejected")]
    [InlineData("first.last@sub.example.test:25 refused", "[email]:25 refused")]
    public void An_email_address_in_scrubbed_text_becomes_a_fixed_token(string text, string expected)
    {
        Assert.Equal("[email]", SensitiveTelemetry.EmailToken);
        Assert.Equal(expected, SensitiveTelemetry.ScrubText(text));
    }

    [Theory]
    [InlineData("user@")]
    [InlineData("@handle said so")]
    [InlineData("a@b")]
    [InlineData("git@localhost")]
    [InlineData("user@ example.test")]
    [InlineData("WHERE `c`.`Email` = @p0 AND `c`.`Id` = @__id_0")]
    [InlineData("pkg@1.2.3")]
    [InlineData("p***@example.com [agent_id=7, client_id=12]")]
    [InlineData("/img/logo@2x.png")]
    [InlineData("Status: 429 (Too Many Requests)")]
    [InlineData("")]
    public void Text_that_is_not_an_address_is_left_as_it_is(string text)
    {
        Assert.Equal(text, SensitiveTelemetry.ScrubText(text));
    }

    [Fact]
    public void The_scrub_reaches_log_lines_errors_and_their_properties_and_keeps_what_it_did_before()
    {
        var trace = new TraceTelemetry("Send failed for kim@example.test: mailbox full");
        trace.Properties["Reason"] = "550 <kim@example.test> rejected";
        trace.Properties["Recipient"] = EmailSendText.Recipient("kim@example.test");
        new SensitiveDataTelemetryInitializer().Initialize(trace);
        Assert.Equal("Send failed for [email]: mailbox full", trace.Message);
        Assert.Equal("550 <[email]> rejected", trace.Properties["Reason"]);
        // The masked form iPro's own lines use is what support reads: it stays.
        Assert.Equal("k***@example.test", trace.Properties["Recipient"]);

        var error = new ExceptionTelemetry(new InvalidOperationException("boom")) { Message = "Recipient pat@example.test refused on /invoice/INVTOKEN748" };
        new IPRO.Admin.Infrastructure.SensitiveDataTelemetryInitializer().Initialize(error);
        Assert.Equal("Recipient [email] refused on /invoice/REDACTED", error.Message);

        // A searched-for address in a query is still replaced whole, as before.
        Assert.Equal("/Reports/Revenue?from=2026-11-01&q=REDACTED&page=3", SensitiveTelemetry.ScrubText("/Reports/Revenue?from=2026-11-01&q=jane@example.test&page=3"));
        Assert.Equal("GET /t/c/news/REDACTED?s=REDACTED", SensitiveTelemetry.ScrubText("GET /t/c/news/TRACK748?s=SIG748"));
    }

    [Fact]
    public void The_scrub_stays_fast_on_long_text_made_to_be_slow()
    {
        SensitiveTelemetry.ScrubText("warm-up kim@example.test");   // the pattern is built on first use
        var hostile = new[]
        {
            new string('a', 200_000),
            new string('a', 100_000) + "@",
            string.Concat(Enumerable.Repeat("a@", 100_000)),
            string.Concat(Enumerable.Repeat("a.", 100_000)) + "@" + string.Concat(Enumerable.Repeat("a-.", 60_000)),
            string.Concat(Enumerable.Repeat("a@b.", 50_000)),
            new string('a', 100_000) + "@" + new string('b', 100_000),
            string.Concat(Enumerable.Repeat("x@y.zz ", 30_000))
        };
        foreach (var text in hostile)
        {
            var clock = Stopwatch.StartNew();
            var scrubbed = SensitiveTelemetry.ScrubText(text);
            clock.Stop();
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"{text.Length} characters took {clock.Elapsed.TotalSeconds:0.0} s");
            Assert.NotNull(scrubbed);
        }
        // No address in these three: nothing is changed.
        Assert.Equal(hostile[0], SensitiveTelemetry.ScrubText(hostile[0]));
        Assert.Equal(hostile[1], SensitiveTelemetry.ScrubText(hostile[1]));
        Assert.Equal(hostile[2], SensitiveTelemetry.ScrubText(hostile[2]));
        // And every one of thirty thousand is replaced.
        Assert.Equal(string.Concat(Enumerable.Repeat("[email] ", 30_000)), SensitiveTelemetry.ScrubText(hostile[6]));
    }

    [Fact]
    public void The_drip_steps_log_line_names_its_recipient_by_the_masked_form()
    {
        var source = Lock583.Read(@"src\IPRO.Email\NewsLetterDispatcher.cs");
        Assert.DoesNotContain("sent to {Email}", source);
        Assert.Contains("sent to {Recipient}. Success: {Success}\", stepIndex, campaignId, EmailSendText.Recipient(toEmail, customArgs), result.Success);", source);
        // What that writes: the first character, the mail domain and the ids, never the address.
        var written = EmailSendText.Recipient("kim.reader@example.test", new Dictionary<string, string> { ["drip_campaign_id"] = "12", ["ipro_entity"] = "drip_step" });
        Assert.StartsWith("k***@example.test", written);
        Assert.Contains("drip_campaign_id=12", written);
        Assert.DoesNotContain("kim.reader", written);
    }

    // ================================================================ X04-03: what the logs say of a failed send

    [Theory]
    [InlineData(@"src\IPRO.Admin\Controllers\AgentsController.cs")]
    [InlineData(@"src\IPRO.Admin\Controllers\SupportTicketsController.cs")]
    [InlineData(@"src\IPRO.Scheduler\FollowUpReminderJob.cs")]
    [InlineData(@"src\IPRO.Scheduler\SuspendedAccountReviewJob.cs")]
    [InlineData(@"src\IPRO.Scheduler\TemplateRetiredNoticeJob.cs")]
    [InlineData(@"src\IPRO.Scheduler\UnsubscribeNoticeJob.cs")]
    [InlineData(@"src\IPRO.Scheduler\CancelledAccountsDueJob.cs")]
    [InlineData(@"src\IPRO.Scheduler\DidYouKnowEmailDispatchJob.cs")]
    [InlineData(@"src\IPRO.Web\Controllers\AccountController.cs")]
    [InlineData(@"src\IPRO.Web\Controllers\PaymentsController.cs")]
    [InlineData(@"src\IPRO.Web\Controllers\TeamController.cs")]
    [InlineData(@"src\IPRO.Web\Infrastructure\AppointmentMoveNotifier.cs")]
    [InlineData(@"src\IPRO.Web\Infrastructure\ClientPortalActivity.cs")]
    [InlineData(@"src\IPRO.Web\Infrastructure\SignInLockNotices.cs")]
    [InlineData(@"src\IPRO.Web\Infrastructure\TwoStepNotices.cs")]
    public void No_log_line_about_a_failed_email_prints_the_sentence_an_adviser_reads(string file)
    {
        var source = Lock583.Read(file);
        // A log call whose arguments end with the send result's Message (the argument lists here hold no ';').
        Assert.Empty(Regex.Matches(source, @"Log(?:Information|Warning|Error)\([^;]*,\s*(?:result|sent|emailSent)\.Message\);")
            .Select(m => m.Value));
        Assert.Contains(".DetailOrMessage", source);
    }

    [Fact]
    public async Task A_notice_the_provider_refused_is_logged_with_the_providers_answer()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "r748-log", "r748-log@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "lou-r748@example.test");
        var email = new TestEmailRecorder { Answer = EmailSendResult.Failed(EmailSendText.Refused, "Status: 400 InvalidRecipientDomain") };
        var log = new RecordingLogger();

        await using var db = testDb.CreateContext();
        await ClientPortalActivity.NotifyAdviserAsync(db, email, Lock583.Config, clientId, ClientPortalActivity.Kind.Message, log);

        Assert.Single(email.Sent);
        var line = Assert.Single(log.Lines, l => l.Level == LogLevel.Warning);
        Assert.Contains("was not sent: Status: 400 InvalidRecipientDomain", line.Text);
        Assert.DoesNotContain(EmailSendText.Refused, line.Text);
        // With nothing more from the provider than the sentence, the sentence is what is logged.
        Assert.Equal(EmailSendText.Busy, EmailSendResult.FailedTransient(EmailSendText.Busy).DetailOrMessage);
    }

    // ================================================================ the harness

    private static IPAddress FreshAddress() => IPAddress.Parse($"198.18.{Random.Shared.Next(1, 255)}.{Random.Shared.Next(1, 255)}");

    private static ClaimsPrincipal Adviser(int agentId) =>
        Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    private static EmailConsentService Consent(IPRODbContext db) =>
        new(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());

    private static TestimonialsController Testimonials(IPRODbContext db, int agentId, IEmailService email) =>
        Lock583.Prepare(new TestimonialsController(db, new Lock583.GrantAll(), email, Lock583.Config, Consent(db)), Adviser(agentId));

    private static PortalRequestsController Requests(IPRODbContext db, int agentId, IEmailService email) =>
        Lock583.Prepare(new PortalRequestsController(db, email, new Lock583.GrantAll(), Lock583.Config), Adviser(agentId));

    private static PaymentsController Payments(IPRODbContext db, int agentId, IEmailService email, RecordingLogger log) =>
        Lock583.Prepare(new PaymentsController(db, new NoStripe(), new Lock583.GrantAll(), Lock583.Config, new EphemeralDataProtectionProvider(),
            email, log.For<PaymentsController>()), Adviser(agentId));

    // The client's own My Information page, signed in as that client from an address no other test uses.
    private static ClientPortalProfileController Profile(IPRODbContext db, int clientId, IEmailService email)
    {
        var signedIn = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, clientId.ToString(System.Globalization.CultureInfo.InvariantCulture)) }, "ClientPortal"));
        var controller = Lock583.Prepare(new ClientPortalProfileController(db, Consent(db), new PasswordHasher<Client>(), email), signedIn);
        controller.HttpContext.Connection.RemoteIpAddress = FreshAddress();
        return controller;
    }

    private static PortalProfileViewModel Form(string email, string? password) =>
        new() { FirstName = "Kim", LastName = "Reader", Email = email, CurrentPassword = password };

    private static async Task<int> SeedClientAsync(TestDatabase testDb, int agentId, string email)
    {
        await using var db = testDb.CreateContext();
        var client = new Client { AgentUserId = agentId, FirstName = "Kim", LastName = "Reader", Email = email, Country = "Canada" };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    private static async Task<int> SeedRequestAsync(TestDatabase testDb, int clientId)
    {
        await using var db = testDb.CreateContext();
        var request = new PortalAppointmentRequest { ClientId = clientId, Notes = "About my plan", PreferredDate = new DateTime(2027, 1, 12) };
        db.PortalAppointmentRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    private static async Task<PortalAppointmentRequestStatus> StatusAsync(TestDatabase testDb, int requestId)
    {
        await using var db = testDb.CreateContext();
        return await db.PortalAppointmentRequests.AsNoTracking().Where(r => r.Id == requestId).Select(r => r.Status).SingleAsync();
    }

    private static async Task<string> ClientEmailAsync(TestDatabase testDb, int clientId)
    {
        await using var db = testDb.CreateContext();
        return await db.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => c.Email).SingleAsync();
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

    // The row's window and last send are moved back, as if that long had passed since.
    private static async Task AWhileAgoAsync(TestDatabase testDb, int agentId, string purpose, TimeSpan ago)
    {
        await using var db = testDb.CreateContext();
        var then = DateTime.UtcNow - ago;
        var moved = await db.AdviserSendAllowances.Where(a => a.AgentUserId == agentId && a.Purpose == purpose)
            .ExecuteUpdateAsync(u => u.SetProperty(a => a.WindowStartedAt, then).SetProperty(a => a.LastSentAt, (DateTime?)then));
        Assert.Equal(1, moved);
    }

    private static async Task<int> SentAsync(TestDatabase testDb, int agentId, string purpose)
    {
        await using var db = testDb.CreateContext();
        return await AdviserSendAllowances.SentInWindowAsync(db, agentId, purpose);
    }

    // One site sent from the builder for iPro's staff to review, in a database of its own, by an adviser whose
    // account has already had `noticesThisHour` staff notices in the hour. As Batch31ETests sends one.
    private static async Task<(int? Status, TestEmailRecorder Email, RecordingLogger Log, int Counted, int Waiting)> SendFromBuilderAsync(int noticesThisHour)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var seeded = await H.SeedFittingSiteAsync(db, blob);
        var agentId = seeded.Site.AgentUserId;
        await BuilderBeta.SetAsync(db, agentId, enabled: true, adviserPublishes: false, "owner");
        var pass = await BuilderBeta.IssuePassAsync(db, seeded.Site, false, DateTime.UtcNow);
        var token = (await BuilderBeta.RedeemPassAsync(db, pass, DateTime.UtcNow)).Granted!.Token;
        db.ChangeTracker.Clear();
        await UseUpAsync(testDb, agentId, AdviserSendAllowances.BuilderStaffNotice, noticesThisHour);

        var email = new TestEmailRecorder();
        var log = new RecordingLogger();
        var file = Assert.IsType<FileContentResult>(await BuilderApi(db, blob, token, null, email, log).Handover());
        var package = H.Return(file.FileContents, t => H.Block(t, "about", 0)["heading"] = "About the bakery");
        var sent = Assert.IsType<ObjectResult>(await BuilderApi(db, blob, token, package, email, log).Return());

        db.ChangeTracker.Clear();
        var waiting = await db.WebsiteBuilderImports.AsNoTracking()
            .CountAsync(i => i.AgentWebsiteId == seeded.Site.Id && i.Status == WebsiteBuilderImportStatus.Pending);
        return (sent.StatusCode, email, log, await SentAsync(testDb, agentId, AdviserSendAllowances.BuilderStaffNotice), waiting);
    }

    private const string ServiceKey = "service-key-for-tests-0123456789abcdef";

    // The builder's server at iPro's door with every feature granted, a staff mailbox set up, and a gate of its own.
    private static BuilderApiController BuilderApi(IPRODbContext db, IBlobStorageService blob, string bearer, byte[]? body, IEmailService email, RecordingLogger log)
    {
        var services = new ServiceCollection().AddSingleton(blob).AddSingleton(email);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["App:BaseUrl"] = "https://portal.example.test/",
            ["Builder:BaseUrl"] = "https://builder.example.test",
            ["Builder:ServiceKey"] = ServiceKey,
            ["Support:NotificationEmail"] = "staff@example.test"
        }).Build();
        var controller = new BuilderApiController(db, new Lock583.GrantAll(), configuration, services.BuildServiceProvider(), new WebRoot(), log.For<BuilderApiController>());
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer " + bearer;
        context.Request.Headers[BuilderApiController.ServiceKeyHeader] = ServiceKey;
        if (body != null)
        {
            context.Request.Body = new MemoryStream(body);
            context.Request.ContentLength = body.Length;
        }
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        controller.IntakeGate = new System.Threading.SemaphoreSlim(1, 1);
        return controller;
    }

    // A web root with nothing in it.
    private sealed class WebRoot : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "ipro-r748-webroot");
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        public string ApplicationName { get; set; } = "IPRO.Web";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Production";
    }

    private sealed class NoStripe : IStripeConnectService
    {
        public bool IsConfigured => false;
        public string BuildAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<StripeConnectedAccount> ExchangeCodeAsync(string code) => throw new NotSupportedException();
        public Task DeauthorizeAsync(string accountId) => throw new NotSupportedException();
    }
}
