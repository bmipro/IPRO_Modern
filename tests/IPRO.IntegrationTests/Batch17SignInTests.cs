using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 17 group U: sign-in and account.
//   W01-06  /Account/AccessDenied had no view and answered 500
//   W01-08  a password-reset link (and a team sign-in link) outlived a new password or a new login email
//   W01-14  /error/{code} set any number as the response status
//   W01-22  the code page said a code was emailed when none was
//   W01-24  email addresses written to the log on sign-up and reset failures
public class Batch17SignInTests
{
    // ---------------------------------------------------------------- W01-06

    [Fact]
    public void Access_denied_answers_403_for_the_branded_status_page_instead_of_a_missing_view()
    {
        var controller = new AccountController(null!, null!, null!, null!, null!, null!, null!,
            new RecordingLogger().For<AccountController>(), null!, null!, null!, null!, null!);

        var result = Assert.IsType<StatusCodeResult>(controller.AccessDenied());

        Assert.Equal(StatusCodes.Status403Forbidden, result.StatusCode);
    }

    // ---------------------------------------------------------------- W01-14

    [Theory]
    [InlineData(200)]
    [InlineData(204)]
    [InlineData(304)]
    [InlineData(399)]
    [InlineData(600)]
    [InlineData(99999)]
    [InlineData(-1)]
    public void The_error_page_answers_404_for_a_number_that_is_not_an_error_status(int asked)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = "/error/" + asked;
        var controller = new IPRO.Web.Controllers.ErrorController { ControllerContext = new ControllerContext { HttpContext = ctx } };

        var result = Assert.IsType<ViewResult>(controller.Status(asked));

