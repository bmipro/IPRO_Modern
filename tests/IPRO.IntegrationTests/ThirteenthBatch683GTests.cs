using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 13, group G:
//   D03-04  the password-reset and portal-invitation tokens were stored as they are emailed; the rows now keep
//           only a SHA-256 (AccountLinkTokens), the invitation link is shown once, and a start-up step hashes
//           the tokens that were already stored
//   KEY-3   "Key Vault did not answer" was read as "the keys are gone": a right two-step code counted as a
//           wrong one, and a closed account's Google revocation was dropped
public class ThirteenthBatch683GTests
{
    private const string EarlierToken = "0123456789abcdef0123456789abcdef";   // what Guid.NewGuid().ToString("N") made

    // ================================================================ D03-04: the reset link

    [Fact]
    public async Task A_reset_leaves_only_a_hash_on_the_row_and_what_is_stored_opens_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d0304a", "d0304a@example.test");

        var issued = await AskResetAsync(testDb, "d0304a@example.test");
        Assert.NotNull(issued);
        var stored = await StoredResetAsync(testDb, agentId);

        Assert.Equal(64, stored.Token!.Length);
        Assert.Matches("^[0-9a-f]{64}$", stored.Token);
        Assert.NotEqual(issued!.Token, stored.Token);
        Assert.Equal(AccountLinkTokens.Hash(issued.Token), stored.Token);
        Assert.False(AccountLinkTokens.IsEarlierForm(issued.Token));

