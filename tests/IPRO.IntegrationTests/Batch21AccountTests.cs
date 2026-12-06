using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 21 group B: portal sign-up, profile, team members and two-step sign-in.
//   W01-09  two My Team > Add posts sent together both took the last seat
//   W01-10  sign-up and the Profile's new login email could take a team member's address
//   W01-11  My Team > Add told which addresses have an iPro login, without limit
//   W01-20  a team member could change the province and country iPro's sales tax is worked out from
//   W12-07  a two-step code try taken before a failure was never released (locked "for 15 minutes" for good)
//   W12-08  an emailed sign-in code that failed to send still used up the hour's five
//   W12-10  a team member's sign-in link outlived a deactivation and a new password after a two-step hold
public class Batch21AccountTests
{
    // ---------------------------------------------------------------- W01-09

    [Fact]
    public async Task Two_adds_at_once_cannot_both_take_the_last_seat()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "w0109", seats: 1);

        // Another request for the same account is between its seat count and its save: it holds the owner's row.
        await using var other = testDb.CreateContext();
        await using var otherTransaction = await other.Database.BeginTransactionAsync();
        await other.Database.ExecuteSqlInterpolatedAsync($"SELECT `Id` FROM `AgentUsers` WHERE `Id` = {ownerId} FOR UPDATE");

        await using var db = testDb.CreateContext();
        var team = TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices());
        var adding = team.Add("Second Helper", "w0109-second@example.com");
        await Task.WhenAny(adding, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.False(adding.IsCompleted, "Add counted the seats without waiting for the other request");

        // The other request saves its member and finishes: the waiting Add now counts it.
        other.TeamMembers.Add(NewMember(ownerId, "First Helper", "w0109-first@example.com"));
        await other.SaveChangesAsync();
        await otherTransaction.CommitAsync();

        Assert.IsType<RedirectToActionResult>(await adding);
        Assert.Equal("Your package includes 1 team member seat and all are in use. Deactivate a member or upgrade your package.", team.TempData["Error"]);
        await using var check = testDb.CreateContext();
        Assert.Equal(new[] { "w0109-first@example.com" }, await check.TeamMembers.AsNoTracking().Where(t => t.AgentUserId == ownerId).Select(t => t.Email).ToListAsync());
    }

    [Fact]
    public async Task Add_with_a_free_seat_still_adds_and_toggle_still_deactivates_and_reactivates()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "w0109b", seats: 1);

        await using var db = testDb.CreateContext();
        var team = TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices());
        Assert.IsType<RedirectToActionResult>(await team.Add("Only Helper", "w0109b-only@example.com"));
        Assert.Null(team.TempData["Error"]);
        db.ChangeTracker.Clear();
        var memberId = (await db.TeamMembers.AsNoTracking().SingleAsync(t => t.AgentUserId == ownerId)).Id;

        Assert.IsType<RedirectToActionResult>(await TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices()).Toggle(memberId));
        db.ChangeTracker.Clear();
        Assert.False((await db.TeamMembers.AsNoTracking().SingleAsync(t => t.Id == memberId)).IsActive);
        Assert.IsType<RedirectToActionResult>(await TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices()).Toggle(memberId));
        db.ChangeTracker.Clear();
        Assert.True((await db.TeamMembers.AsNoTracking().SingleAsync(t => t.Id == memberId)).IsActive);
    }

    // ---------------------------------------------------------------- W01-10

    [Fact]
    public async Task Sign_up_refuses_a_team_members_login_email()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await Lock583.SeedAgentAsync(testDb, "w0110a", "w0110a@example.com");
        await Lock583.SeedTeamMemberAsync(testDb, ownerId, "w0110a-helper@example.com");
        int packageId, inviteId;
        await using (var db = testDb.CreateContext())
        {
            var package = new BillingRule { PackageName = "Trial B21", MonthlyPrice = 0m, AnnualPrice = 0m, IsActive = true, IsTrialPackage = true, TrialDurationDays = 14 };
            db.Add(package);
            await db.SaveChangesAsync();
            var invite = new TrialInviteCode { Code = "W0110B21", BillingRuleId = package.Id, IsActive = true };
            db.Add(invite);
            await db.SaveChangesAsync();
            packageId = package.Id;
            inviteId = invite.Id;
        }

        await using (var db = testDb.CreateContext())
        {
            var controller = SignUpController(db);
            controller.HttpContext.Session.SetString("RegistrationVerifyCode", "246810");
            var result = await controller.Register(new AgentRegistrationViewModel
            {
                FirstName = "Sam", LastName = "Okafor", Email = " W0110a-Helper@Example.com ", CompanyName = "Okafor Advisory", City = "Toronto",
                Province = "Ontario", PostalCode = "M5V 2T6", Country = "Canada", Phone = "416-555-0100", BusinessType = "Accountant",
                PackageId = packageId, TrialCode = "W0110B21", Password = "a-long-password", ConfirmPassword = "a-long-password"
            }, "246810", acceptTerms: true);

            Assert.IsType<ViewResult>(result);
            Assert.Contains(AccountController.SignUpEmailRefused, Errors(controller));   // decision 40 (batch 23): the vaguer sentence
        }

        await using var check = testDb.CreateContext();
        Assert.False(await check.AgentUsers.AnyAsync(a => a.Email == "w0110a-helper@example.com"));
        Assert.Equal(0, (await check.TrialInviteCodes.AsNoTracking().SingleAsync(c => c.Id == inviteId)).RedemptionCount);
    }

    [Fact]
    public async Task A_new_profile_login_email_cannot_be_a_team_members()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0110b", "w0110b@example.com");
        var otherOwnerId = await Lock583.SeedAgentAsync(testDb, "w0110c", "w0110c@example.com");
        await Lock583.SeedTeamMemberAsync(testDb, otherOwnerId, "w0110c-helper@example.com");
        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("w0110b");

        AccountController? page = null;
        var result = await adviser.AccountAsync(c => { page = c; return c.Profile(TwoStep593.ProfileForm("w0110c-helper@example.com", Lock583.Password, null)); });

        Assert.IsType<ViewResult>(result);
        Assert.Contains("Another account already uses that email address.", Errors(page!));
        Assert.Equal("w0110b@example.com", await TwoStep593.AgentEmailAsync(testDb, agentId));
    }

    [Fact]
    public async Task A_login_email_is_taken_by_an_adviser_or_a_team_member_but_an_adviser_keeps_their_own()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0110d", "w0110d@example.com");
        await Lock583.SeedTeamMemberAsync(testDb, agentId, "w0110d-helper@example.com");

        await using var db = testDb.CreateContext();
        Assert.True(await LoginEmails.TakenAsync(db, "w0110d@example.com"));
        Assert.True(await LoginEmails.TakenAsync(db, " W0110D-Helper@Example.com "));
        Assert.True(await LoginEmails.TakenAsync(db, "w0110d-helper@example.com", agentId));   // a team member's, even of the same account
        Assert.False(await LoginEmails.TakenAsync(db, "w0110d@example.com", agentId));          // the adviser's own address
        Assert.False(await LoginEmails.TakenAsync(db, "nobody-w0110d@example.com"));
        Assert.False(await LoginEmails.TakenAsync(db, "  "));
    }

    [Fact]
    public async Task My_team_add_still_refuses_an_advisers_and_a_team_members_email()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "w0110e", seats: 5);
        var otherId = await Lock583.SeedAgentAsync(testDb, "w0110f", "w0110f@example.com");
        await Lock583.SeedTeamMemberAsync(testDb, otherId, "w0110f-helper@example.com");

        await using var db = testDb.CreateContext();
        foreach (var taken in new[] { "w0110f@example.com", "w0110f-helper@example.com" })
        {
            var team = TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices());
            Assert.IsType<RedirectToActionResult>(await team.Add("Some Helper", taken));
            Assert.Equal("That email address is already used by another login.", team.TempData["Error"]);
        }
        db.ChangeTracker.Clear();
        Assert.False(await db.TeamMembers.AnyAsync(t => t.AgentUserId == ownerId));
    }

    // ---------------------------------------------------------------- W01-11

    [Fact]
    public async Task My_team_add_answers_at_most_ten_address_questions_an_hour()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "w0111", seats: 5);
        await Lock583.SeedAgentAsync(testDb, "w0111x", "w0111x@example.com");

        await using var db = testDb.CreateContext();
        for (var i = 1; i <= 10; i++)
        {
            var team = TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices());
            Assert.IsType<RedirectToActionResult>(await team.Add("Some Helper", "w0111x@example.com"));
            Assert.Equal("That email address is already used by another login.", team.TempData["Error"]);
        }

        // The eleventh question in the hour gets no answer about the address, and a free address is not added either.
        foreach (var asked in new[] { "w0111x@example.com", "w0111-free@example.com" })
        {
            var team = TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices());
            Assert.IsType<RedirectToActionResult>(await team.Add("Some Helper", asked));
            Assert.Equal(TeamController.AddTries.Refusal, team.TempData["Error"]);
        }
        db.ChangeTracker.Clear();
        Assert.False(await db.TeamMembers.AnyAsync(t => t.AgentUserId == ownerId));
    }

    [Fact]
    public void The_add_allowance_is_per_account_and_comes_back_after_an_hour()
    {
        var first = Random.Shared.Next(1_000_000, 1_000_000_000);
        var second = first + 1;
        var t0 = DateTime.UtcNow;
        for (var i = 0; i < TeamController.AddTries.PerWindow; i++) Assert.True(TeamController.AddTries.Allow(first, t0.AddMinutes(i)));
        Assert.False(TeamController.AddTries.Allow(first, t0.AddMinutes(30)));
        Assert.True(TeamController.AddTries.Allow(second, t0.AddMinutes(30)));                   // another account is not held back
        Assert.True(TeamController.AddTries.Allow(first, t0.AddMinutes(61)));                    // the first try is over an hour old
    }

    // ---------------------------------------------------------------- W01-20

    [Fact]
    public async Task A_team_members_profile_save_keeps_the_province_and_country()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0120", "w0120@example.com");
        await SetTaxAddressAsync(testDb, agentId, "Ontario", "Canada");
        await Lock583.SeedTeamMemberAsync(testDb, agentId, "w0120-helper@example.com");
        var member = new TwoStepBrowser(testDb);
        await member.SignInWithPasswordAsync("w0120-helper@example.com");

        var form = TwoStep593.ProfileForm("w0120@example.com", null, null);
        form.Province = "Alberta";
        form.Country = "Canada";
        form.City = "Ottawa";
        Assert.IsType<RedirectToActionResult>(await member.AccountAsync(c => c.Profile(form)));

        await using var check = testDb.CreateContext();
        var saved = await check.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId);
        Assert.Equal("Ontario", saved.Province);
        Assert.Equal("Canada", saved.Country);
        Assert.Equal("Ottawa", saved.City);   // the rest of the form is still saved
    }

    [Fact]
    public async Task The_owners_profile_save_still_changes_the_province()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w0120b", "w0120b@example.com");
        await SetTaxAddressAsync(testDb, agentId, "Ontario", "Canada");
        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("w0120b");

        var form = TwoStep593.ProfileForm("w0120b@example.com", null, null);
        form.Province = "Alberta";
        Assert.IsType<RedirectToActionResult>(await adviser.AccountAsync(c => c.Profile(form)));

        await using var check = testDb.CreateContext();
        Assert.Equal("Alberta", (await check.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == agentId)).Province);
    }

    [Fact]
    public void The_profile_shows_a_team_member_the_province_and_country_read_only()
    {
        var view = Lock583.Read(@"src\IPRO.Web\Views\Account\Profile.cshtml");
        Assert.Contains("<input id=\"Province\" type=\"text\" class=\"form-control\" value=\"@Model.Province\" readonly />", view);
        Assert.Contains("<input id=\"Country\" type=\"text\" class=\"form-control\" value=\"@Model.Country\" readonly />", view);
        Assert.Contains("Only the account owner can change the province and country", view);
        // The owner keeps the province list (BillingWave3Tests F3).
        Assert.Contains("<select asp-for=\"Province\"", view);
        Assert.DoesNotContain("<input asp-for=\"Province\"", view);
    }

    // ---------------------------------------------------------------- W12-07

    [Fact]
    public async Task A_code_check_that_fails_gives_its_try_back_so_the_second_step_is_never_locked_for_good()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w1207", "w1207@example.com");
        await TwoStep593.TurnOnEmailAsync(testDb, agentId);
        var account = TwoStepAccount.Adviser(agentId);
        await using (var db = testDb.CreateContext())
            await db.Database.ExecuteSqlRawAsync("UPDATE `TwoStepSignIns` SET `FailedCodeCount` = 4 WHERE `AgentUserId` = {0} AND `TeamMemberId` = 0", agentId);

        // The fifth try: the database fails while the wrong code is being counted.
        string connection;
        await using (var probe = testDb.CreateContext()) connection = probe.Database.GetConnectionString()!;
        var options = new DbContextOptionsBuilder<IPRODbContext>()
            .UseMySql(connection, new MySqlServerVersion(new Version(8, 0, 36)))
            .AddInterceptors(new FailingStatement("`WrongCodes` = `WrongCodes` + 1"))
            .Options;
        var log = new RecordingLogger();
        await using (var failing = new IPRODbContext(options))
        {
            var gate = new TwoStepGate(failing, TwoStep593.Protection, new RecordingTwoStepNotices(), new RecordingLockNotices(), log.For<TwoStepGate>());
            await Assert.ThrowsAnyAsync<Exception>(() => gate.CheckCodeAsync(new DefaultHttpContext(), account, "123456"));
        }

        var row = await TwoStep593.RowAsync(testDb, account);
        Assert.Equal(4, row!.FailedCodeCount);
        Assert.Null(row.CodeLockedUntil);
        Assert.Contains(log.Lines, l => l.Text.Contains("683 (W12-07)"));

        // The next wrong code is the fifth: it locks, with an end time, as always.
        await using (var db = testDb.CreateContext())
        {
            var gate = new TwoStepGate(db, TwoStep593.Protection, new RecordingTwoStepNotices(), new RecordingLockNotices(), new RecordingLogger().For<TwoStepGate>());
            Assert.Equal(TwoStepGate.CodeResult.Locked, await gate.CheckCodeAsync(new DefaultHttpContext(), account, "123456"));
        }
        var locked = await TwoStep593.RowAsync(testDb, account);
        Assert.NotNull(locked!.CodeLockedUntil);
    }

    // ---------------------------------------------------------------- W12-08

    [Fact]
    public async Task Emailed_codes_that_did_not_go_do_not_use_up_the_hour()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "w1208", "w1208@example.com");
        await TwoStep593.TurnOnEmailAsync(testDb, agentId);
        var account = TwoStepAccount.Adviser(agentId);
        var stamp = (await TwoStep593.RowAsync(testDb, account))!.Stamp;
        var t0 = DateTime.UtcNow;

        // The email provider is down for ten minutes: five tries, two minutes apart.
        for (var i = 0; i < TwoStepStore.EmailCodesPerHour; i++)
        {
            var at = t0.AddMinutes(2 * i);
            await using var db = testDb.CreateContext();
            var gate = new TwoStepGate(db, TwoStep593.Protection, new DownNotices(), new RecordingLockNotices(), new RecordingLogger().For<TwoStepGate>(), () => at);
            Assert.Equal(TwoStepGate.EmailCodeResult.NotSent, await gate.SendEmailCodeAsync(account, stamp));
        }
        Assert.Equal(0, (await TwoStep593.RowAsync(testDb, account))!.EmailCodesSent);

        // The one-a-minute spacing still holds after a failed send ("Try again in a minute").
        await using (var db = testDb.CreateContext())
        {
            var soon = t0.AddMinutes(8.5);
            var gate = new TwoStepGate(db, TwoStep593.Protection, new RecordingTwoStepNotices(), new RecordingLockNotices(), new RecordingLogger().For<TwoStepGate>(), () => soon);
            Assert.Equal(TwoStepGate.EmailCodeResult.TooSoon, await gate.SendEmailCodeAsync(account, stamp));
        }

        // The provider is back: the person gets a code within the same hour.
        var notices = new RecordingTwoStepNotices();
        await using (var db = testDb.CreateContext())
        {
            var back = t0.AddMinutes(11);
            var gate = new TwoStepGate(db, TwoStep593.Protection, notices, new RecordingLockNotices(), new RecordingLogger().For<TwoStepGate>(), () => back);
            Assert.Equal(TwoStepGate.EmailCodeResult.Sent, await gate.SendEmailCodeAsync(account, stamp));
        }
        Assert.Single(notices.Codes);
        Assert.Equal(1, (await TwoStep593.RowAsync(testDb, account))!.EmailCodesSent);
    }

    // ---------------------------------------------------------------- W12-10

    [Fact]
    public async Task Deactivating_a_team_member_ends_their_sign_in_link_for_good()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "w1210a", seats: 1);
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, ownerId, "w1210a-helper@example.com");
        var token = await IssueLinkAsync(testDb, memberId);
        Assert.True(await LinkOpensAsync(testDb, token));

        await using (var db = testDb.CreateContext())
            Assert.IsType<RedirectToActionResult>(await TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices()).Toggle(memberId));   // deactivate
        await using (var db = testDb.CreateContext())
            Assert.IsType<RedirectToActionResult>(await TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices()).Toggle(memberId));   // reactivate within the hour

        await using var check = testDb.CreateContext();
        var row = await check.TeamMembers.AsNoTracking().SingleAsync(t => t.Id == memberId);
        Assert.True(row.IsActive);
        Assert.Null(row.SignInLinkHash);
        Assert.False(await LinkOpensAsync(testDb, token));
    }

    [Fact]
    public async Task A_new_temporary_password_after_a_two_step_hold_ends_the_sign_in_link()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var ownerId = await SeedOwnerAsync(testDb, "w1210b", seats: 1);
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, ownerId, "w1210b-helper@example.com");
        var account = TwoStepAccount.Member(ownerId, memberId);
        await using (var db = testDb.CreateContext())
        {
            await TwoStepStore.EnableAsync(db, account, TwoStepMethods.Email, null, 0, DateTime.UtcNow);
            await db.Database.ExecuteSqlRawAsync("UPDATE `TwoStepSignIns` SET `WrongCodes` = {0} WHERE `AgentUserId` = {1} AND `TeamMemberId` = {2}",
                TwoStepStore.WrongCodesBeforeHold, ownerId, memberId);
        }
        var token = await IssueLinkAsync(testDb, memberId);
        Assert.True(await LinkOpensAsync(testDb, token));

        await using (var db = testDb.CreateContext())
        {
            var team = TwoStep593.Team(db, ownerId, new RecordingTwoStepNotices());
            Assert.IsType<RedirectToActionResult>(await team.ResetTwoStep(memberId));
            Assert.NotNull(team.TempData["TeamTempPassword"]);   // the held branch: a new temporary password
        }

        Assert.False(await LinkOpensAsync(testDb, token));
    }

    // ---------------------------------------------------------------- helpers

    // An adviser on a package with `seats` team member seats. The id is drawn at random from far above the ids other
    // tests' databases give out, so My Team > Add's allowance per account (kept in memory, per id) is this test's alone.
    private static async Task<int> SeedOwnerAsync(TestDatabase testDb, string tag, int seats)
    {
        await using var db = testDb.CreateContext();
        var rule = new BillingRule { PackageName = ("B21-" + Guid.NewGuid().ToString("N"))[..20], MonthlyPrice = 90m };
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

    private static TeamMember NewMember(int ownerId, string name, string email)
    {
        var member = new TeamMember { AgentUserId = ownerId, FullName = name, Email = email, IsActive = true, MustChangePassword = true, CreatedAt = DateTime.UtcNow };
        member.PasswordHash = new PasswordHasher<TeamMember>().HashPassword(member, "a-temporary-one");
        return member;
    }

    private static async Task SetTaxAddressAsync(TestDatabase testDb, int agentId, string province, string country)
    {
        await using var db = testDb.CreateContext();
        await db.AgentUsers.Where(a => a.Id == agentId).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.Province, province)
            .SetProperty(a => a.Country, country)
            .SetProperty(a => a.City, "Toronto"));
    }

    private static async Task<string> IssueLinkAsync(TestDatabase testDb, int memberId)
    {
        await using var db = testDb.CreateContext();
        var member = await db.TeamMembers.SingleAsync(t => t.Id == memberId);
        var token = TeamSignInLinks.Issue(member, DateTime.UtcNow);
        await db.SaveChangesAsync();
        return token;
    }

    private static async Task<bool> LinkOpensAsync(TestDatabase testDb, string token)
    {
        await using var db = testDb.CreateContext();
        return await TeamSignInLinks.FindAsync(db, token, DateTime.UtcNow) != null;
    }

    private static List<string> Errors(Controller controller) =>
        controller.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToList();

    // As SignUpNames620Tests: the real Register action, by a trial invitation (no PayPal).
    private static AccountController SignUpController(IPRODbContext db)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["App:BaseUrl"] = "https://app.example.test", ["App:TemporarySiteRootDomain"] = "free.example.test" })
            .Build();
        var notices = new RecordingLockNotices();
        var log = new RecordingLogger();
        var uow = new IPRO.DataAccess.Repositories.UnitOfWork(db);
        return Lock583.Prepare(new AccountController(
            new IPRO.Business.Services.AgentService(uow, new PasswordHasher<AgentUser>()), new TestEmailRecorder(), uow, null!, db,
            null!, null!, log.For<AccountController>(), configuration, null!, new PasswordHasher<TeamMember>(), notices,
            new TwoStepGate(db, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(), new RecordingTwoStepNotices(), notices,
                log.For<TwoStepGate>())));
    }

    // The email provider down: no code goes.
    private sealed class DownNotices : ITwoStepNotices
    {
        public Task<bool> SendCodeAsync(TwoStepAccount account, string code, bool forSetup) => Task.FromResult(false);
        public void Queue(TwoStepAccount account, TwoStepNotice notice, string? detail = null) { }
    }

    // The database failing on one statement (the connection lost at that moment).
    private sealed class FailingStatement : DbCommandInterceptor
    {
        private readonly string _marker;

        public FailingStatement(string marker) => _marker = marker;

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(_marker, StringComparison.Ordinal))
                throw new InvalidOperationException("The database connection was lost (test).");
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
