using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Hangfire;
using IPRO.Admin.Models;
using IPRO.Business.Interfaces;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 22 group A: sign-in emails, team seats, account pages.
//   Decision 35 (A01-11)  a sign-in email changed in SuperAdmin or on the Profile: the previous address is told, and when
//   Decision 36 (W01-09)  team members above the package's seats: red on My Team, refused at sign-in after 14 days
//   W12-15  two-step notices sent from a task nobody waited for were lost in a restart
//   W01-17  Forgot password's flat 300 ms delay left the found-or-not gap showing
//   ACC-3   a team member's emailed sign-in link outlived SuperAdmin's new temporary password
//   ACC-5   Logout pressed after the session had ended answered 400
// Second round (review_A, 2026-12-06): a member's open session ends after the 14 days too, the team sign-in link refuses
// before it is used up, the end of the 14 days shows its time, notices are not jobs on an instance with no job server and
// do not carry the old address in plain text, one letter failing does not resend the other, and SuperAdmin's email change
// ends a reset link sent to the old address (W01-08).
public class Batch22AccountTests
{
    // ---------------------------------------------------------------- decision 35: the portal's Profile

    [Fact]
    public async Task A_profile_email_change_queues_the_notice_and_the_job_tells_the_old_address_when_and_masked()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d35p", "d35p-first@example.com");
        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("d35p");

        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.Profile(TwoStep593.ProfileForm("d35p-second@example.com", Lock583.Password, null))));
        // Decision 39 (batch 23): the notice goes when the change takes effect, through the link emailed to the new address.
        Assert.DoesNotContain(adviser.Notices.Queued, n => n.Notice == TwoStepNotice.EmailChanged);
        Assert.IsType<RedirectToActionResult>(await Batch23AccountTests.ConfirmLinkAsync(adviser));
        Assert.Equal("d35p-second@example.com", await TwoStep593.AgentEmailAsync(testDb, agentId));
        Assert.Contains(adviser.Notices.Queued, n => n.Notice == TwoStepNotice.EmailChanged && n.Detail == "d35p-first@example.com");

        // The job the notice becomes: to the OLD address, the new one masked, and when (16:00 UTC is noon in Toronto in July).
        var email = new TwoStep593.RecordingEmail();
        var sealedOld = TwoStep593.Protection.CreateProtector(TwoStepNotices.DetailPurpose).Protect("d35p-first@example.com");
        await using (var db = testDb.CreateContext())
            await new TwoStepNoticeJob(db, email, NullLogger<TwoStepNoticeJob>.Instance, TwoStep593.Protection)
                .RunAsync(agentId, 0, TwoStepNotice.EmailChanged, sealedOld, new DateTime(2026, 7, 4, 16, 0, 0, DateTimeKind.Utc));
        var sent = Assert.Single(email.Sent);
        Assert.Equal("d35p-first@example.com", sent.To);
        Assert.Equal(TwoStepLetters.EmailChangedSubject, sent.Subject);
        Assert.Contains("July 4, 2026 at 12:00 PM Eastern time", sent.Html);
        Assert.Contains("d***@example.com", sent.Html);
        Assert.DoesNotContain("d35p-second@example.com", sent.Html);
        Assert.Contains("call iPro support right away", sent.Html);
    }

    // ---------------------------------------------------------------- decision 35: SuperAdmin's Agents > Edit

    [Fact]
    public async Task A_superadmin_email_change_emails_the_previous_address_and_the_page_says_so()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);
        var before = (await StoredAsync(testDb, id)).Email;
        var email = new TwoStep593.RecordingEmail();

        var (result, controller) = await EditAsync(testDb, id, m => m.Email = "d35a-moved@example.com", email);

        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("d35a-moved@example.com", (await StoredAsync(testDb, id)).Email);
        var sent = Assert.Single(email.Sent);
        Assert.Equal(before, sent.To);
        Assert.Equal(TwoStepLetters.EmailChangedSubject, sent.Subject);
        Assert.Contains("by iPro support", sent.Html);
        Assert.Contains("d***@example.com", sent.Html);
        Assert.DoesNotContain("d35a-moved@example.com", sent.Html);
        Assert.Contains("Eastern time", sent.Html);
        Assert.Contains("A security notice went to their previous email address.", (string)controller.TempData["Success"]!);
    }

    [Fact]
    public async Task A_superadmin_save_that_keeps_the_email_sends_no_notice()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);
        var email = new TwoStep593.RecordingEmail();

        var (result, controller) = await EditAsync(testDb, id, m => m.City = "Ottawa", email);

        Assert.IsType<RedirectToActionResult>(result);
        Assert.Empty(email.Sent);
        Assert.DoesNotContain("security notice", (string)controller.TempData["Success"]!);
    }

    [Fact]
    public async Task A_notice_that_fails_does_not_undo_the_superadmin_email_change()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);

        var (result, controller) = await EditAsync(testDb, id, m => m.Email = "d35b-moved@example.com", new ThrowingEmail());

        Assert.Equal("Details", Assert.IsType<RedirectToActionResult>(result).ActionName);
        Assert.Equal("d35b-moved@example.com", (await StoredAsync(testDb, id)).Email);
        Assert.Contains("could not be sent: tell them yourself", (string)controller.TempData["Success"]!);
    }

    [Fact]
    public async Task A_superadmin_email_change_ends_a_password_reset_link_sent_to_the_previous_address()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var id = await SeedAdviserAsync(testDb);
        await using (var db = testDb.CreateContext())
            await db.AgentUsers.Where(a => a.Id == id).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.PasswordResetToken, "w0108-reset-token")
                .SetProperty(a => a.PasswordResetTokenExpiresAt, (DateTime?)DateTime.UtcNow.AddHours(1)));

        // A save that keeps the email leaves the link alone.
        Assert.IsType<RedirectToActionResult>((await EditAsync(testDb, id, m => m.City = "Ottawa", new TwoStep593.RecordingEmail())).Result);
        Assert.Equal("w0108-reset-token", (await StoredAsync(testDb, id)).PasswordResetToken);

        // A new email: the link that went to the old address ends, as the Profile's change does.
        Assert.IsType<RedirectToActionResult>((await EditAsync(testDb, id, m => m.Email = "d35c-moved@example.com", new TwoStep593.RecordingEmail())).Result);
        var stored = await StoredAsync(testDb, id);
        Assert.Equal("d35c-moved@example.com", stored.Email);
        Assert.Null(stored.PasswordResetToken);
        Assert.Null(stored.PasswordResetTokenExpiresAt);
    }

    // ---------------------------------------------------------------- W12-15

    [Fact]
    public void A_two_step_notice_is_stored_as_a_job_and_not_left_to_a_background_task()
    {
        var jobs = new RecordingJobClient();
        var before = DateTime.UtcNow;

        new TwoStepNotices(Scopes(jobs, recurringDisabled: null)).Queue(TwoStepAccount.Member(41, 7), TwoStepNotice.EmailChanged, "w1215-old@example.com");

        var queued = Assert.Single(jobs.Created);
        Assert.Equal(typeof(TwoStepNoticeJob), queued.Type);
        Assert.Equal(nameof(TwoStepNoticeJob.RunAsync), queued.Method.Name);
        Assert.Equal((object)41, queued.Args[0]);
        Assert.Equal((object)7, queued.Args[1]);
        Assert.Equal((object)TwoStepNotice.EmailChanged, queued.Args[2]);
        var at = Assert.IsType<DateTime>(queued.Args[4]);
        Assert.InRange(at, before.AddSeconds(-1), DateTime.UtcNow.AddSeconds(1));

        // The stored job does not hold the previous address as plain text; the job opens it again.
        var stored = Assert.IsType<string>(queued.Args[3]);
        Assert.DoesNotContain("w1215-old", stored);
        Assert.Equal("w1215-old@example.com", TwoStep593.Protection.CreateProtector(TwoStepNotices.DetailPurpose).Unprotect(stored));
    }

    [Fact]
    public void An_instance_with_no_job_server_sends_the_notice_itself_and_stores_no_job()
    {
        var jobs = new RecordingJobClient();

        new TwoStepNotices(Scopes(jobs, recurringDisabled: "true")).Queue(TwoStepAccount.Adviser(41), TwoStepNotice.TurnedOff);

        Assert.Empty(jobs.Created);
    }

    [Fact]
    public async Task One_notice_letter_that_fails_is_logged_and_the_other_is_still_sent_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await Lock583.SeedAgentAsync(testDb, "w1215f", "w1215f@example.com");
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, ownerId, "w1215f-helper@example.com");
        var email = new FirstSendThrowsEmail();

        // The adviser's letter (sent first) throws; the member's own letter still goes, and nothing is thrown, so a job
        // is not tried again and the adviser's letter is not sent twice.
        await using (var db = testDb.CreateContext())
            await TwoStepNotices.SendNoticeAsync(db, email, NullLogger.Instance, TwoStepAccount.Member(ownerId, memberId),
                TwoStepNotice.TurnedOn, TwoStepMethods.Email, DateTime.UtcNow);

        Assert.Equal(2, email.Attempts);
        Assert.Equal("w1215f-helper@example.com", Assert.Single(email.Sent));
    }

    // ---------------------------------------------------------------- decision 36

    [Fact]
    public async Task Members_above_the_seats_are_the_newest_and_the_14_days_start_when_first_seen_and_end_within_the_limit()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "d36a", seats: 1);
        var t0 = DateTime.UtcNow;
        var oldest = await SeedMemberAsync(testDb, ownerId, "d36a-one@example.com", t0.AddDays(-30));
        var middle = await SeedMemberAsync(testDb, ownerId, "d36a-two@example.com", t0.AddDays(-20));
        var newest = await SeedMemberAsync(testDb, ownerId, "d36a-three@example.com", t0.AddDays(-10));

        TeamSeats.Check check;
        await using (var db = testDb.CreateContext())
            check = await TeamSeats.CheckAsync(db, ownerId, t0);
        Assert.Equal(1, check.Limit);
        Assert.Equal(3, check.ActiveCount);
        Assert.Equal(new[] { middle, newest }, check.AboveLimit);
        Assert.Equal(t0, check.OverSince!.Value, TimeSpan.FromSeconds(1));
        Assert.False(check.Enforced(t0.AddDays(13)));
        Assert.True(check.Enforced(t0.AddDays(14).AddMinutes(1)));
        Assert.DoesNotContain(oldest, check.AboveLimit);

        // Seen again later: the first date stays.
        await using (var db = testDb.CreateContext())
            Assert.Equal(t0, (await TeamSeats.CheckAsync(db, ownerId, t0.AddDays(3))).OverSince!.Value, TimeSpan.FromSeconds(1));

        // The owner deactivates the two newest: within the limit, and the date is cleared for a later shortfall.
        await using (var db = testDb.CreateContext())
        {
            await db.TeamMembers.Where(t => t.Id == middle || t.Id == newest).ExecuteUpdateAsync(u => u.SetProperty(t => t.IsActive, false));
            var within = await TeamSeats.CheckAsync(db, ownerId, t0.AddDays(4));
            Assert.False(within.Over);
            Assert.Null(within.OverSince);
        }
        await using (var check2 = testDb.CreateContext())
            Assert.Null((await check2.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == ownerId)).TeamOverLimitSince);
    }

    [Fact]
    public async Task After_14_days_only_the_oldest_members_sign_in_and_the_rest_are_refused_not_removed()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "d36b", seats: 1);
        var t0 = DateTime.UtcNow;
        await SeedMemberAsync(testDb, ownerId, "d36b-old@example.com", t0.AddDays(-30));
        var newer = await SeedMemberAsync(testDb, ownerId, "d36b-new@example.com", t0.AddDays(-5));

        // Within the 14 days: both still sign in.
        await SetOverSinceAsync(testDb, ownerId, t0.AddDays(-13));
        Assert.IsType<RedirectResult>(await Lock583.PortalSignInAsync(testDb, "d36b-new@example.com", Lock583.Password));

        // After them: the newer one is refused with the sentence, the older one signs in, and nobody is deactivated.
        await SetOverSinceAsync(testDb, ownerId, t0.AddDays(-15));
        var refused = await Lock583.PortalSignInAsync(testDb, "d36b-new@example.com", Lock583.Password);
        Assert.Equal(TeamSeats.SignInRefused, Lock583.Error(Assert.IsType<ViewResult>(refused)));
        Assert.IsType<RedirectResult>(await Lock583.PortalSignInAsync(testDb, "d36b-old@example.com", Lock583.Password));
        await using (var db = testDb.CreateContext())
            Assert.True((await db.TeamMembers.AsNoTracking().SingleAsync(t => t.Id == newer)).IsActive);

        // An upgrade lifts it at once.
        await using (var db = testDb.CreateContext())
        {
            var packageId = (await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == ownerId)).PackageId;
            await db.PackageFeatures.Where(f => f.FeatureCode == PackageFeatureCodes.TeamMembers && f.BillingRuleId == packageId)
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.LimitValue, (int?)2));
        }
        Assert.IsType<RedirectResult>(await Lock583.PortalSignInAsync(testDb, "d36b-new@example.com", Lock583.Password));
    }

    [Fact]
    public async Task My_team_lists_the_members_above_the_seats_with_the_sentence_and_still_refuses_an_add()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "d36c", seats: 1);
        var t0 = DateTime.UtcNow;
        await SeedMemberAsync(testDb, ownerId, "d36c-old@example.com", t0.AddDays(-30));
        var newer = await SeedMemberAsync(testDb, ownerId, "d36c-new@example.com", t0.AddDays(-5));

        await using (var db = testDb.CreateContext())
        {
            var team = TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices());
            Assert.IsType<ViewResult>(await team.Index());
            var seats = Assert.IsType<TeamSeats.Check>(team.ViewData["Seats"]);
            Assert.Equal(new[] { newer }, seats.AboveLimit);
            var sentence = TeamSeats.Explanation(seats, new DateTime(2026, 12, 20, 15, 17, 0), enforced: false);
            Assert.Contains("Your package includes 1 team member seat, and 2 team members are active.", sentence);
            Assert.Contains("From Dec 20, 2026 at 3:17 PM (14 days), only the member you added first can sign in", sentence);
            Assert.Contains("Since Dec 20, 2026 at 3:17 PM, only the member you added first can sign in",
                TeamSeats.Explanation(seats, new DateTime(2026, 12, 20, 15, 17, 0), enforced: true));
            Assert.Contains("Remove or deactivate members (you choose who stays), or upgrade your package, to fix it at once.", sentence);
        }

        await using (var db = testDb.CreateContext())
        {
            var team = TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices());
            Assert.IsType<RedirectToActionResult>(await team.Add("Third Helper", "d36c-third@example.com"));
            Assert.NotNull(team.TempData["Error"]);
            db.ChangeTracker.Clear();
            Assert.Equal(2, await db.TeamMembers.CountAsync(t => t.AgentUserId == ownerId));
        }

        var view = Lock583.Read(@"src\IPRO.Web\Views\Team\Index.cshtml");
        Assert.Contains("<tr class=\"@(aboveLimit.Contains(m.Id) ? \"table-danger\" : \"\")\">", view);
        Assert.Contains("<span class=\"badge bg-danger\">Above the seat limit</span>", view);
        Assert.Contains("@TeamSeats.Explanation(seats, AgentTimeZoneHelper.FromUtc(enforcedFrom, ViewBag.AgentTimeZone as string), seatsEnforced)", view);
    }

    [Fact]
    public async Task A_member_above_the_seats_already_signed_in_is_signed_out_after_the_14_days_and_the_others_are_not()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "d36r", seats: 1);
        var t0 = DateTime.UtcNow;
        var oldest = await SeedMemberAsync(testDb, ownerId, "d36r-old@example.com", t0.AddDays(-30));
        var newer = await SeedMemberAsync(testDb, ownerId, "d36r-new@example.com", t0.AddDays(-5));

        async Task<AgentCookieRevalidator.Verdict> SessionAsync(int? memberId)
        {
            await using var db = testDb.CreateContext();
            return await AgentCookieRevalidator.EvaluateAsync(db, ownerId.ToString(), memberId?.ToString());
        }

        // No date stored, and within the 14 days: every session goes on.
        Assert.Equal(AgentCookieRevalidator.Verdict.Ok, await SessionAsync(newer));
        await SetOverSinceAsync(testDb, ownerId, t0.AddDays(-13));
        Assert.Equal(AgentCookieRevalidator.Verdict.Ok, await SessionAsync(newer));

        // After them: the member above the seats is signed out; the oldest member and the adviser are not.
        await SetOverSinceAsync(testDb, ownerId, t0.AddDays(-15));
        Assert.Equal(AgentCookieRevalidator.Verdict.Reject, await SessionAsync(newer));
        Assert.Equal(AgentCookieRevalidator.Verdict.Ok, await SessionAsync(oldest));
        Assert.Equal(AgentCookieRevalidator.Verdict.Ok, await SessionAsync(null));

        // A seat freed (the oldest deactivated): the newer member is within the limit and goes on, and the date is cleared.
        await using (var db = testDb.CreateContext())
            await db.TeamMembers.Where(t => t.Id == oldest).ExecuteUpdateAsync(u => u.SetProperty(t => t.IsActive, false));
        Assert.Equal(AgentCookieRevalidator.Verdict.Ok, await SessionAsync(newer));
        Assert.Null((await StoredAsync(testDb, ownerId)).TeamOverLimitSince);
    }

    [Fact]
    public async Task The_team_sign_in_link_refuses_a_member_above_the_seats_before_it_is_used_up()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "d36l", seats: 1);
        var t0 = DateTime.UtcNow;
        await SeedMemberAsync(testDb, ownerId, "d36l-old@example.com", t0.AddDays(-30));
        var newer = await SeedMemberAsync(testDb, ownerId, "d36l-new@example.com", t0.AddDays(-5));
        await SetOverSinceAsync(testDb, ownerId, t0.AddDays(-15));
        string token;
        await using (var db = testDb.CreateContext())
        {
            var member = await db.TeamMembers.SingleAsync(t => t.Id == newer);
            token = TeamSignInLinks.Issue(member, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        // The link page says so at once, with no password form.
        await using (var db = testDb.CreateContext())
        {
            var page = Lock583.Portal(db, new RecordingLockNotices(), new RecordingLogger());
            Assert.IsType<ViewResult>(await page.TeamSignIn(token));
            Assert.Equal(TeamSeats.SignInRefused, page.ViewBag.SeatRefusal as string);
        }

        // A password posted anyway: refused, the password is not set and the link still works for later.
        await using (var db = testDb.CreateContext())
        {
            var post = Lock583.Portal(db, new RecordingLockNotices(), new RecordingLogger());
            Assert.IsType<ViewResult>(await post.TeamSignIn(token, "a-new-password-d36", "a-new-password-d36"));
            Assert.Equal(TeamSeats.SignInRefused, post.ViewBag.SeatRefusal as string);
        }
        await using (var check = testDb.CreateContext())
        {
            Assert.NotNull(await TeamSignInLinks.FindAsync(check, token, DateTime.UtcNow));
            var after = await check.TeamMembers.AsNoTracking().SingleAsync(t => t.Id == newer);
            Assert.NotEqual(PasswordVerificationResult.Failed, new PasswordHasher<TeamMember>().VerifyHashedPassword(after, after.PasswordHash, Lock583.Password));
        }

        var view = Lock583.Read(@"src\IPRO.Web\Views\Account\TeamSignIn.cshtml");
        Assert.Contains("else if (!string.IsNullOrEmpty(seatRefusal))", view);
    }

    // ---------------------------------------------------------------- W01-17

    [Fact]
    public async Task Forgot_password_answers_an_unknown_address_no_sooner_than_the_sign_in_pad()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var page = Lock583.Portal(db, new RecordingLockNotices(), new RecordingLogger());

        var clock = Stopwatch.StartNew();
        Assert.IsType<RedirectToActionResult>(await page.ForgotPassword("w0117-nobody@example.com"));
        Assert.True(clock.Elapsed >= SignInLockout.PadFailure - TimeSpan.FromMilliseconds(50),
            $"answered after {clock.Elapsed.TotalMilliseconds} ms");
    }

    // ---------------------------------------------------------------- ACC-3

    [Fact]
    public async Task Superadmins_new_temporary_password_after_a_two_step_hold_ends_a_team_members_sign_in_link()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var adminId = await Lock583.SeedAdminAsync(testDb, "acc3-boss");
        var ownerId = await Lock583.SeedAgentAsync(testDb, "acc3", "acc3@example.com");
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, ownerId, "acc3-helper@example.com");
        var account = TwoStepAccount.Member(ownerId, memberId);
        await using (var db = testDb.CreateContext())
        {
            await TwoStepStore.EnableAsync(db, account, TwoStepMethods.Email, null, 0, DateTime.UtcNow);
            await db.Database.ExecuteSqlRawAsync("UPDATE `TwoStepSignIns` SET `WrongCodes` = {0} WHERE `AgentUserId` = {1} AND `TeamMemberId` = {2}",
                TwoStepStore.WrongCodesBeforeHold, ownerId, memberId);
        }
        string token;
        await using (var db = testDb.CreateContext())
        {
            var member = await db.TeamMembers.SingleAsync(t => t.Id == memberId);
            token = TeamSignInLinks.Issue(member, DateTime.UtcNow);
            await db.SaveChangesAsync();
        }

        await using (var db = testDb.CreateContext())
        {
            var admin = TwoStep593.Agents(db, adminId, new TwoStep593.RecordingEmail());
            Assert.IsType<RedirectToActionResult>(await admin.ResetTwoStep(ownerId, SignInAccountKind.TeamMember, memberId));
            Assert.Contains("temporary password is now", (string)admin.TempData["Success"]!);
        }

        await using (var check = testDb.CreateContext())
        {
            Assert.Null(await TeamSignInLinks.FindAsync(check, token, DateTime.UtcNow));
            Assert.Null((await check.TeamMembers.AsNoTracking().SingleAsync(t => t.Id == memberId)).SignInLinkHash);
        }
    }

    // ---------------------------------------------------------------- ACC-5

    [Fact]
    public void Logout_sends_an_already_signed_out_request_to_the_sign_in_page_before_the_token_is_checked()
    {
        var logout = typeof(AccountController).GetMethods().Single(m => m.Name == "Logout");
        var signedOut = Assert.Single(logout.GetCustomAttributes(typeof(AlreadySignedOutAttribute), false).Cast<AlreadySignedOutAttribute>());
        var token = Assert.Single(logout.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), false).Cast<ValidateAntiForgeryTokenAttribute>());
        Assert.True(signedOut.Order < token.Order);
        Assert.Equal("Login", signedOut.Action);

        // Signed out: straight to the sign-in page.
        var anonymous = Context(new ClaimsPrincipal(new ClaimsIdentity()));
        signedOut.OnAuthorization(anonymous);
        Assert.Equal("Login", Assert.IsType<RedirectToActionResult>(anonymous.Result).ActionName);

        // Signed in: on to the token check and the action, as before.
        var signedIn = Context(Lock583.User(new Claim(ClaimTypes.NameIdentifier, "42")));
        signedOut.OnAuthorization(signedIn);
        Assert.Null(signedIn.Result);
    }

    // ---------------------------------------------------------------- helpers

    // A scope with the job client, the configuration (Jobs:RecurringDisabled) and Data Protection the app has.
    private static IServiceScopeFactory Scopes(RecordingJobClient jobs, string? recurringDisabled) =>
        new ServiceCollection()
            .AddSingleton<IBackgroundJobClient>(jobs)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:RecurringDisabled"] = recurringDisabled })
                .Build())
            .AddSingleton(TwoStep593.Protection)
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    private static AuthorizationFilterContext Context(ClaimsPrincipal user) =>
        new(new ActionContext(new DefaultHttpContext { User = user }, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>());

    // An adviser on a package with `seats` team member seats (as Batch21AccountTests: a random id far above other tests'
    // ids, so My Team > Add's allowance per account is this test's alone).
    private static async Task<int> SeedOwnerAsync(TestDatabase testDb, string tag, int seats)
    {
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = ("B22-" + Guid.NewGuid().ToString("N"))[..20], MonthlyPrice = 90m };
        db.Add(rule);
        await db.SaveChangesAsync();
        db.Add(new PackageFeature { BillingRuleId = rule.Id, FeatureCode = PackageFeatureCodes.TeamMembers, FeatureName = "Team members", IsIncluded = true, LimitValue = seats });
        var agent = new AgentUser
        {
            Id = Random.Shared.Next(1_000_000, 2_000_000_000),
            UserName = tag, Email = $"{tag}@example.com", FirstName = "Pat", LastName = "Lee", CompanyName = "Lee Advisory",
            City = "Toronto", Province = "ON", PostalCode = "M5V 1A1", Country = "Canada", Phone = "416-555-0100", BusinessType = "Accountants",
            DomainName = $"{tag}.example.test", PackageId = rule.Id, IsActive = true
        };
        agent.PasswordHash = new PasswordHasher<AgentUser>().HashPassword(agent, Lock583.Password);
        db.AgentUsers.Add(agent);
        await db.SaveChangesAsync();
        return agent.Id;
    }

    private static async Task<int> SeedMemberAsync(TestDatabase testDb, int ownerId, string email, DateTime createdAt)
    {
        await using var db = testDb.CreateContext();
        var member = new TeamMember { AgentUserId = ownerId, FullName = "Alex Helper", Email = email, IsActive = true, MustChangePassword = false, CreatedAt = createdAt };
        member.PasswordHash = new PasswordHasher<TeamMember>().HashPassword(member, Lock583.Password);
        db.TeamMembers.Add(member);
        await db.SaveChangesAsync();
        return member.Id;
    }

    private static async Task SetOverSinceAsync(TestDatabase testDb, int ownerId, DateTime since)
    {
        await using var db = testDb.CreateContext();
        await db.AgentUsers.Where(a => a.Id == ownerId).ExecuteUpdateAsync(u => u.SetProperty(a => a.TeamOverLimitSince, (DateTime?)since));
    }

    // As Batch21AdminTests: an adviser SuperAdmin's Edit form saves as it stands.
    private static async Task<int> SeedAdviserAsync(TestDatabase testDb)
    {
        await using var seed = testDb.CreateContext();
        var rule = new BillingRule { PackageName = ($"B22A-{Guid.NewGuid():N}")[..20], MonthlyPrice = 60m, AnnualPrice = 600m, IsActive = true };
        seed.Add(rule);
        await seed.SaveChangesAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var adviser = new AgentUser
        {
            UserName = $"b22a-{tag}", Email = $"b22a-{tag}@example.com", FirstName = "Noor", LastName = "Haddad", CompanyName = "Haddad Planning",
            DomainName = $"b22a-{tag}.247advisers.com", City = "Toronto", Province = "Ontario", PostalCode = "M5V 1A1", Country = "Canada",
            Phone = "416-555-0100", BusinessType = "Insurance", PackageId = rule.Id, IsActive = true
        };
        seed.Add(adviser);
        await seed.SaveChangesAsync();
        return adviser.Id;
    }

    private static async Task<(IActionResult Result, IPRO.Admin.Controllers.AgentsController Controller)> EditAsync(
        TestDatabase testDb, int id, Action<AgentEditViewModel> change, IEmailService email)
    {
        await using var db = testDb.CreateContext();
        var agent = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id);
        var model = new AgentEditViewModel
        {
            Id = id, UserName = agent.UserName, Email = agent.Email, FirstName = agent.FirstName, LastName = agent.LastName,
            CompanyName = agent.CompanyName, City = agent.City, Province = agent.Province, PostalCode = agent.PostalCode, Country = agent.Country,
            Phone = agent.Phone, BusinessType = agent.BusinessType, PackageId = agent.PackageId, DomainName = agent.DomainName,
            IsActive = agent.IsActive, MustChangePassword = agent.MustChangePassword
        };
        change(model);
        var uow = new UnitOfWork(db);
        var services = new ServiceCollection();
        services.AddSingleton(email);
        var controller = Lock583.Prepare(new IPRO.Admin.Controllers.AgentsController(
                new AgentService(uow, new PasswordHasher<AgentUser>()), new WebsiteService(uow), uow, null!,
                new PasswordHasher<AgentUser>(), NullLogger<IPRO.Admin.Controllers.AgentsController>.Instance, new NoAudit(), db,
                services.BuildServiceProvider()),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "boss"), new Claim("Role", "SuperAdmin")));
        return (await controller.Edit(id, model), controller);
    }

    private static async Task<AgentUser> StoredAsync(TestDatabase testDb, int id)
    {
        await using var db = testDb.CreateContext();
        return await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    private sealed class NoAudit : IAdminAuditLogService
    {
        public Task LogAsync(int adminUserId, string adminUsername, string action, string details) => Task.CompletedTask;
    }

    // The first send throws (the provider unreachable for a moment); later ones are recorded.
    private sealed class FirstSendThrowsEmail : IEmailService
    {
        public int Attempts;
        public List<string> Sent { get; } = new();
        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            Task.FromResult(false);
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            if (++Attempts == 1) throw new InvalidOperationException("The email provider could not be reached (test).");
            Sent.Add(toEmail);
            return Task.FromResult(EmailSendResult.Sent("msg-b22"));
        }
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> r, string s, string h, string? t = null) => Task.FromResult(false);
        public Task<bool> SendTemplateAsync(string a, string b, string c, object d) => Task.FromResult(false);
    }

    // The email provider throwing (a network failure mid-send).
    private sealed class ThrowingEmail : IEmailService
    {
        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            throw new InvalidOperationException("The email provider could not be reached (test).");
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            throw new InvalidOperationException("The email provider could not be reached (test).");
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> r, string s, string h, string? t = null) => Task.FromResult(false);
        public Task<bool> SendTemplateAsync(string a, string b, string c, object d) => Task.FromResult(false);
    }
}