        // The emailed token opens the page; the value a reader of the database sees does not.
        Assert.Equal(agentId, (await FindByResetTokenAsync(testDb, issued.Token))!.Id);
        Assert.Null(await FindByResetTokenAsync(testDb, stored.Token!));
        await using (var db = testDb.CreateContext())
            Assert.False(await Agents(db).ResetPasswordByTokenAsync(stored.Token!, "a-password-from-the-row"));
        Assert.Equal(stored.Token, (await StoredResetAsync(testDb, agentId)).Token);
    }

    [Fact]
    public async Task A_reset_link_still_runs_out_after_its_hour_and_works_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d0304b", "d0304b@example.test");

        var issued = await AskResetAsync(testDb, "d0304b@example.test");
        var stored = await StoredResetAsync(testDb, agentId);
        Assert.InRange(stored.ExpiresAt!.Value, DateTime.UtcNow.AddMinutes(58), DateTime.UtcNow.AddMinutes(61));

        // Run out: the same token no longer opens.
        await using (var db = testDb.CreateContext())
            await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.PasswordResetTokenExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        Assert.Null(await FindByResetTokenAsync(testDb, issued!.Token));
        await using (var db = testDb.CreateContext())
            Assert.False(await Agents(db).ResetPasswordByTokenAsync(issued.Token, "a-brand-new-one"));

        // In time again: it sets the password once, and the row is then empty.
        await using (var db = testDb.CreateContext())
            await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u.SetProperty(a => a.PasswordResetTokenExpiresAt, DateTime.UtcNow.AddMinutes(30)));
        await using (var db = testDb.CreateContext())
            Assert.True(await Agents(db).ResetPasswordByTokenAsync(issued.Token, "a-brand-new-one"));
        var after = await StoredResetAsync(testDb, agentId);
        Assert.Null(after.Token);
        Assert.Null(after.ExpiresAt);
        Assert.Null(await FindByResetTokenAsync(testDb, issued.Token));
    }

    // ================================================================ D03-04: the invitation

    [Fact]
    public async Task An_invitation_leaves_only_a_hash_on_the_row_and_what_is_stored_activates_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d0304c", "d0304c@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "ivy@example.test");
        var email = new RecordingEmail();

        Assert.IsType<RedirectToActionResult>(await AsAdviserAsync(testDb, agentId, new KeptTempData(), email, c => c.InvitePortal(clientId)));
        var token = TokenIn(Assert.Single(email.Sent).Html);
        var stored = await StoredInviteAsync(testDb, clientId);

        Assert.Matches("^[0-9a-f]{64}$", stored.Token!);
        Assert.NotEqual(token, stored.Token);
        Assert.Equal(AccountLinkTokens.Hash(token), stored.Token);
        Assert.DoesNotContain(stored.Token!, email.Sent.Single().Html);
        Assert.InRange(stored.ExpiresAt!.Value, DateTime.UtcNow.AddDays(7).AddMinutes(-2), DateTime.UtcNow.AddDays(7).AddMinutes(1));

        // What the row holds activates nothing, by the page or by the form.
        Assert.IsType<NotFoundResult>(await ActivatePageAsync(testDb, stored.Token!));
        Assert.IsType<NotFoundResult>(await ActivateAsync(testDb, stored.Token!, "a-password-from-the-row"));
        Assert.Null((await StoredInviteAsync(testDb, clientId)).ActivatedAt);

        // The emailed token does, once.
        Assert.IsType<ViewResult>(await ActivatePageAsync(testDb, token));
        Assert.IsType<RedirectToActionResult>(await ActivateAsync(testDb, token, "chosen-password"));
        var after = await StoredInviteAsync(testDb, clientId);
        Assert.NotNull(after.ActivatedAt);
        Assert.Null(after.Token);
        Assert.IsType<NotFoundResult>(await ActivatePageAsync(testDb, token));
    }

    // 683 (X02-03): the same client is not emailed an invitation twice within two minutes, so a test that resends
    // moves the last invitation's time back, as if the adviser pressed Resend later.
    private static async Task AWhileAfterTheInviteAsync(TestDatabase testDb, int clientId)
    {
        await using var db = testDb.CreateContext();
        await db.Clients.Where(c => c.Id == clientId)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.PortalInviteEmailedAt, DateTime.UtcNow.AddMinutes(-10)));
    }

    [Fact]
    public async Task The_activation_link_is_shown_once_after_Invite_and_after_Resend_and_Resend_ends_the_earlier_link()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d0304d", "d0304d@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "ivy@example.test");
        var otherClientId = await SeedClientAsync(testDb, agentId, "other@example.test");
        var email = new RecordingEmail();
        var browser = new KeptTempData();   // the adviser's TempData, from one request to the next

        // Invite, then the page it redirects to: the link in the email, shown this once.
        await AsAdviserAsync(testDb, agentId, browser, email, c => c.InvitePortal(clientId));
        var firstToken = TokenIn(email.Sent.Last().Html);
        var shown = await ShownLinkAsync(testDb, agentId, browser, clientId);
        Assert.NotNull(shown);
        Assert.Equal(firstToken, TokenIn(shown!));
        Assert.StartsWith("https://app.example.test/ClientPortalAccount/Activate?token=", shown);

        // A later visit (a reload included): not shown again, and it cannot be: the row has no token.
        Assert.Null(await ShownLinkAsync(testDb, agentId, browser, clientId));
        Assert.Null(await ShownLinkAsync(testDb, agentId, browser, clientId));

        // Resend: a new link, shown once; the earlier link stops working.
        await AWhileAfterTheInviteAsync(testDb, clientId);   // X02-03: one client is not invited twice in two minutes
        await AsAdviserAsync(testDb, agentId, browser, email, c => c.InvitePortal(clientId));
        var secondToken = TokenIn(email.Sent.Last().Html);
        Assert.NotEqual(firstToken, secondToken);
        Assert.Equal(secondToken, TokenIn((await ShownLinkAsync(testDb, agentId, browser, clientId))!));
        Assert.Null(await ShownLinkAsync(testDb, agentId, browser, clientId));
        Assert.IsType<NotFoundResult>(await ActivatePageAsync(testDb, firstToken));
        Assert.IsType<ViewResult>(await ActivatePageAsync(testDb, secondToken));

        // A link made for one client is never shown on another client's page, and opening that other page
        // first (a second tab) does not use it up: the client's own page still shows it, once.
        await AWhileAfterTheInviteAsync(testDb, clientId);
        await AsAdviserAsync(testDb, agentId, browser, email, c => c.InvitePortal(clientId));
        var thirdToken = TokenIn(email.Sent.Last().Html);
        Assert.Null(await ShownLinkAsync(testDb, agentId, browser, otherClientId));
        Assert.Null(await ShownLinkAsync(testDb, agentId, browser, otherClientId));
        Assert.Equal(thirdToken, TokenIn((await ShownLinkAsync(testDb, agentId, browser, clientId))!));
        Assert.Null(await ShownLinkAsync(testDb, agentId, browser, clientId));
    }

    [Fact]
    public async Task When_the_invite_email_fails_the_link_is_still_shown_once_for_the_adviser_to_pass_on()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d0304e", "d0304e@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "ivy@example.test");
        var browser = new KeptTempData();

        await AsAdviserAsync(testDb, agentId, browser, new RecordingEmail { Fail = true }, c => c.InvitePortal(clientId));
        var stored = await StoredInviteAsync(testDb, clientId);
        var shown = await ShownLinkAsync(testDb, agentId, browser, clientId);
        Assert.NotNull(shown);
        Assert.Equal(stored.Token, AccountLinkTokens.Hash(TokenIn(shown!)));
        Assert.IsType<ViewResult>(await ActivatePageAsync(testDb, TokenIn(shown!)));
        Assert.Null(await ShownLinkAsync(testDb, agentId, browser, clientId));
    }

    [Fact]
    public async Task An_invitation_still_runs_out()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d0304f", "d0304f@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "ivy@example.test");
        var email = new RecordingEmail();
        await AsAdviserAsync(testDb, agentId, new KeptTempData(), email, c => c.InvitePortal(clientId));
        var token = TokenIn(email.Sent.Single().Html);
        Assert.IsType<ViewResult>(await ActivatePageAsync(testDb, token));

        await using (var db = testDb.CreateContext())
            await db.Clients.Where(c => c.Id == clientId).ExecuteUpdateAsync(u => u.SetProperty(c => c.PortalInviteTokenExpiresAt, DateTime.UtcNow.AddMinutes(-1)));
        Assert.IsType<NotFoundResult>(await ActivatePageAsync(testDb, token));
        Assert.IsType<NotFoundResult>(await ActivateAsync(testDb, token, "chosen-password"));
    }

    // ================================================================ D03-04: links already out on release day

    [Fact]
    public async Task Links_issued_before_the_release_open_after_the_start_up_step_and_a_second_run_changes_nothing()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d0304g", "d0304g@example.test");
        var untouchedAgent = await Lock583.SeedAgentAsync(testDb, "d0304h", "d0304h@example.test");
        var clientId = await SeedClientAsync(testDb, agentId, "ivy@example.test");
        var uninvited = await SeedClientAsync(testDb, agentId, "nobody@example.test");
        const string inviteToken = "fedcba9876543210fedcba9876543210";
        await using (var db = testDb.CreateContext())
        {
            // As the release before this one stored them: the token itself.
            await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.PasswordResetToken, EarlierToken)
                .SetProperty(a => a.PasswordResetTokenExpiresAt, DateTime.UtcNow.AddMinutes(40)));
            await db.Clients.Where(c => c.Id == clientId).ExecuteUpdateAsync(u => u
                .SetProperty(c => c.PortalInviteToken, inviteToken)
                .SetProperty(c => c.PortalInviteTokenExpiresAt, DateTime.UtcNow.AddDays(3)));
        }

        await using (var db = testDb.CreateContext())
            await StartupSchemaRepair.HashStoredAccountLinkTokensAsync(db);

        var reset = await StoredResetAsync(testDb, agentId);
        var invite = await StoredInviteAsync(testDb, clientId);
        Assert.Equal(AccountLinkTokens.Hash(EarlierToken), reset.Token);
        Assert.Equal(AccountLinkTokens.Hash(inviteToken), invite.Token);
        Assert.Null((await StoredResetAsync(testDb, untouchedAgent)).Token);   // nothing where there was nothing
        Assert.Null((await StoredInviteAsync(testDb, uninvited)).Token);
        // The expiry is as it was: the step changes the token column only.
        Assert.InRange(reset.ExpiresAt!.Value, DateTime.UtcNow.AddMinutes(38), DateTime.UtcNow.AddMinutes(41));
        Assert.InRange(invite.ExpiresAt!.Value, DateTime.UtcNow.AddDays(3).AddMinutes(-2), DateTime.UtcNow.AddDays(3).AddMinutes(1));

        // A second start changes nothing.
        await using (var db = testDb.CreateContext())
            await StartupSchemaRepair.HashStoredAccountLinkTokensAsync(db);
        Assert.Equal(reset.Token, (await StoredResetAsync(testDb, agentId)).Token);
        Assert.Equal(invite.Token, (await StoredInviteAsync(testDb, clientId)).Token);

        // The links emailed before the release still open (in whatever case the mail program kept them).
        Assert.Equal(agentId, (await FindByResetTokenAsync(testDb, EarlierToken))!.Id);
        Assert.Equal(agentId, (await FindByResetTokenAsync(testDb, EarlierToken.ToUpperInvariant()))!.Id);
        Assert.IsType<ViewResult>(await ActivatePageAsync(testDb, inviteToken));
        // And what the rows hold now opens nothing.
        Assert.Null(await FindByResetTokenAsync(testDb, reset.Token!));
        Assert.IsType<NotFoundResult>(await ActivatePageAsync(testDb, invite.Token!));
    }

    [Fact]
    public async Task A_token_the_old_release_wrote_while_the_new_one_started_still_opens_but_a_stored_hash_is_never_a_token()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var plainAgent = await Lock583.SeedAgentAsync(testDb, "d0304i", "d0304i@example.test");
        var hashedAgent = await Lock583.SeedAgentAsync(testDb, "d0304j", "d0304j@example.test");
        var plainClient = await SeedClientAsync(testDb, plainAgent, "plain@example.test");
        var hashedClient = await SeedClientAsync(testDb, hashedAgent, "hashed@example.test");
        const string otherToken = "00112233445566778899aabbccddeeff";
        var hashOfEarlier = AccountLinkTokens.Hash(EarlierToken);
        var hashOfOther = AccountLinkTokens.Hash(otherToken);
        await using (var db = testDb.CreateContext())
        {
            var inAnHour = DateTime.UtcNow.AddHours(1);
            // Written plain AFTER the start-up step ran (the step is not run in this test).
            await db.AgentUsers.Where(a => a.Id == plainAgent).ExecuteUpdateAsync(u => u.SetProperty(a => a.PasswordResetToken, EarlierToken).SetProperty(a => a.PasswordResetTokenExpiresAt, inAnHour));
            await db.Clients.Where(c => c.Id == plainClient).ExecuteUpdateAsync(u => u.SetProperty(c => c.PortalInviteToken, EarlierToken).SetProperty(c => c.PortalInviteTokenExpiresAt, inAnHour));
            // As this release stores them.
            await db.AgentUsers.Where(a => a.Id == hashedAgent).ExecuteUpdateAsync(u => u.SetProperty(a => a.PasswordResetToken, hashOfOther).SetProperty(a => a.PasswordResetTokenExpiresAt, inAnHour));
            await db.Clients.Where(c => c.Id == hashedClient).ExecuteUpdateAsync(u => u.SetProperty(c => c.PortalInviteToken, hashOfOther).SetProperty(c => c.PortalInviteTokenExpiresAt, inAnHour));
        }

        // The bridge: the plain row opens with its own token.
        Assert.Equal(plainAgent, (await FindByResetTokenAsync(testDb, EarlierToken))!.Id);
        Assert.IsType<ViewResult>(await ActivatePageAsync(testDb, EarlierToken));
        // The hashed row opens with its token and with nothing else.
        Assert.Equal(hashedAgent, (await FindByResetTokenAsync(testDb, otherToken))!.Id);
        Assert.IsType<ViewResult>(await ActivatePageAsync(testDb, otherToken));

        // A stored hash presented as a token: never (64 characters cannot take the bridge, and its own hash matches nothing).
        Assert.Null(await FindByResetTokenAsync(testDb, hashOfOther));
        Assert.IsType<NotFoundResult>(await ActivatePageAsync(testDb, hashOfOther));
        Assert.IsType<NotFoundResult>(await ActivateAsync(testDb, hashOfOther, "a-password-from-the-row"));
        // Nor the hash of a plain row's token, nor half of a stored hash dressed as an earlier token.
        Assert.Null(await FindByResetTokenAsync(testDb, hashOfEarlier));
        Assert.IsType<NotFoundResult>(await ActivatePageAsync(testDb, hashOfEarlier));
        Assert.Null(await FindByResetTokenAsync(testDb, hashOfOther[..32]));
        Assert.IsType<NotFoundResult>(await ActivatePageAsync(testDb, hashOfOther[..32]));

        var forHash = AccountLinkTokens.ForLookup(hashOfOther)!;
        Assert.Equal(forHash.Hash, forHash.Earlier);              // no plain comparison for a 64-character value
        Assert.NotEqual(hashOfOther, forHash.Hash);
        var forEarlier = AccountLinkTokens.ForLookup(EarlierToken.ToUpperInvariant())!;
        Assert.Equal(EarlierToken, forEarlier.Earlier);
        Assert.Equal(hashOfEarlier, forEarlier.Hash);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0123456789abcdef012")]                                                                                       // 19 characters
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]   // 101 characters
    public async Task What_cannot_be_a_token_is_looked_up_nowhere(string? token)
    {
        Assert.Null(AccountLinkTokens.ForLookup(token));

        // Every adviser and uninvited client has NULL in the column: none of them is found by "no token".
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "d0304k", "d0304k@example.test");
        await SeedClientAsync(testDb, agentId, "ivy@example.test");
        Assert.Null(await FindByResetTokenAsync(testDb, token!));
        Assert.IsType<NotFoundResult>(await ActivatePageAsync(testDb, token!));
    }

    [Fact]
    public void A_new_token_is_long_random_and_needs_no_escaping()
    {
        var a = AccountLinkTokens.New();
        var b = AccountLinkTokens.New();
        Assert.NotEqual(a, b);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", a);
        Assert.Equal(a, Uri.EscapeDataString(a));
        Assert.Equal(64, AccountLinkTokens.Hash(a).Length);
        Assert.True(AccountLinkTokens.IsEarlierForm(EarlierToken));
        Assert.False(AccountLinkTokens.IsEarlierForm(EarlierToken + "0"));
        Assert.False(AccountLinkTokens.IsEarlierForm("0123456789abcdef0123456789abcdeg"));
    }

    [Fact]
    public void The_portal_hashes_the_stored_tokens_at_start_up_and_SuperAdmin_never_does()
    {
        var portal = Lock583.Read(@"src\IPRO.Web\Program.cs");
        const string step = "    await StartupGuard.RunStepAsync(\"StartupSchemaRepair.HashStoredAccountLinkTokensAsync\", () => StartupSchemaRepair.HashStoredAccountLinkTokensAsync(db), db, app.Logger);";
        Assert.Contains(step, portal);
        // After the step that makes sure the columns are there.
        var columns = portal.IndexOf("StartupSchemaRepair.EnsureClientPortalSchemaAsync(db)", StringComparison.Ordinal);
        Assert.True(columns > 0 && portal.IndexOf(step, StringComparison.Ordinal) > columns);
        // SuperAdmin may start before the portal does: if it hashed the tokens, an older portal still running
        // would refuse every link already emailed.
        Assert.DoesNotContain("HashStoredAccountLinkTokensAsync", Lock583.Read(@"src\IPRO.Admin\Program.cs"));
    }

    // ================================================================ KEY-3: two-step sign-in

    [Fact]
    public async Task When_the_vault_does_not_answer_the_right_code_is_not_counted_nobody_is_locked_and_nobody_is_signed_in()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "key3a", "key3a@example.test");
        var (secret, recoveryCodes) = await TwoStep593.TurnOnAppAsync(testDb, "key3a");
        var account = TwoStepAccount.Adviser(agentId);

        var protection = new FailingProtection(TwoStep593.Protection, "IPRO.Web.TwoStep.Secret.v1") { Failure = NotReached() };
        var browser = new TwoStepBrowser(testDb, protection);
        await browser.AccountAsync(c => c.Login("key3a", Lock583.Password));

        // Eight tries with the RIGHT code while the vault is out: five would have locked it, before.
        for (var i = 1; i <= 8; i++)
        {
            // The page says why, not "That code is not right".
            Assert.Equal(TwoStepMessages.CouldNotCheck, await browser.VerifyErrorAsync(browser.CodeFor(secret)));
            Assert.Null(browser.SignedIn);
        }
        // A wrong code typed during the outage reads the same (nothing can be checked), and is not counted either.
        Assert.Equal(TwoStepMessages.CouldNotCheck, await browser.VerifyErrorAsync(browser.WrongCodeFor(secret)));
        var row = await TwoStep593.RowAsync(testDb, account);
        Assert.Equal(0, row!.FailedCodeCount);
        Assert.Equal(0, row.WrongCodes);
        Assert.Null(row.CodeLockedUntil);
        Assert.Empty(browser.LockNotices.CodeLocks);
        Assert.Contains(browser.Log.Lines, l => l.Level == LogLevel.Error && l.Text.Contains("683 (KEY-3)") && l.Text.Contains("not counted as wrong"));
        Assert.DoesNotContain(browser.Log.Lines, l => l.Text.Contains("Two-step sign-in locked"));

        // A recovery code needs no key: it still signs the person in during the outage.
        Assert.IsType<RedirectResult>(await browser.TwoStepAsync(c => c.Verify(recoveryCodes[0])));
        Assert.NotNull(browser.SignedIn);

        // The vault answers again: a wrong code reads as a wrong code, and the same person signs in with their code.
        protection.Failure = null;
        var later = new TwoStepBrowser(testDb, protection);
        await later.AccountAsync(c => c.Login("key3a", Lock583.Password));
        Assert.Equal(TwoStepMessages.WrongCode, await later.VerifyErrorAsync(later.WrongCodeFor(secret)));
        Assert.IsType<RedirectResult>(await later.TwoStepAsync(c => c.Verify(later.CodeFor(secret))));
        Assert.NotNull(later.SignedIn);
    }

    [Fact]
    public async Task The_gate_says_the_keys_were_out_of_reach_and_gives_the_try_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "key3b", "key3b@example.test");
        var (secret, _) = await TwoStep593.TurnOnAppAsync(testDb, "key3b");
        var account = TwoStepAccount.Adviser(agentId);
        var protection = new FailingProtection(TwoStep593.Protection, "IPRO.Web.TwoStep.Secret.v1");
        var browser = new TwoStepBrowser(testDb, protection);

        // One honestly wrong code first: counted, as always.
        await using (var db = testDb.CreateContext())
        {
            var gate = browser.Gate(db);
            Assert.Equal(TwoStepGate.CodeResult.Wrong, await gate.CheckCodeAsync(new DefaultHttpContext(), account, browser.WrongCodeFor(secret)));
            Assert.False(gate.KeysOutOfReach);
            Assert.Equal(TwoStepMessages.WrongCode, gate.MessageFor(TwoStepGate.CodeResult.Wrong, false));
        }
        var counted = await TwoStep593.RowAsync(testDb, account);
        Assert.Equal(1, counted!.FailedCodeCount);
        Assert.Equal(1, counted.WrongCodes);

        // The vault out: Wrong (nobody is in), with the reason, and both counts exactly where they were.
        protection.Failure = NotReached();
        await using (var db = testDb.CreateContext())
        {
            var gate = browser.Gate(db);
            Assert.Equal(TwoStepGate.CodeResult.Wrong, await gate.CheckCodeAsync(new DefaultHttpContext(), account, browser.CodeFor(secret)));
            Assert.True(gate.KeysOutOfReach);
            Assert.Equal(TwoStepMessages.CouldNotCheck, gate.MessageFor(TwoStepGate.CodeResult.Wrong, false));
            Assert.Equal(TwoStepMessages.LockedAdviser, gate.MessageFor(TwoStepGate.CodeResult.Locked, false));
            Assert.Null(gate.UnprotectSecret(counted.ProtectedSecret, out var notReached));
            Assert.True(notReached);

            // The flag is for one check: the next one on the same gate starts clean.
            protection.Failure = null;
            Assert.Equal(TwoStepGate.CodeResult.Wrong, await gate.CheckCodeAsync(new DefaultHttpContext(), account, browser.WrongCodeFor(secret)));
            Assert.False(gate.KeysOutOfReach);
        }
        var after = await TwoStep593.RowAsync(testDb, account);
        Assert.Equal(2, after!.FailedCodeCount);   // the two honest wrong codes, and nothing for the outage
        Assert.Equal(2, after.WrongCodes);
    }

    [Fact]
    public async Task A_key_that_is_really_gone_counts_as_before_and_locks_after_five()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "key3c", "key3c@example.test");
        var (secret, _) = await TwoStep593.TurnOnAppAsync(testDb, "key3c");
        var account = TwoStepAccount.Adviser(agentId);

        // Not in the ring, or the value damaged: a bare CryptographicException, or one around a FormatException.
        var protection = new FailingProtection(TwoStep593.Protection, "IPRO.Web.TwoStep.Secret.v1") { Failure = new CryptographicException("The key {guid} was not found in the key ring.") };
        var browser = new TwoStepBrowser(testDb, protection);
        await browser.AccountAsync(c => c.Login("key3c", Lock583.Password));
        for (var i = 1; i <= 2; i++)
            Assert.Equal(TwoStepMessages.WrongCode, await browser.VerifyErrorAsync(browser.CodeFor(secret)));
        protection.Failure = new CryptographicException("not a sealed value", new FormatException("bad base64"));
        for (var i = 3; i <= 4; i++)
            Assert.Equal(TwoStepMessages.WrongCode, await browser.VerifyErrorAsync(browser.CodeFor(secret)));
        Assert.Equal(TwoStepMessages.LockedAdviser, await browser.VerifyErrorAsync(browser.CodeFor(secret)));

        var row = await TwoStep593.RowAsync(testDb, account);
        Assert.Equal(5, row!.WrongCodes);
        Assert.NotNull(row.CodeLockedUntil);
        Assert.Equal(account, Assert.Single(browser.LockNotices.CodeLocks));
        Assert.Null(browser.SignedIn);
        Assert.Contains(browser.Log.Lines, l => l.Level == LogLevel.Error && l.Text.Contains("An authenticator secret could not be read"));
    }

    [Fact]
    public async Task A_try_given_back_never_goes_below_zero_and_never_undoes_a_lock()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "key3d", "key3d@example.test");
        await TwoStep593.TurnOnEmailAsync(testDb, agentId);
        var account = TwoStepAccount.Adviser(agentId);
        var now = DateTime.UtcNow;

        await using var db = testDb.CreateContext();
        Assert.Equal(0, await TwoStepTries.GiveBackAsync(db, account));                       // nothing taken, nothing given
        Assert.Equal(0, (await TwoStepStore.FindAsync(db, account))!.FailedCodeCount);

        Assert.True(await TwoStepStore.BeginCodeAsync(db, account, now));
        Assert.True(await TwoStepStore.BeginCodeAsync(db, account, now));
        Assert.Equal(1, await TwoStepTries.GiveBackAsync(db, account));
        Assert.Equal(1, (await TwoStepStore.FindAsync(db, account))!.FailedCodeCount);

        // Five wrong codes lock it; a try given back under the lock changes nothing.
        for (var i = 2; i <= TwoStepStore.WrongCodesBeforeLock; i++) Assert.True(await TwoStepStore.BeginCodeAsync(db, account, now));
        Assert.True(await TwoStepStore.CodeFailedAsync(db, account, now));
        Assert.Equal(0, await TwoStepTries.GiveBackAsync(db, account));
        var locked = await TwoStepStore.FindAsync(db, account);
        Assert.Equal(TwoStepStore.WrongCodesBeforeLock, locked!.FailedCodeCount);
        Assert.NotNull(locked.CodeLockedUntil);
    }

    // ================================================================ KEY-3: which failures mean "try later"

    [Fact]
    public void A_failure_to_reach_the_keys_is_told_from_keys_that_are_gone()
    {
        static CryptographicException Around(Exception? inner) => new("could not be opened", inner);

        // No answer from the vault, the identity, storage or the network.
        Assert.True(KeyRingReach.NotReached(Around(new System.Net.Http.HttpRequestException("no route"))));
        Assert.True(KeyRingReach.NotReached(Around(new System.Net.Sockets.SocketException(10060))));
        Assert.True(KeyRingReach.NotReached(Around(new System.IO.IOException("681: the second copy of the key ring cannot be read"))));
        Assert.True(KeyRingReach.NotReached(Around(new TimeoutException())));
        Assert.True(KeyRingReach.NotReached(Around(new TaskCanceledException())));
        Assert.True(KeyRingReach.NotReached(Around(new Azure.RequestFailedException(503, "Service Unavailable"))));
        Assert.True(KeyRingReach.NotReached(Around(new Azure.RequestFailedException(429, "Too Many Requests"))));
        // However deep the framework or the library wrapped it.
        Assert.True(KeyRingReach.NotReached(Around(new InvalidOperationException("wrapped", new System.Net.Http.HttpRequestException("no route")))));
        Assert.True(KeyRingReach.NotReached(Around(new AggregateException("Retry failed after 4 tries.", new InvalidOperationException("x"), new Azure.RequestFailedException(500, "boom")))));
        Assert.True(KeyRingReach.NotReached(Around(new CryptographicException("again", new TimeoutException()))));

        // The key is not in the ring, or the value is damaged: nothing will ever open it.
        Assert.False(KeyRingReach.NotReached(new CryptographicException("The key was not found in the key ring.")));
        Assert.False(KeyRingReach.NotReached(Around(null)));
        Assert.False(KeyRingReach.NotReached(Around(new CryptographicException("The payload was invalid."))));
        Assert.False(KeyRingReach.NotReached(Around(new FormatException("not base64"))));
        Assert.False(KeyRingReach.NotReached(Around(new InvalidOperationException("something else"))));
        Assert.False(KeyRingReach.NotReached(Around(new AggregateException(new FormatException(), new ArgumentException()))));

        // Key Vault answered and said no: access taken away or the key disabled (403), the key deleted (404).
        // Waiting does not cure that, so it is "gone", however it was wrapped.
        Assert.False(KeyRingReach.NotReached(Around(new Azure.RequestFailedException(403, "Forbidden"))));
        Assert.False(KeyRingReach.NotReached(Around(new Azure.RequestFailedException(404, "KeyNotFound"))));
        Assert.False(KeyRingReach.NotReached(Around(new InvalidOperationException("wrapped", new Azure.RequestFailedException(404, "KeyNotFound")))));
        Assert.False(KeyRingReach.NotReached(Around(new AggregateException(new Azure.RequestFailedException(403, "Forbidden")))));
        Assert.False(KeyRingReach.NotReached(Around(new Azure.RequestFailedException(403, "Forbidden", new System.Net.Http.HttpRequestException("inner")))));
    }

    // ================================================================ KEY-3: a closed account's Google access

    [Fact]
    public async Task A_closed_accounts_google_revocation_is_kept_while_the_vault_does_not_answer_and_done_when_it_does()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var inner = new EphemeralDataProtectionProvider();
        var protection = new FailingProtection(inner, "IPRO.Web.GoogleCalendar.Tokens.v1") { Failure = new CryptographicException("could not be opened", new Azure.RequestFailedException(503, "Service Unavailable")) };
        await using (var db = testDb.CreateContext())
        {
            db.GoogleRevocations.Add(new GoogleRevocation { EncryptedRefreshToken = inner.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1").Protect("refresh-token") });
            await db.SaveChangesAsync();
        }

        // Eight runs (two hours) with the vault out: the row is still there, uncounted, and Google was not asked.
        var google = new StubGoogle();
        var log = new RecordingLogger();
        for (var run = 1; run <= 8; run++)
        {
            await using var db = testDb.CreateContext();
            await SyncJob(db, google, protection, log).RunAsync();
        }
        await using (var db = testDb.CreateContext())
        {
            var owed = await db.GoogleRevocations.AsNoTracking().SingleAsync();
            Assert.Equal(0, owed.Attempts);
            Assert.NotNull(owed.LastAttemptAt);   // when it was last tried, so waiting rows go behind new ones
        }
        Assert.Null(google.RevokedToken);
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("683 (KEY-3)") && l.Text.Contains("kept and tried again"));
        Assert.DoesNotContain(log.Lines, l => l.Text.Contains("could not be read, so its access was not withdrawn"));

        // The vault answers: the access is withdrawn at Google and the row goes.
        protection.Failure = null;
        await using (var db = testDb.CreateContext())
            await SyncJob(db, google, protection, log).RunAsync();
        Assert.Equal("refresh-token", google.RevokedToken);
        await using (var db = testDb.CreateContext())
            Assert.False(await db.GoogleRevocations.AnyAsync());
    }

    [Fact]
    public async Task Revocations_that_are_waiting_for_the_vault_do_not_hold_back_the_ones_behind_them()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var inner = new EphemeralDataProtectionProvider();
        var protection = new FailingProtection(inner, "IPRO.Web.GoogleCalendar.Tokens.v1") { Failure = NotReached() };
        var sealedToken = inner.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1").Protect("refresh-token");
        await using (var db = testDb.CreateContext())
        {
            // One more than a run takes (50).
            for (var i = 0; i < 51; i++) db.GoogleRevocations.Add(new GoogleRevocation { EncryptedRefreshToken = sealedToken });
            await db.SaveChangesAsync();
        }
        var google = new StubGoogle();

        await using (var db = testDb.CreateContext())
            await SyncJob(db, google, protection, new RecordingLogger()).RunAsync();
        int lastId;
        await using (var db = testDb.CreateContext())
        {
            Assert.Equal(50, await db.GoogleRevocations.CountAsync(r => r.LastAttemptAt != null));
            lastId = await db.GoogleRevocations.Where(r => r.LastAttemptAt == null).Select(r => r.Id).SingleAsync();
            Assert.Equal(await db.GoogleRevocations.MaxAsync(r => r.Id), lastId);
        }

        // The next run starts with the one not yet tried (before: the same first 50, for ever).
        await using (var db = testDb.CreateContext())
            await SyncJob(db, google, protection, new RecordingLogger()).RunAsync();
        await using (var db = testDb.CreateContext())
        {
            Assert.NotNull(await db.GoogleRevocations.Where(r => r.Id == lastId).Select(r => r.LastAttemptAt).SingleAsync());
            Assert.Equal(51, await db.GoogleRevocations.CountAsync());
            Assert.Equal(0, await db.GoogleRevocations.SumAsync(r => r.Attempts));
        }
    }

    [Theory]
    [InlineData(403)]
    [InlineData(404)]
    public async Task A_google_token_whose_key_the_vault_refuses_is_dropped_not_kept_for_ever(int status)
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var inner = new EphemeralDataProtectionProvider();
        var protection = new FailingProtection(inner, "IPRO.Web.GoogleCalendar.Tokens.v1") { Failure = new CryptographicException("could not be opened", new Azure.RequestFailedException(status, "refused")) };
        await using (var db = testDb.CreateContext())
        {
            db.GoogleRevocations.Add(new GoogleRevocation { EncryptedRefreshToken = inner.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1").Protect("refresh-token") });
            await db.SaveChangesAsync();
        }
        var log = new RecordingLogger();
        await using (var db = testDb.CreateContext())
            await SyncJob(db, new StubGoogle(), protection, log).RunAsync();

        await using (var db = testDb.CreateContext())
            Assert.False(await db.GoogleRevocations.AnyAsync());
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Error && l.Text.Contains("could not be read, so its access was not withdrawn"));
    }

    [Fact]
    public async Task A_google_token_whose_key_is_really_gone_is_still_dropped_at_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var inner = new EphemeralDataProtectionProvider();
        var protection = new FailingProtection(inner, "IPRO.Web.GoogleCalendar.Tokens.v1") { Failure = new CryptographicException("The key was not found in the key ring.") };
        await using (var db = testDb.CreateContext())
        {
            db.GoogleRevocations.Add(new GoogleRevocation { EncryptedRefreshToken = inner.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1").Protect("refresh-token") });
            await db.SaveChangesAsync();
        }
        var google = new StubGoogle();
        var log = new RecordingLogger();
        await using (var db = testDb.CreateContext())
            await SyncJob(db, google, protection, log).RunAsync();

        await using (var db = testDb.CreateContext())
            Assert.False(await db.GoogleRevocations.AnyAsync());
        Assert.Null(google.RevokedToken);
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Error && l.Text.Contains("could not be read, so its access was not withdrawn"));
    }

    // ================================================================ KEY-3: the storage copy's time limit

    [Fact]
    public void The_key_rings_storage_copy_is_reached_with_a_time_limit()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), KeyRingCopy.CopyCallTimeout);
        Assert.Equal(2, KeyRingCopy.CopyCallRetries);
        var container = KeyRingCopy.CopyContainer("UseDevelopmentStorage=true");
        Assert.Equal(KeyRingCopy.Container, container.Name);

        Assert.Contains("            new IPRO.Web.Infrastructure.BlobKeyCopyStore(IPRO.Web.Infrastructure.KeyRingCopy.CopyContainer(keyCopyStorage), keyCopyName),",
            Lock583.Read(@"src\IPRO.Web\Program.cs"));
        var source = Lock583.Read(@"src\IPRO.Web\Infrastructure\KeyRingCopy.cs");
        Assert.Contains("        options.Retry.NetworkTimeout = CopyCallTimeout;", source);
        Assert.Contains("        options.Retry.MaxRetries = CopyCallRetries;", source);
        Assert.Contains("        return new BlobContainerClient(storageConnectionString, Container, options);", source);
    }

    // ================================================================ harness

    private static AgentService Agents(IPRODbContext db) => new(new UnitOfWork(db), new PasswordHasher<AgentUser>());

    private static async Task<IPRO.Business.Interfaces.PasswordResetIssued?> AskResetAsync(TestDatabase testDb, string email)
    {
        await using var db = testDb.CreateContext();
        return await Agents(db).InitiatePasswordResetAsync(email);
    }

    private static async Task<AgentUser?> FindByResetTokenAsync(TestDatabase testDb, string token)
    {
        await using var db = testDb.CreateContext();
        return await Agents(db).GetByValidPasswordResetTokenAsync(token);
    }

    private static async Task<(string? Token, DateTime? ExpiresAt)> StoredResetAsync(TestDatabase testDb, int agentId)
    {
        await using var db = testDb.CreateContext();
        var row = await db.AgentUsers.AsNoTracking().Where(a => a.Id == agentId).Select(a => new { a.PasswordResetToken, a.PasswordResetTokenExpiresAt }).SingleAsync();
        return (row.PasswordResetToken, row.PasswordResetTokenExpiresAt);
    }

    private static async Task<(string? Token, DateTime? ExpiresAt, DateTime? ActivatedAt)> StoredInviteAsync(TestDatabase testDb, int clientId)
    {
        await using var db = testDb.CreateContext();
        var row = await db.Clients.AsNoTracking().Where(c => c.Id == clientId).Select(c => new { c.PortalInviteToken, c.PortalInviteTokenExpiresAt, c.PortalActivatedAt }).SingleAsync();
        return (row.PortalInviteToken, row.PortalInviteTokenExpiresAt, row.PortalActivatedAt);
    }

    // A contact who has never been invited: no token, no password.
    private static async Task<int> SeedClientAsync(TestDatabase testDb, int agentId, string email)
    {
        await using var db = testDb.CreateContext();
        var client = new Client { AgentUserId = agentId, FirstName = "Ivy", LastName = "New", Email = email };
        db.Clients.Add(client);
        await db.SaveChangesAsync();
        return client.Id;
    }

    private static string TokenIn(string text)
    {
        var match = Regex.Match(text, @"/ClientPortalAccount/Activate\?token=([A-Za-z0-9_-]+)");
        Assert.True(match.Success, "no activation link in: " + text);
        return match.Groups[1].Value;
    }

    // One request by the signed-in adviser to the Clients pages; TempData goes from one request to the next
    // through `browser`, as the portal's cookie carries it.
    private static async Task<IActionResult> AsAdviserAsync(TestDatabase testDb, int agentId, KeptTempData browser, IEmailService email,
        Func<ClientsController, Task<IActionResult>> act)
    {
        await using var db = testDb.CreateContext();
        var controller = Lock583.Prepare(
            new ClientsController(new ClientService(new UnitOfWork(db), db), null!, new UnitOfWork(db), db, new Lock583.GrantAll(), email, null!, null!,
                new EphemeralDataProtectionProvider(), Lock583.Config, null!),
            Lock583.User(new Claim(ClaimTypes.NameIdentifier, agentId.ToString())));
        controller.TempData = new TempDataDictionary(controller.HttpContext, browser);
        var result = await act(controller);
        controller.TempData.Save();
        return result;
    }

    // What the client's page was given to show as the activation link (null: the "it is in the email" sentence).
    private static async Task<string?> ShownLinkAsync(TestDatabase testDb, int agentId, KeptTempData browser, int clientId)
    {
        var view = Assert.IsType<ViewResult>(await AsAdviserAsync(testDb, agentId, browser, new RecordingEmail(), c => c.Details(clientId)));
        return view.ViewData["ClientPortalActivateUrl"] as string;
    }

    private static async Task<IActionResult> ActivatePageAsync(TestDatabase testDb, string token)
    {
        await using var db = testDb.CreateContext();
        return await Lock583.ClientPortal(db, new RecordingLockNotices(), new RecordingLogger()).Activate(token);
    }

    private static async Task<IActionResult> ActivateAsync(TestDatabase testDb, string token, string password)
    {
        await using var db = testDb.CreateContext();
        return await Lock583.ClientPortal(db, new RecordingLockNotices(), new RecordingLogger()).Activate(token, password, password);
    }

    private sealed class KeptTempData : ITempDataProvider
    {
        private Dictionary<string, object> _values = new();
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>(_values);
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) => _values = new Dictionary<string, object>(values);
    }

    // What Data Protection gives a caller when Key Vault did not answer while a key was opened: its own
    // exception around the cause.
    private static CryptographicException NotReached() =>
        new("An error occurred during a cryptographic operation.", new System.Net.Http.HttpRequestException("the vault did not answer"));

    // The real key ring, except that opening anything sealed for one purpose throws `Failure` while it is set.
    private sealed class FailingProtection : IDataProtectionProvider
    {
        private readonly IDataProtectionProvider _inner;
        private readonly string _purpose;
        public Exception? Failure { get; set; }

        public FailingProtection(IDataProtectionProvider inner, string purpose)
        {
            _inner = inner;
            _purpose = purpose;
        }

        public IDataProtector CreateProtector(string purpose) =>
            new Protector(_inner.CreateProtector(purpose), this, string.Equals(purpose, _purpose, StringComparison.Ordinal));

        private sealed class Protector : IDataProtector
        {
            private readonly IDataProtector _real;
            private readonly FailingProtection _owner;
            private readonly bool _fails;

            public Protector(IDataProtector real, FailingProtection owner, bool fails)
            {
                _real = real;
                _owner = owner;
                _fails = fails;
            }

            public IDataProtector CreateProtector(string purpose) => new Protector(_real.CreateProtector(purpose), _owner, _fails);
            public byte[] Protect(byte[] plaintext) => _real.Protect(plaintext);
            public byte[] Unprotect(byte[] protectedData)
            {
                if (_fails && _owner.Failure is { } failure) throw failure;
                return _real.Unprotect(protectedData);
            }
        }
    }

    private static IPRO.Scheduler.GoogleCalendarSyncJob SyncJob(IPRODbContext db, IGoogleCalendarService google, IDataProtectionProvider protection, RecordingLogger log) =>
        new(db, google, protection, new Lock583.GrantAll(), log.For<IPRO.Scheduler.GoogleCalendarSyncJob>());

    private sealed class StubGoogle : IGoogleCalendarService
    {
        public string? RevokedToken { get; private set; }
        public string BuildAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri) => throw new NotSupportedException();
        public Task<(string AccessToken, DateTime ExpiresAt)> RefreshAccessTokenAsync(string refreshToken) => throw new NotSupportedException();
        public Task<GoogleEventListResult> ListEventsAsync(string accessToken, string calendarId, string? syncToken) => throw new NotSupportedException();
        public Task<string> CreateEventAsync(string accessToken, string calendarId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => throw new NotSupportedException();
        public Task UpdateEventAsync(string accessToken, string calendarId, string googleEventId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => throw new NotSupportedException();
        public Task DeleteEventAsync(string accessToken, string calendarId, string googleEventId) => throw new NotSupportedException();
        public Task RevokeTokenAsync(string token)
        {
            RevokedToken = token;
            return Task.CompletedTask;
        }
    }
}