        Assert.Equal(404, ctx.Response.StatusCode);
        Assert.Equal(404, Assert.IsType<StatusPageModel>(result.Model).Code);
    }

    [Theory]
    [InlineData(400)]
    [InlineData(418)]
    [InlineData(500)]
    [InlineData(599)]
    public void The_error_page_keeps_a_real_error_status(int asked)
    {
        var ctx = new DefaultHttpContext();
        var controller = new IPRO.Web.Controllers.ErrorController { ControllerContext = new ControllerContext { HttpContext = ctx } };

        var result = Assert.IsType<ViewResult>(controller.Status(asked));

        Assert.Equal(asked, ctx.Response.StatusCode);
        Assert.Equal(asked, Assert.IsType<StatusPageModel>(result.Model).Code);
    }

    // ---------------------------------------------------------------- W01-08

    [Fact]
    public async Task A_new_password_ends_a_reset_link_asked_for_before_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0108a", "w0108a@example.com");

        string token;
        await using (var db = testDb.CreateContext())
            token = (await new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()).InitiatePasswordResetAsync("w0108a@example.com"))!.Token;
        Assert.True(await LinkOpensAsync(testDb, token));

        await using (var db = testDb.CreateContext())
            await new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()).ChangePasswordAsync(agentId, "a-brand-new-password");

        Assert.False(await LinkOpensAsync(testDb, token));
        await using var check = testDb.CreateContext();
        var row = await check.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId);
        Assert.Null(row.PasswordResetToken);
        Assert.Null(row.PasswordResetTokenExpiresAt);
    }

    [Fact]
    public async Task A_new_login_email_ends_a_reset_link_sent_to_the_old_one_and_a_profile_save_without_one_does_not()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0108b", "w0108b-old@example.com");
        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("w0108b");

        string token;
        await using (var db = testDb.CreateContext())
            token = (await new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()).InitiatePasswordResetAsync("w0108b-old@example.com"))!.Token;

        // The same address: the link in the inbox still works.
        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.Profile(TwoStep593.ProfileForm("w0108b-old@example.com", null, null))));
        Assert.True(await LinkOpensAsync(testDb, token));

        // A new address: the link sent to the old one no longer sets a password.
        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.Profile(TwoStep593.ProfileForm("w0108b-new@example.com", Lock583.Password, null))));
        // Decision 39 (batch 23): the old address keeps working until the link emailed to the new one is used.
        Assert.True(await LinkOpensAsync(testDb, token));
        Assert.IsType<RedirectToActionResult>(await Batch23AccountTests.ConfirmLinkAsync(adviser));
        Assert.Equal("w0108b-new@example.com", await TwoStep593.AgentEmailAsync(testDb, agentId));
        Assert.False(await LinkOpensAsync(testDb, token));
    }

    [Fact]
    public async Task A_team_members_new_password_ends_a_sign_in_link_from_my_team()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0108c", "w0108c@example.com");
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, agentId, "w0108c-helper@example.com");
        var waiting = DateTime.UtcNow.AddMinutes(30);
        await using (var db = testDb.CreateContext())
            await db.TeamMembers.Where(t => t.Id == memberId).ExecuteUpdateAsync(u => u
                .SetProperty(t => t.SignInLinkHash, new string('a', 64))
                .SetProperty(t => t.SignInLinkExpiresAt, waiting));

        var member = new TwoStepBrowser(testDb);
        await member.SignInWithPasswordAsync("w0108c-helper@example.com");
        Assert.IsType<RedirectResult>(await member.AccountAsync(c => c.ChangePassword(Lock583.Password, "helpers-new-password", "helpers-new-password")));

        await using var check = testDb.CreateContext();
        var row = await check.TeamMembers.AsNoTracking().SingleAsync(t => t.Id == memberId);
        Assert.Null(row.SignInLinkHash);
        Assert.Null(row.SignInLinkExpiresAt);
    }

    private static async Task<bool> LinkOpensAsync(TestDatabase testDb, string token)
    {
        await using var db = testDb.CreateContext();
        return await new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()).GetByValidPasswordResetTokenAsync(token) != null;
    }

    // ---------------------------------------------------------------- W01-22

    [Fact]
    public async Task A_sign_in_that_sends_no_code_says_so_on_the_code_page()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0122", "w0122@example.com");
        await TwoStep593.TurnOnEmailAsync(testDb, agentId);
        var browser = new TwoStepBrowser(testDb);

        // The first sign-in emails a code, and the page needs no extra word.
        AccountController? first = null;
        Assert.Equal(TwoStepGate.VerifyPath, Assert.IsType<RedirectResult>(await browser.AccountAsync(c => { first = c; return c.Login("w0122", Lock583.Password); })).Url);
        Assert.Single(browser.Notices.Codes, c => !c.ForSetup);
        Assert.Null(first!.TempData["TwoStepNotice"]);

        // Again at once: the one-a-minute rule sends nothing, and the page is told why.
        AccountController? second = null;
        Assert.Equal(TwoStepGate.VerifyPath, Assert.IsType<RedirectResult>(await browser.AccountAsync(c => { second = c; return c.Login("w0122", Lock583.Password); })).Url);
        Assert.Single(browser.Notices.Codes, c => !c.ForSetup);
        Assert.Equal(TwoStepMessages.CodeTooSoon, second!.TempData["TwoStepNotice"]);
    }

    [Fact]
    public async Task The_code_page_does_not_say_a_code_was_emailed_when_the_email_did_not_go()
    {
        var notSent = await TwoStep593.RenderWebAsync("~/Views/TwoStep/Verify.cshtml",
            new TwoStepVerifyViewModel { Method = TwoStepMethods.Email, MaskedEmail = "p***@lee.example.com", Notice = TwoStepMessages.CodeNotSent });
        Assert.DoesNotContain("We emailed a 6-digit code", notSent);
        Assert.Contains("Your 6-digit code goes to <strong>p***@lee.example.com</strong>", notSent);
        Assert.Contains(TwoStepMessages.CodeNotSent, notSent);
        Assert.Contains("Email me a new code", notSent);

        // After a forgot-password reset the notice leads with the saved password; the page still tells the truth.
        var afterReset = await TwoStep593.RenderWebAsync("~/Views/TwoStep/Verify.cshtml",
            new TwoStepVerifyViewModel { Method = TwoStepMethods.Email, MaskedEmail = "p***@lee.example.com", Notice = "Your new password is saved. " + TwoStepMessages.CodeNotSent });
        Assert.DoesNotContain("We emailed a 6-digit code", afterReset);

        var sent = await TwoStep593.RenderWebAsync("~/Views/TwoStep/Verify.cshtml",
            new TwoStepVerifyViewModel { Method = TwoStepMethods.Email, MaskedEmail = "p***@lee.example.com", Notice = TwoStepMessages.CodeSent });
        Assert.Contains("We emailed a 6-digit code to <strong>p***@lee.example.com</strong>", sent);
    }

    // ---------------------------------------------------------------- W01-24

    [Fact]
    public void Sign_up_and_reset_log_lines_carry_no_email_address()
    {
        var account = TwoStep593.Read(@"src\IPRO.Web\Controllers\AccountController.cs");
        var withEmail = Regex.Matches(account, @"Log(Trace|Debug|Information|Warning|Error|Critical)\([^;]*\{Email\}")
            .Select(m => m.Value).ToList();
        Assert.Empty(withEmail);
        Assert.Contains("logger.LogWarning(\"Password reset email was not sent to adviser {AgentId}: {Message}\", agentId, emailSent.DetailOrMessage);",
            TwoStep593.Read(@"src\IPRO.Web\Infrastructure\PasswordResetEmailJob.cs"));   // X05-07: the letter is sent by the stored job
        Assert.Contains("_logger.LogWarning(\"Registration welcome email was not sent to new adviser {AgentId}\", agent.Id);", account);
    }
}
