using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Hangfire;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 23 group A: sign-in emails and sign-up.
//   Decision 39 (W01-21)  a new login email typed on the Profile waits for the link emailed to it
//   Decision 40 (W01-12)  sign-up answers a taken address with a sentence that does not say it is taken
//   W01-19                sign-up's verify code comes back with the form, so any instance of the app can check it
//   TODO 735 (2), W12-15  the sign-in lock emails are Hangfire jobs, not tasks nobody waits for
public class Batch23AccountTests
{
    // ---------------------------------------------------------------- decision 39

    [Fact]
    public async Task A_new_profile_login_email_waits_for_the_link_sent_to_it_and_the_old_one_keeps_working()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d39a", "d39a-old@example.com");
        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("d39a");

        var form = TwoStep593.ProfileForm("d39a-new@example.com", Lock583.Password, null);
        form.City = "Ottawa";
        AccountController? page = null;
        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => { page = c; return c.Profile(form); }));

        // Saved: the rest of the form. Not yet: the login email, and no notice to the old address.
        var stored = await StoredAsync(testDb, agentId);
        Assert.Equal("d39a-old@example.com", stored.Email);
        Assert.Equal("Ottawa", stored.City);
        Assert.Equal(EmailChangeLinks.Sent("d39a-new@example.com"), (string?)page!.TempData["Success"]);
        Assert.DoesNotContain(adviser.Notices.Queued, n => n.Notice == TwoStepNotice.EmailChanged);

        // The link went to the NEW address.
        var letter = Assert.Single(adviser.Email.Sent);
        Assert.Equal("d39a-new@example.com", letter.To);
        Assert.Equal(TwoStepLetters.ConfirmNewEmailSubject, letter.Subject);
        Assert.Contains("https://app.example.test/Account/ConfirmEmailChange?t=", letter.Html);
        var token = LinkToken(letter.Html);

        // Opening the link changes nothing by itself: the page asks.
        var shown = Assert.IsType<ViewResult>(await adviser.AccountAsync(c => c.ConfirmEmailChange(token)));
        Assert.True((bool)shown.ViewData["TokenValid"]!);
        Assert.Equal("d39a-new@example.com", (string?)shown.ViewData["NewEmail"]);
        Assert.Equal("d39a-old@example.com", (await StoredAsync(testDb, agentId)).Email);

        // The button: the change takes effect, the session carries the new address, and the old address is told.
        Assert.Equal("Profile", Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.ConfirmEmailChangePost(token))).ActionName);
        Assert.Equal("d39a-new@example.com", (await StoredAsync(testDb, agentId)).Email);
        Assert.Equal("d39a-new@example.com", adviser.SignedIn!.FindFirstValue(ClaimTypes.Email));
        Assert.Contains(adviser.Notices.Queued, n => n.Notice == TwoStepNotice.EmailChanged && n.Detail == "d39a-old@example.com");

        // Used once: the login email is no longer the one the link was asked from.
        var again = Assert.IsType<ViewResult>(await adviser.AccountAsync(c => c.ConfirmEmailChangePost(token)));
        Assert.False((bool)again.ViewData["TokenValid"]!);
        Assert.Single(adviser.Notices.Queued, n => n.Notice == TwoStepNotice.EmailChanged);
    }

    [Fact]
    public async Task The_link_ends_a_reset_link_sent_to_the_old_address_only_when_it_is_used()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d39r", "d39r-old@example.com");
        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("d39r");
        string reset;
        await using (var db = testDb.CreateContext())
            reset = (await new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()).InitiatePasswordResetAsync("d39r-old@example.com"))!.Token;

        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.Profile(TwoStep593.ProfileForm("d39r-new@example.com", Lock583.Password, null))));
        Assert.True(await ResetLinkOpensAsync(testDb, reset));   // the old address keeps working until then

        Assert.IsType<RedirectToActionResult>(await ConfirmLinkAsync(adviser));
        Assert.False(await ResetLinkOpensAsync(testDb, reset));
    }

    [Fact]
    public void A_link_is_good_only_for_its_adviser_its_login_email_its_password_and_24_hours()
    {
        var now = DateTime.UtcNow;
        var agent = new AgentUser { Id = 41, Email = "d39s@example.com", PasswordHash = "hash-one", IsActive = true };
        var token = EmailChangeLinks.Issue(TwoStep593.Protection, agent, " D39S-New@Example.com ", now);
        var request = EmailChangeLinks.Open(TwoStep593.Protection, token)!;
        Assert.Equal("d39s-new@example.com", request.N);
        Assert.DoesNotContain("d39s-new", token);   // sealed, not readable in the link

        Assert.True(EmailChangeLinks.StillGood(request, agent, now.AddHours(23)));
        Assert.False(EmailChangeLinks.StillGood(request, agent, now.AddHours(25)));
        Assert.False(EmailChangeLinks.StillGood(request, new AgentUser { Id = 42, Email = agent.Email, PasswordHash = agent.PasswordHash, IsActive = true }, now));
        Assert.False(EmailChangeLinks.StillGood(request, new AgentUser { Id = 41, Email = "d39s-other@example.com", PasswordHash = agent.PasswordHash, IsActive = true }, now));
        Assert.False(EmailChangeLinks.StillGood(request, new AgentUser { Id = 41, Email = agent.Email, PasswordHash = "hash-two", IsActive = true }, now));
        Assert.False(EmailChangeLinks.StillGood(request, new AgentUser { Id = 41, Email = agent.Email, PasswordHash = agent.PasswordHash, IsActive = false }, now));

        // Not iPro's, or changed: no request at all.
        Assert.Null(EmailChangeLinks.Open(TwoStep593.Protection, token[..^4] + "AAAA"));
        Assert.Null(EmailChangeLinks.Open(TwoStep593.Protection, "not-a-link"));
        Assert.Null(EmailChangeLinks.Open(null, token));
    }

    [Fact]
    public async Task A_team_member_or_another_advisers_session_cannot_use_the_link()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await Lock583.SeedAgentAsync(testDb, "d39t", "d39t@example.com");
        await Lock583.SeedTeamMemberAsync(testDb, ownerId, "d39t-helper@example.com");
        await Lock583.SeedAgentAsync(testDb, "d39u", "d39u@example.com");
        var token = EmailChangeLinks.Issue(TwoStep593.Protection, await StoredAsync(testDb, ownerId), "d39t-new@example.com", DateTime.UtcNow);

        var member = new TwoStepBrowser(testDb);
        await member.SignInWithPasswordAsync("d39t-helper@example.com");
        Assert.False((bool)Assert.IsType<ViewResult>(await member.AccountAsync(c => c.ConfirmEmailChangePost(token))).ViewData["TokenValid"]!);

        var other = new TwoStepBrowser(testDb);
        await other.SignInWithPasswordAsync("d39u");
        Assert.False((bool)Assert.IsType<ViewResult>(await other.AccountAsync(c => c.ConfirmEmailChangePost(token))).ViewData["TokenValid"]!);

        Assert.Equal("d39t@example.com", (await StoredAsync(testDb, ownerId)).Email);
    }

    [Fact]
    public async Task An_address_taken_after_the_link_was_sent_is_refused_and_nothing_changes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d39k", "d39k@example.com");
        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("d39k");
        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.Profile(TwoStep593.ProfileForm("d39k-new@example.com", Lock583.Password, null))));
        var otherOwner = await Lock583.SeedAgentAsync(testDb, "d39m", "d39m@example.com");
        await Lock583.SeedTeamMemberAsync(testDb, otherOwner, "d39k-new@example.com");

        var refused = Assert.IsType<ViewResult>(await ConfirmLinkAsync(adviser));
        Assert.Contains("Another account already uses that email address", (string)refused.ViewData["Refusal"]!);
        Assert.Equal("d39k@example.com", (await StoredAsync(testDb, agentId)).Email);
        Assert.DoesNotContain(adviser.Notices.Queued, n => n.Notice == TwoStepNotice.EmailChanged);
    }

    [Fact]
    public async Task At_most_five_links_an_hour_and_the_sixth_says_so_and_sends_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d39h", "d39h@example.com");
        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("d39h");

        for (var i = 1; i <= EmailChangeLinks.MostAnHour; i++)
        {
            var address = $"d39h-{i}@example.com";
            Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.Profile(TwoStep593.ProfileForm(address, Lock583.Password, null))));
        }
        Assert.Equal(EmailChangeLinks.MostAnHour, adviser.Email.Sent.Count);

        AccountController? page = null;
        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => { page = c; return c.Profile(TwoStep593.ProfileForm("d39h-6@example.com", Lock583.Password, null)); }));
        Assert.Equal(EmailChangeLinks.TooMany, (string?)page!.TempData["Warning"]);
        Assert.Equal(EmailChangeLinks.MostAnHour, adviser.Email.Sent.Count);
        Assert.Equal("d39h@example.com", (await StoredAsync(testDb, agentId)).Email);
    }

    [Fact]
    public async Task The_letter_to_the_new_address_and_the_page_say_what_happens()
    {
        var person = new TwoStepLetters.Person("d39l-old@example.com", "Pat Lee", "Pat", false, "Pat Lee", "Lee Advisory");
        var letter = TwoStepLetters.ConfirmNewEmail(person, "d39l-new@example.com", "https://app.example.test/Account/ConfirmEmailChange?t=abc");
        Assert.Equal("d39l-new@example.com", letter.To);
        Assert.Contains("href=\"https://app.example.test/Account/ConfirmEmailChange?t=abc\"", letter.Html);
        Assert.Contains("within 24 hours", letter.Html);
        Assert.Contains("If you did not ask for this, you can ignore this email: nothing changes.", letter.Html);

        var view = Lock583.Read(@"src\IPRO.Web\Views\Account\ConfirmEmailChange.cshtml");
        Assert.Contains("<form asp-action=\"ConfirmEmailChange\" method=\"post\">", view);
        Assert.Contains("@Html.AntiForgeryToken()", view);
        Assert.Contains("<input type=\"hidden\" name=\"t\" value=\"@ViewBag.Token\" />", view);

        // Both doors take a signed-in session; the change is the POST's alone.
        var get = typeof(AccountController).GetMethod(nameof(AccountController.ConfirmEmailChange))!;
        var post = typeof(AccountController).GetMethod(nameof(AccountController.ConfirmEmailChangePost))!;
        Assert.NotEmpty(get.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false));
        Assert.NotEmpty(post.GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false));
        Assert.NotEmpty(post.GetCustomAttributes(typeof(ValidateAntiForgeryTokenAttribute), false));
        Assert.NotEmpty(post.GetCustomAttributes(typeof(HttpPostAttribute), false));
    }

    // ---------------------------------------------------------------- decision 40 and W01-19

    [Fact]
    public async Task Sign_up_answers_a_taken_address_with_the_vaguer_sentence()
    {
        Assert.Equal("We couldn't create an account with that email. If you already have one, sign in or reset your password.",
            AccountController.SignUpEmailRefused);
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await Lock583.SeedAgentAsync(testDb, "d40", "d40@example.com");
        var packageId = await SeedPackageAsync(testDb);

        await using var db = testDb.CreateContext();
        var controller = SignUpController(db);
        var token = RegistrationVerifyCodes.Seal(TwoStep593.Protection, "4821", DateTime.UtcNow);
        Assert.IsType<ViewResult>(await controller.Register(SignUpForm(" D40@Example.com ", packageId), "4821", acceptTerms: true, verificationToken: token));

        var errors = Errors(controller);
        Assert.Contains(AccountController.SignUpEmailRefused, errors);
        Assert.DoesNotContain(errors, e => e.Contains("already exists", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Sign_up_checks_the_code_the_page_carried_without_the_session()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await Lock583.SeedAgentAsync(testDb, "w0119", "w0119@example.com");
        var packageId = await SeedPackageAsync(testDb);
        var now = DateTime.UtcNow;

        // No code in this instance's session (the page was shown by another one): the sealed code is checked, and the
        // form goes on to the next check (the taken address).
        await using (var db = testDb.CreateContext())
        {
            var controller = SignUpController(db);
            Assert.IsType<ViewResult>(await controller.Register(SignUpForm("w0119@example.com", packageId), "4821", acceptTerms: true,
                verificationToken: RegistrationVerifyCodes.Seal(TwoStep593.Protection, "4821", now)));
            Assert.Equal(new[] { AccountController.SignUpEmailRefused }, Errors(controller));

            // The page sent back carries a new code, sealed.
            string shownCode = (string)controller.ViewBag.VerificationCode;
            string sealedCode = (string)controller.ViewBag.VerificationToken;
            Assert.Equal(shownCode, RegistrationVerifyCodes.Open(TwoStep593.Protection, sealedCode, DateTime.UtcNow));
        }

        // A wrong code is still wrong.
        await using (var db = testDb.CreateContext())
        {
            var controller = SignUpController(db);
            Assert.IsType<ViewResult>(await controller.Register(SignUpForm("w0119-b@example.com", packageId), "1111", acceptTerms: true,
                verificationToken: RegistrationVerifyCodes.Seal(TwoStep593.Protection, "4821", now)));
            Assert.Contains("Verify code is incorrect.", Errors(controller));
        }

        // A page older than 30 minutes, as a session that timed out.
        await using (var db = testDb.CreateContext())
        {
            var controller = SignUpController(db);
            Assert.IsType<ViewResult>(await controller.Register(SignUpForm("w0119-c@example.com", packageId), "4821", acceptTerms: true,
                verificationToken: RegistrationVerifyCodes.Seal(TwoStep593.Protection, "4821", now.AddMinutes(-31))));
            Assert.Contains(Errors(controller), e => e.Contains("session timed out", StringComparison.Ordinal));
        }

        Assert.Contains("<input type=\"hidden\" name=\"verificationToken\" value=\"@verificationToken\"/>",
            Lock583.Read(@"src\IPRO.Web\Views\Account\Register.cshtml"));
    }

    // ---------------------------------------------------------------- TODO 735 (2), W12-15

    [Fact]
    public void A_sign_in_lock_email_is_stored_as_a_job_and_not_left_to_a_background_task()
    {
        var jobs = new RecordingJobClient();
        var notices = new SignInLockNotices(Scopes(jobs, recurringDisabled: null));

        notices.Queue(new SignInAccount(SignInAccountKind.TeamMember, 7));
        notices.QueueCodeLock(TwoStepAccount.Member(41, 7));

        Assert.Equal(2, jobs.Created.Count);
        var password = jobs.Created[0];
        Assert.Equal(typeof(SignInLockNoticeJob), password.Type);
        Assert.Equal(nameof(SignInLockNoticeJob.RunAsync), password.Method.Name);
        Assert.Equal(new object[] { SignInAccountKind.TeamMember, 7 }, password.Args.ToArray());
        var code = jobs.Created[1];
        Assert.Equal(typeof(SignInLockNoticeJob), code.Type);
        Assert.Equal(nameof(SignInLockNoticeJob.RunCodeLockAsync), code.Method.Name);
        Assert.Equal(new object[] { 41, 7 }, code.Args.ToArray());
    }

    [Fact]
    public void An_instance_with_no_job_server_sends_the_lock_email_itself_and_stores_no_job()
    {
        var jobs = new RecordingJobClient();

        new SignInLockNotices(Scopes(jobs, recurringDisabled: "true")).Queue(new SignInAccount(SignInAccountKind.Adviser, 41));

        Assert.Empty(jobs.Created);
    }

    [Fact]
    public async Task The_job_sends_the_lock_email_and_a_provider_failure_gives_the_day_back_for_the_retry()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "t735", "t735@example.com");
        await using (var db = testDb.CreateContext())
            await db.AgentUsers.Where(a => a.Id == agentId)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.SignInLockedUntil, (DateTime?)DateTime.UtcNow.AddMinutes(10)));

        // The provider unreachable: thrown, so Hangfire tries the job again, and the day's one email is not used up.
        var email = new FirstSendThrowsEmail();
        await using (var db = testDb.CreateContext())
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SignInLockNoticeJob(db, email, Lock583.Config, NullLogger<SignInLockNoticeJob>.Instance).RunAsync(SignInAccountKind.Adviser, agentId));
        Assert.Empty(email.Sent);

        // The retry sends it.
        await using (var db = testDb.CreateContext())
            await new SignInLockNoticeJob(db, email, Lock583.Config, NullLogger<SignInLockNoticeJob>.Instance).RunAsync(SignInAccountKind.Adviser, agentId);
        var sent = Assert.Single(email.Sent);
        Assert.Equal("t735@example.com", sent.To);
        Assert.Equal(SignInLockNotices.Subject, sent.Subject);
    }

    // ---------------------------------------------------------------- review fixes (batch 23)

    // AD F1: Profile is open to a lapsed adviser and sends the link; the link's page and its post must be open too.
    [Fact]
    public void A_lapsed_adviser_can_open_and_press_the_email_change_link()
    {
        Assert.True(BillingGatePaths.IsOwnEmailChange("/Account/ConfirmEmailChange"));
        Assert.True(BillingGatePaths.IsOwnEmailChange("/account/confirmemailchange"));
        Assert.False(BillingGatePaths.IsOwnEmailChange("/Account/Profile2"));
        Assert.False(BillingGatePaths.IsOwnEmailChange(null));
        Assert.Contains("|| IPRO.Web.Infrastructure.BillingGatePaths.IsOwnEmailChange(path)   // Review fix (batch 23)", Lock583.Read(@"src\IPRO.Web\Infrastructure\PortalAccessGate.cs"));
    }

    // AD F3: one page's sealed code made any number of accounts for 30 minutes; now the one it made.
    [Fact]
    public async Task A_sealed_verify_code_that_made_an_account_makes_no_other()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        int packageId;
        await using (var db = testDb.CreateContext())
        {
            var package = new BillingRule { PackageName = ("B23T-" + Guid.NewGuid().ToString("N"))[..20], MonthlyPrice = 0m, AnnualPrice = 0m, IsActive = true, IsTrialPackage = true, TrialDurationDays = 14 };
            db.Add(package);
            await db.SaveChangesAsync();
            db.Add(new TrialInviteCode { Code = "REVF3B23", BillingRuleId = package.Id, IsActive = true });
            await db.SaveChangesAsync();
            packageId = package.Id;
        }
        var token = RegistrationVerifyCodes.Seal(TwoStep593.Protection, "4821", DateTime.UtcNow);

        async Task<(IActionResult Result, List<string> Errors)> SignUpAsync(string email)
        {
            await using var db = testDb.CreateContext();
            var controller = SignUpController(db);
            var form = SignUpForm(email, packageId);
            form.TrialCode = "REVF3B23";
            var result = await controller.Register(form, "4821", acceptTerms: true, verificationToken: token);
            return (result, Errors(controller));
        }

        var first = await SignUpAsync("f3-first-b23@example.com");
        Assert.True(first.Result is RedirectResult, string.Join(" | ", first.Errors));

        // The same token and digits again, for another address. (Before: a second account.)
        var second = await SignUpAsync("f3-second-b23@example.com");
        Assert.IsType<ViewResult>(second.Result);
        Assert.Contains(second.Errors, e => e.Contains("session timed out", StringComparison.Ordinal));
        await using var check = testDb.CreateContext();
        Assert.False(await check.AgentUsers.AnyAsync(a => a.Email == "f3-second-b23@example.com"));
    }

    // AD F4: another adviser took the address between the check and the update: the sentence, not the error page.
    [Fact]
    public async Task An_address_taken_at_the_moment_of_the_press_is_refused_with_the_sentence()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "f4b23", "f4b23@example.com");
        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("f4b23");
        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.Profile(TwoStep593.ProfileForm("f4b23-new@example.com", Lock583.Password, null))));

        // The unique index on the login email answering as it does when the other adviser's change lands first.
        await using (var db = testDb.CreateContext())
            await db.Database.ExecuteSqlRawAsync(
                "CREATE TRIGGER trg_b23_f4 BEFORE UPDATE ON AgentUsers FOR EACH ROW BEGIN IF NEW.Email <> OLD.Email THEN " +
                "SIGNAL SQLSTATE '23000' SET MYSQL_ERRNO = 1062, MESSAGE_TEXT = 'Duplicate entry for key AgentUsers.IX_AgentUsers_Email (test)'; END IF; END");
        try
        {
            var refused = Assert.IsType<ViewResult>(await ConfirmLinkAsync(adviser));
            Assert.Contains("Another account already uses that email address", (string)refused.ViewData["Refusal"]!);
        }
        finally
        {
            await using var db = testDb.CreateContext();
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER IF EXISTS trg_b23_f4");
        }
        Assert.Equal("f4b23@example.com", (await StoredAsync(testDb, agentId)).Email);
        Assert.DoesNotContain(adviser.Notices.Queued, n => n.Notice == TwoStepNotice.EmailChanged);
    }

    // AD F5: A to B, then B to A: the first link named A as the login email again and moved it back to B.
    [Fact]
    public async Task A_link_asked_before_the_last_change_is_dead_even_when_the_email_has_come_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "f5b23", "f5b23-a@example.com");
        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("f5b23");

        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.Profile(TwoStep593.ProfileForm("f5b23-b@example.com", Lock583.Password, null))));
        var toB = LinkToken(adviser.Email.Sent.Last(s => s.Subject == TwoStepLetters.ConfirmNewEmailSubject).Html);
        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.ConfirmEmailChangePost(toB)));
        Assert.Equal("f5b23-b@example.com", (await StoredAsync(testDb, agentId)).Email);

        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.Profile(TwoStep593.ProfileForm("f5b23-a@example.com", Lock583.Password, null))));
        Assert.IsType<RedirectToActionResult>(await ConfirmLinkAsync(adviser));
        Assert.Equal("f5b23-a@example.com", (await StoredAsync(testDb, agentId)).Email);

        // The first link again. (Before: accepted, the login email back on B.)
        var again = Assert.IsType<ViewResult>(await adviser.AccountAsync(c => c.ConfirmEmailChangePost(toB)));
        Assert.False((bool)again.ViewData["TokenValid"]!);
        Assert.Equal("f5b23-a@example.com", (await StoredAsync(testDb, agentId)).Email);
    }

    // AD F6: the two-step lock letter's day was claimed and kept when the provider threw, so the retry sent nothing.
    [Fact]
    public async Task The_code_lock_job_gives_the_day_back_when_the_provider_fails_and_the_retry_sends()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "f6b23", "f6b23@example.com");
        var account = TwoStepAccount.Adviser(agentId);
        await using (var db = testDb.CreateContext())
        {
            var now = DateTime.UtcNow;
            await TwoStepStore.EnableAsync(db, account, TwoStepMethods.App, "x", 0, now);
            for (var i = 0; i < 5; i++) { await TwoStepStore.BeginCodeAsync(db, account, now); await TwoStepStore.CodeFailedAsync(db, account, now); }
        }

        var email = new FirstSendThrowsEmail();
        await using (var db = testDb.CreateContext())
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new SignInLockNoticeJob(db, email, Lock583.Config, NullLogger<SignInLockNoticeJob>.Instance).RunCodeLockAsync(agentId, 0));
        Assert.Empty(email.Sent);

        await using (var db = testDb.CreateContext())
            await new SignInLockNoticeJob(db, email, Lock583.Config, NullLogger<SignInLockNoticeJob>.Instance).RunCodeLockAsync(agentId, 0);
        var sent = Assert.Single(email.Sent);
        Assert.Equal("f6b23@example.com", sent.To);
        Assert.Equal(SignInLockNotices.Subject, sent.Subject);
    }

    // ---------------------------------------------------------------- helpers

    // Decision 39: uses the newest link this browser's adviser was emailed for a new login email (the button's POST).
    internal static Task<IActionResult> ConfirmLinkAsync(TwoStepBrowser browser)
    {
        var letter = browser.Email.Sent.Last(s => s.Subject == TwoStepLetters.ConfirmNewEmailSubject);
        var token = LinkToken(letter.Html);
        return browser.AccountAsync(c => c.ConfirmEmailChangePost(token));
    }

    private static string LinkToken(string html)
    {
        var match = Regex.Match(html, "ConfirmEmailChange\\?t=([^\"&<\\s]+)");
        Assert.True(match.Success, "no link in the letter");
        return WebUtility.UrlDecode(WebUtility.HtmlDecode(match.Groups[1].Value));
    }

    private static async Task<AgentUser> StoredAsync(TestDatabase testDb, int id)
    {
        await using var db = testDb.CreateContext();
        return await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == id);
    }

    private static async Task<bool> ResetLinkOpensAsync(TestDatabase testDb, string token)
    {
        await using var db = testDb.CreateContext();
        return await new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()).GetByValidPasswordResetTokenAsync(token) != null;
    }

    private static async Task<int> SeedPackageAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = ("B23-" + Guid.NewGuid().ToString("N"))[..20], MonthlyPrice = 50m, AnnualPrice = 500m, IsActive = true };
        db.Add(rule);
        await db.SaveChangesAsync();
        return rule.Id;
    }

    private static AgentRegistrationViewModel SignUpForm(string email, int packageId) => new()
    {
        FirstName = "Sam", LastName = "Okafor", Email = email, CompanyName = "Okafor Advisory", City = "Toronto",
        Province = "Ontario", PostalCode = "M5V 2T6", Country = "Canada", Phone = "416-555-0100", BusinessType = "Accountant",
        PackageId = packageId, Password = "a-long-password", ConfirmPassword = "a-long-password"
    };

    private static List<string> Errors(Controller controller) =>
        controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();

    // As Batch21AccountTests.SignUpController, with the app's Data Protection (and no verify code in the session).
    private static AccountController SignUpController(IPRODbContext db)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://app.example.test", ["App:TemporarySiteRootDomain"] = "free.example.test" })
            .Build();
        var notices = new RecordingLockNotices();
        var log = new RecordingLogger();
        var uow = new UnitOfWork(db);
        var controller = Lock583.Prepare(new AccountController(
            new AgentService(uow, new PasswordHasher<AgentUser>()), new TestEmailRecorder(), uow, null!, db,
            null!, null!, log.For<AccountController>(), configuration, null!, new PasswordHasher<TeamMember>(), notices,
            new TwoStepGate(db, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), new RecordingTwoStepNotices(), notices,
                log.For<TwoStepGate>())));
        var signIn = controller.HttpContext.RequestServices.GetRequiredService<Microsoft.AspNetCore.Authentication.IAuthenticationService>();
        controller.HttpContext.RequestServices = new ServiceCollection().AddSingleton(TwoStep593.Protection).AddSingleton(signIn).BuildServiceProvider();
        return controller;
    }

    // A scope with the job client and the configuration (Jobs:RecurringDisabled) the app has.
    private static IServiceScopeFactory Scopes(RecordingJobClient jobs, string? recurringDisabled) =>
        new ServiceCollection()
            .AddSingleton<IBackgroundJobClient>(jobs)
            .AddSingleton<IConfiguration>(new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Jobs:RecurringDisabled"] = recurringDisabled })
                .Build())
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();

    // The first send throws (the provider unreachable for a moment); later ones are recorded.
    private sealed class FirstSendThrowsEmail : IEmailService
    {
        private int _attempts;
        public List<(string To, string Subject)> Sent { get; } = new();
        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null) =>
            Task.FromResult(false);
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null, IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            if (++_attempts == 1) throw new InvalidOperationException("The email provider could not be reached (test).");
            Sent.Add((toEmail, subject));
            return Task.FromResult(EmailSendResult.Sent("msg-b23"));
        }
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> r, string s, string h, string? t = null) => Task.FromResult(false);
        public Task<bool> SendTemplateAsync(string a, string b, string c, object d) => Task.FromResult(false);
    }
}
