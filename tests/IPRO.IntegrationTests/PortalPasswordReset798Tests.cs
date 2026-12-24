using System;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 798 (decision 77, the owner 2026-12-23: "build the reset password button next ... keep the revoke"): a client
// whose portal is already set up can get a new password three ways, none of which ends their access:
//   - the adviser presses Reset Password on the client's page (an emailed link, good for 24 hours);
//   - the client presses "Forgot your password?" on the sign-in page (the same link; the page never says whether
//     the email has an account);
//   - the signed-in client changes it under My Information, proving the current one.
// Revoke Access is unchanged and still ends a client's sign-in.
public class PortalPasswordReset798Tests
{
    private const string OldPassword = "the-old-password";
    private const string NewPassword = "a-new-password-1";

    [Fact]
    public async Task The_advisers_reset_emails_a_link_and_changes_nothing_until_the_client_uses_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "reset1", "reset1@example.com");
        var clientId = await Lock583.SeedClientAsync(testDb, agentId, "kim@example.com", OldPassword);
        DateTime activatedAt;
        string hashBefore;
        await using (var db = testDb.CreateContext())
        {
            var before = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
            activatedAt = before.PortalActivatedAt!.Value;
            hashBefore = before.PortalPasswordHash!;
        }

        var email = new TestEmailRecorder();
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            Assert.IsType<RedirectToActionResult>(await controller.ResetPortalPassword(clientId));
            Assert.Contains("A link to choose a new password was emailed to kim@example.com", (string)controller.TempData["Success"]!);
        }
        var sent = Assert.Single(email.Sent);
        Assert.Equal("kim@example.com", sent.To);
        Assert.Contains("choose a new password", sent.Subject);
        Assert.Contains("Choose a New Password", sent.Html);
        Assert.Contains("works for 24 hours", sent.Html);
        var token = TokenIn(sent.Html);

        // Nothing has changed yet: the same password, the same "active since", and the old password still signs in.
        await using (var db = testDb.CreateContext())
        {
            var pending = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
            Assert.Equal(hashBefore, pending.PortalPasswordHash);
            Assert.Equal(activatedAt, pending.PortalActivatedAt);
            Assert.NotNull(pending.PortalInviteToken);
            Assert.NotEqual(token, pending.PortalInviteToken);                       // the row keeps the hash, not the link's token
            Assert.InRange(pending.PortalInviteTokenExpiresAt!.Value, DateTime.UtcNow.AddHours(23), DateTime.UtcNow.AddHours(25));
        }
        Assert.IsType<RedirectToActionResult>(await Lock583.ClientSignInAsync(testDb, "kim@example.com", OldPassword));

        // A second press within two minutes is refused and emails nothing more.
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            await controller.ResetPortalPassword(clientId);
            Assert.Equal(ClientsController.PortalEmailAMomentAgo, (string)controller.TempData["Error"]!);
        }
        Assert.Single(email.Sent);

        // The link opens the page as a password reset, and the new password replaces the old one. The day the
        // portal was first activated is kept.
        await using (var db = testDb.CreateContext())
        {
            var portal = Lock583.Prepare(new ClientPortalAccountController(db, new PasswordHasher<Client>(), new RecordingLockNotices(), NullLogger<ClientPortalAccountController>.Instance));
            var page = Assert.IsType<ViewResult>(await portal.Activate(token));
            Assert.True(Assert.IsType<PortalActivateViewModel>(page.Model).IsReset);
            Assert.IsType<RedirectToActionResult>(await portal.Activate(token, NewPassword, NewPassword));
        }
        await using (var db = testDb.CreateContext())
        {
            var after = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
            Assert.NotEqual(hashBefore, after.PortalPasswordHash);
            Assert.Equal(activatedAt, after.PortalActivatedAt);
            Assert.Null(after.PortalInviteToken);
        }
        Assert.IsType<ViewResult>(await Lock583.ClientSignInAsync(testDb, "kim@example.com", OldPassword));
        Assert.IsType<RedirectToActionResult>(await Lock583.ClientSignInAsync(testDb, "kim@example.com", NewPassword));

        // A session made under the old password is no longer good (the mark the cookie carries is the old one's).
        await using (var db = testDb.CreateContext())
        {
            Assert.Equal(ClientPortalCookieRevalidator.Verdict.Reject, await ClientPortalCookieRevalidator.EvaluateAsync(db,
                clientId.ToString(), agentId.ToString(), "kim@example.com", TwoStepGate.Fingerprint(hashBefore)));
        }
    }

    [Fact]
    public async Task A_reset_is_only_for_a_client_who_has_a_password_and_another_advisers_client_is_not_found()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "reset2", "reset2@example.com");
        var otherAgentId = await Lock583.SeedAgentAsync(testDb, "reset2b", "reset2b@example.com");
        var revokedId = await Lock583.SeedClientAsync(testDb, agentId, "lee@example.com", OldPassword);
        var theirsId = await Lock583.SeedClientAsync(testDb, otherAgentId, "pat@example.com", OldPassword);
        await using (var db = testDb.CreateContext())
        {
            // What Revoke Access leaves: no password, no activation.
            var revoked = await db.Clients.SingleAsync(c => c.Id == revokedId);
            revoked.PortalPasswordHash = null;
            revoked.PortalActivatedAt = null;
            await db.SaveChangesAsync();
        }

        var email = new TestEmailRecorder();
        await using (var db = testDb.CreateContext())
        {
            var controller = Clients(db, agentId, email);
            await controller.ResetPortalPassword(revokedId);
            Assert.Contains("has no portal password to reset", (string)controller.TempData["Error"]!);
            Assert.IsType<NotFoundResult>(await controller.ResetPortalPassword(theirsId));
        }
        Assert.Empty(email.Sent);
        await using (var db = testDb.CreateContext())
            Assert.Null((await db.Clients.AsNoTracking().SingleAsync(c => c.Id == theirsId)).PortalInviteToken);
    }

    [Fact]
    public async Task Forgot_your_password_answers_the_same_for_any_email_and_emails_only_a_client_who_has_a_password()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "reset3", "reset3@example.com");
        var clientId = await Lock583.SeedClientAsync(testDb, agentId, "sam@example.com", OldPassword);

        var email = new TestEmailRecorder();
        async Task<ViewResult> AskAsync(string address)
        {
            await using var db = testDb.CreateContext();
            var portal = Lock583.Prepare(new ClientPortalAccountController(db, new PasswordHasher<Client>(), new RecordingLockNotices(),
                NullLogger<ClientPortalAccountController>.Instance, Lock583.Config, email));
            return Assert.IsType<ViewResult>(await portal.ForgotPassword(address));
        }

        // Nobody's email: the same page, and nothing is sent.
        var nobody = await AskAsync("nobody@example.com");
        Assert.Equal(true, nobody.ViewData["Sent"]);
        Assert.Empty(email.Sent);

        // A client's: the same page, and one link.
        var known = await AskAsync(" Sam@Example.com ");
        Assert.Equal(true, known.ViewData["Sent"]);
        var sent = Assert.Single(email.Sent);
        Assert.Equal("sam@example.com", sent.To);
        var token = TokenIn(sent.Html);

        // Asked again straight away: the same page, no second email (two minutes between portal emails to one client).
        await AskAsync("sam@example.com");
        Assert.Single(email.Sent);

        // The link works as the adviser's does.
        await using (var db = testDb.CreateContext())
        {
            var portal = Lock583.Prepare(new ClientPortalAccountController(db, new PasswordHasher<Client>(), new RecordingLockNotices(), NullLogger<ClientPortalAccountController>.Instance));
            Assert.IsType<RedirectToActionResult>(await portal.Activate(token, NewPassword, NewPassword));
        }
        Assert.IsType<RedirectToActionResult>(await Lock583.ClientSignInAsync(testDb, "sam@example.com", NewPassword));

        // A client whose access was revoked has no password: nothing is sent, and the page reads the same.
        await using (var db = testDb.CreateContext())
        {
            var client = await db.Clients.SingleAsync(c => c.Id == clientId);
            client.PortalPasswordHash = null;
            client.PortalActivatedAt = null;
            client.PortalInviteEmailedAt = null;
            await db.SaveChangesAsync();
        }
        var revoked = await AskAsync("sam@example.com");
        Assert.Equal(true, revoked.ViewData["Sent"]);
        Assert.Single(email.Sent);
    }

    [Fact]
    public async Task A_signed_in_client_changes_their_own_password_only_with_the_current_one()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "reset4", "reset4@example.com");
        var clientId = await Lock583.SeedClientAsync(testDb, agentId, "ann@example.com", OldPassword);
        string hashBefore;
        await using (var db = testDb.CreateContext())
            hashBefore = (await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId)).PortalPasswordHash!;

        async Task<(IActionResult Result, string? Error, string? Note)> ChangeAsync(string? current, string? next, string? again)
        {
            await using var db = testDb.CreateContext();
            var controller = Lock583.Prepare(new ClientPortalProfileController(db,
                    new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>()),
                    new PasswordHasher<Client>(), new TestEmailRecorder()),
                Lock583.User(new[] { new Claim(ClaimTypes.NameIdentifier, clientId.ToString()) }));
            var result = await controller.ChangePassword(current, next, again);
            return (result, controller.TempData["Error"] as string, controller.TempData["PortalSignInNote"] as string);
        }

        // Refused, and the password stays: too short, not the same twice, the wrong current one.
        Assert.Contains("at least 8 characters", (await ChangeAsync(OldPassword, "short", "short")).Error);
        Assert.Contains("do not match", (await ChangeAsync(OldPassword, NewPassword, NewPassword + "x")).Error);
        Assert.Contains("Enter your current password", (await ChangeAsync("not-the-password", NewPassword, NewPassword)).Error);
        await using (var db = testDb.CreateContext())
            Assert.Equal(hashBefore, (await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId)).PortalPasswordHash);

        // Accepted: they are sent to the sign-in page with the line that says why, and only the new password signs in.
        var changed = await ChangeAsync(OldPassword, NewPassword, NewPassword);
        var redirect = Assert.IsType<RedirectToActionResult>(changed.Result);
        Assert.Equal(("Login", "ClientPortalAccount"), (redirect.ActionName, redirect.ControllerName));
        Assert.Equal(ClientPortalProfileController.PasswordChanged, changed.Note);
        Assert.IsType<ViewResult>(await Lock583.ClientSignInAsync(testDb, "ann@example.com", OldPassword));
        Assert.IsType<RedirectToActionResult>(await Lock583.ClientSignInAsync(testDb, "ann@example.com", NewPassword));
    }

    [Fact]
    public void The_screens_offer_the_three_ways_and_Revoke_Access_is_still_there()
    {
        var web = Path.Combine(RepoRoot(), "src", "IPRO.Web");
        var clientPage = File.ReadAllText(Path.Combine(web, "Views", "Clients", "Details.cshtml"));
        Assert.Contains("asp-action=\"ResetPortalPassword\"", clientPage);
        Assert.Contains("Reset Password</button>", clientPage);
        Assert.Contains("Revoke Access</button>", clientPage);                       // decision 77: Revoke stays, by that name

        var signIn = File.ReadAllText(Path.Combine(web, "Views", "ClientPortalAccount", "Login.cshtml"));
        Assert.Contains("asp-action=\"ForgotPassword\"", signIn);
        Assert.Contains("Forgot your password?", signIn);
        Assert.Contains("TempData[\"PortalSignInNote\"]", signIn);

        var forgot = File.ReadAllText(Path.Combine(web, "Views", "ClientPortalAccount", "ForgotPassword.cshtml"));
        Assert.Contains("ClientPortalPasswordReset.Sent", forgot);
        Assert.Contains("<label for=\"f-email\"", forgot);

        var activate = File.ReadAllText(Path.Combine(web, "Views", "ClientPortalAccount", "Activate.cshtml"));
        Assert.Contains("Choose a New Password", activate);
        Assert.Contains("Activate Your Portal", activate);

        var profile = File.ReadAllText(Path.Combine(web, "Views", "ClientPortalProfile", "Index.cshtml"));
        Assert.Contains("asp-action=\"ChangePassword\"", profile);
        Assert.Contains("<label for=\"f-currentPassword\"", profile);

        // The forgot-password door has the sign-in's own limit against hammering, and answers no sooner than a refused sign-in.
        var account = File.ReadAllText(Path.Combine(web, "Controllers", "ClientPortalAccountController.cs"));
        var at = account.IndexOf("public async Task<IActionResult> ForgotPassword(string email", StringComparison.Ordinal);
        Assert.True(at > 0);
        Assert.Contains("[EnableRateLimiting(EndpointRateLimits.SignIn)]", account.Substring(at - 120, 120));
        Assert.Contains("await SignInLockout.PadAsync(started);", account.Substring(at, 2600));
    }

    private static string TokenIn(string html)
    {
        var match = Regex.Match(html, @"Activate\?token=([A-Za-z0-9_\-%\.~]+)");
        Assert.True(match.Success, "no activation link in the email");
        return Uri.UnescapeDataString(match.Groups[1].Value);
    }

    private static ClientsController Clients(IPRODbContext db, int agentId, IEmailService email) =>
        Lock583.Prepare(new ClientsController(new ClientService(new UnitOfWork(db), db), null!,
                new UnitOfWork(db), db, new Lock583.GrantAll(), email, null!, null!, new EphemeralDataProtectionProvider(), Lock583.Config,
                new EmailConsentService(db, Lock583.Config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>())),
            Lock583.User(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString(System.Globalization.CultureInfo.InvariantCulture)) }));

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "IPRO.Web"))) dir = dir.Parent;
        return dir!.FullName;
    }
}
