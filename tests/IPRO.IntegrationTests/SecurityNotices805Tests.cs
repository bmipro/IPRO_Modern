using System;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 805 (the owner, 2026-12-26, "Start the emails"): the "new sign-in" and "password changed" emails to advisers,
// team members and clients (SecurityNotices).
public class SecurityNotices805Tests
{
    private static readonly DateTime When = new(2026, 12, 26, 21, 36, 0, DateTimeKind.Utc);   // 4:36 PM Eastern

    [Theory]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36", "Chrome on a Windows computer")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131.0.0.0", "Edge on a Windows computer")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1", "Safari on an iPhone")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10.15; rv:133.0) Gecko/20100101 Firefox/133.0", "Firefox on a Mac")]
    [InlineData("Mozilla/5.0 (Linux; Android 14; Pixel 8) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36", "Chrome on an Android device")]
    [InlineData("curl/8.5.0", null)]
    [InlineData("<script>alert(1)</script>", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_device_is_named_in_fixed_words_only(string? userAgent, string? expected) =>
        Assert.Equal(expected, SecurityNotices.Device(userAgent));

    [Fact]
    public async Task An_adviser_a_team_member_and_a_client_each_get_both_letters_at_their_own_address()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "notice805", "notice805@example.com");
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, agentId, "member805@example.com");
        var clientId = await Lock583.SeedClientAsync(testDb, agentId, "client805@example.com", Lock583.Password);
        var email = new RecordingEmail();
        await using var db = testDb.CreateContext();

        foreach (var (account, to) in new[]
                 {
                     (new SignInAccount(SignInAccountKind.Adviser, agentId), "notice805@example.com"),
                     (new SignInAccount(SignInAccountKind.TeamMember, memberId), "member805@example.com"),
                     (new SignInAccount(SignInAccountKind.Client, clientId), "client805@example.com")
                 })
        {
            foreach (var notice in new[] { SecurityNotice.NewSignIn, SecurityNotice.PasswordChanged })
            {
                var result = await SecurityNotices.SendAsync(db, email, Lock583.Config, new RecordingLogger(), account, notice, When, "Chrome on a Windows computer");
                Assert.True(result!.Success);
                var sent = email.Sent.Last();
                Assert.Equal(to, sent.To);
                Assert.Contains("December 26, 2026 at 4:36 PM Eastern time, from Chrome on a Windows computer", sent.Html);
                Assert.Contains("If it was you, there is nothing to do.", sent.Html);
                Assert.Contains("If it wasn't you,", sent.Html);
                if (notice == SecurityNotice.NewSignIn) Assert.Contains("ew sign-in", sent.Subject);
                else Assert.Contains("password was changed", sent.Subject);
            }
        }
        Assert.Equal(6, email.Sent.Count);

        // iPro's own letter to the adviser carries the reset button; a team member is sent to the owner, a client to a reply.
        var all = email.Sent.ToArray();
        Assert.Contains("/Account/ForgotPassword", all[0].Html);
        Assert.Contains("My Team page", all[2].Html);
        Assert.DoesNotContain("ForgotPassword", all[2].Html);
        Assert.Contains("reply to this email", all[4].Html);
        Assert.Contains("client portal", all[4].Subject);

        // No such account, or a kind with no mailbox: nothing is sent.
        Assert.Null(await SecurityNotices.SendAsync(db, email, Lock583.Config, new RecordingLogger(), new SignInAccount(SignInAccountKind.Adviser, 987654), SecurityNotice.NewSignIn, When, null));
        Assert.Equal(6, email.Sent.Count);
    }

    [Fact]
    public async Task A_letter_without_a_known_device_says_when_only_and_the_hourly_limit_holds()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "cap805", "cap805@example.com");
        var account = new SignInAccount(SignInAccountKind.Adviser, agentId);
        var email = new RecordingEmail();
        await using var db = testDb.CreateContext();

        Assert.True((await SecurityNotices.SendAsync(db, email, Lock583.Config, new RecordingLogger(), account, SecurityNotice.PasswordChanged, When, null))!.Success);
        Assert.Contains("was changed on December 26, 2026 at 4:36 PM Eastern time.", email.Sent.Last().Html);

        // The slots are used up: logged, not sent.
        Assert.Null(await SecurityNotices.SendAsync(db, email, Lock583.Config, new RecordingLogger(), account, SecurityNotice.PasswordChanged, When, null, () => false));
        Assert.Single(email.Sent);
    }

    [Fact]
    public void One_new_sign_in_notice_per_account_an_hour_and_thirty_emails_an_hour_in_all()
    {
        var now = When;
        var queue = new SecurityNoticeQueue(null!, () => now);
        var one = new SignInAccount(SignInAccountKind.Adviser, 1);
        var other = new SignInAccount(SignInAccountKind.Client, 1);

        Assert.True(queue.TryTakeNewSignInTurn(one));
        Assert.False(queue.TryTakeNewSignInTurn(one));
        Assert.True(queue.TryTakeNewSignInTurn(other));        // another account has its own turn
        now = When.AddMinutes(59);
        Assert.False(queue.TryTakeNewSignInTurn(one));
        now = When.AddMinutes(61);
        Assert.True(queue.TryTakeNewSignInTurn(one));

        for (var i = 0; i < SecurityNoticeQueue.MaxPerHour; i++) Assert.True(queue.TryTakeHourlySlot());
        Assert.False(queue.TryTakeHourlySlot());
        now = now.AddMinutes(61);
        Assert.True(queue.TryTakeHourlySlot());
    }

    [Fact]
    public void A_browser_is_new_until_it_carries_a_good_mark_for_the_account_under_this_password()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        services.AddSingleton(sp => new SecurityNoticeQueue(sp.GetRequiredService<IServiceScopeFactory>()));
        using var provider = services.BuildServiceProvider();
        var account = new SignInAccount(SignInAccountKind.Adviser, 42);

        var first = new DefaultHttpContext { RequestServices = provider };
        Assert.True(SecurityNotices.IsNewBrowser(first, account, "hash-1"));
        KnownBrowsers.Remember(first, account, "hash-1");

        // The same browser comes back with the cookie it was given.
        var setCookie = first.Response.Headers.SetCookie.ToString();
        var pair = setCookie.Split(';')[0];
        var second = new DefaultHttpContext { RequestServices = provider };
        second.Request.Headers.Cookie = pair;
        Assert.False(SecurityNotices.IsNewBrowser(second, account, "hash-1"));
        // Under a changed password the old mark is no mark; for another account it never was one.
        Assert.True(SecurityNotices.IsNewBrowser(second, account, "hash-2"));
        Assert.True(SecurityNotices.IsNewBrowser(second, new SignInAccount(SignInAccountKind.Adviser, 43), "hash-1"));

        // A request with no services (a controller under test) is never reported.
        Assert.False(SecurityNotices.IsNewBrowser(new DefaultHttpContext(), account, "hash-1"));
        Assert.False(SecurityNotices.IsNewBrowser(null, account, "hash-1"));
    }

    [Fact]
    public void Every_sign_in_and_every_password_change_tells_the_account_s_holder()
    {
        var account = Lock583.Read(@"src\IPRO.Web\Controllers\AccountController.cs");
        // The adviser's and the team member's password sign-in: a new browser, and not the very first sign-in.
        Assert.Contains("var newBrowser805 = user.LastLoginAt != null && SecurityNotices.IsNewBrowser(HttpContext, new SignInAccount(SignInAccountKind.Adviser, user.Id), user.PasswordHash);", account);
        Assert.Contains("if (newBrowser805) SecurityNotices.NewSignIn(HttpContext, new SignInAccount(SignInAccountKind.Adviser, user.Id));", account);
        Assert.Contains("var newBrowser805 = signedInBefore805 && SecurityNotices.IsNewBrowser(HttpContext, new SignInAccount(SignInAccountKind.TeamMember, member.Id), member.PasswordHash);", account);
        Assert.Contains("if (newBrowser805) SecurityNotices.NewSignIn(HttpContext, new SignInAccount(SignInAccountKind.TeamMember, member.Id));", account);
        // The check comes BEFORE the browser is marked, each time.
        foreach (var kind in new[] { "Adviser, user.Id), user.PasswordHash", "TeamMember, member.Id), member.PasswordHash" })
        {
            var check = account.IndexOf("SecurityNotices.IsNewBrowser(HttpContext, new SignInAccount(SignInAccountKind." + kind, StringComparison.Ordinal);
            var mark = account.IndexOf("KnownBrowsers.Remember(HttpContext, new SignInAccount(SignInAccountKind." + kind, check, StringComparison.Ordinal);
            Assert.True(check > 0 && mark > check && mark - check < 400);
        }
        // Four password changes: the reset link, Change Password, the team member's own, the team member's sign-in link.
        Assert.Equal(2, account.Split("SecurityNotices.PasswordChanged(HttpContext, new SignInAccount(SignInAccountKind.Adviser,").Length - 1);
        Assert.Contains("SecurityNotices.PasswordChanged(HttpContext, new SignInAccount(SignInAccountKind.TeamMember, member.Id));", account);
        Assert.Contains("SecurityNotices.PasswordChanged(HttpContext, account);", account);

        var twoStep = Lock583.Read(@"src\IPRO.Web\Controllers\TwoStepController.cs");
        Assert.Contains("&& SecurityNotices.IsNewBrowser(HttpContext, signIn.Person.SignIn, signIn.Person.PasswordHash);", twoStep);
        Assert.Contains("if (newBrowser805) SecurityNotices.NewSignIn(HttpContext, signIn.Person.SignIn);", twoStep);
        Assert.True(twoStep.IndexOf("SecurityNotices.IsNewBrowser(", StringComparison.Ordinal) < twoStep.IndexOf("KnownBrowsers.Remember(HttpContext, signIn.Person.SignIn", StringComparison.Ordinal));

        var client = Lock583.Read(@"src\IPRO.Web\Controllers\ClientPortalAccountController.cs");
        Assert.Contains("await SignInClientAsync(matches[0], afterPassword: true);", client);
        Assert.Contains("await SignInClientAsync(client, afterPassword: true);", client);
        Assert.Contains("var newBrowser805 = afterPassword && IPRO.Web.Infrastructure.SecurityNotices.IsNewBrowser(HttpContext, account805, client.PortalPasswordHash);", client);
        Assert.Contains("if (newBrowser805) IPRO.Web.Infrastructure.SecurityNotices.NewSignIn(HttpContext, account805);", client);
        // A reset replaced a password; a first invitation replaced nothing.
        Assert.Contains("if (wasReset) IPRO.Web.Infrastructure.SecurityNotices.PasswordChanged(HttpContext, new SignInAccount(SignInAccountKind.Client, client.Id));", client);

        var profile = Lock583.Read(@"src\IPRO.Web\Controllers\ClientPortalProfileController.cs");
        Assert.Contains("IPRO.Web.Infrastructure.SecurityNotices.PasswordChanged(HttpContext, account805);", profile);
        Assert.Contains("IPRO.Web.Infrastructure.KnownBrowsers.Remember(HttpContext, account805, client.PortalPasswordHash);", profile);

        Assert.Contains("builder.Services.AddSingleton(sp => new IPRO.Web.Infrastructure.SecurityNoticeQueue(sp.GetRequiredService<IServiceScopeFactory>()));",
            Lock583.Read(@"src\IPRO.Web\Program.cs"));
    }

    [Fact]
    public void A_letter_never_copies_what_the_browser_or_a_person_typed_as_markup()
    {
        var agent = new AgentUser { Id = 1, FirstName = "<b>Ann</b>", LastName = "Lee", Email = "ann@example.com", CompanyName = "A & B <Tax>" };
        var client = new Client { Id = 2, FirstName = "<i>Bo</i>", LastName = "Li", Email = "bo@example.com", AgentUserId = 1 };
        var member = new TeamMember { Id = 3, FullName = "<u>Cy</u>", Email = "cy@example.com", AgentUserId = 1 };
        foreach (var notice in new[] { SecurityNotice.NewSignIn, SecurityNotice.PasswordChanged })
        {
            var html = SecurityNotices.ForAdviser(agent, "https://app.example.test", notice, When, "<script>x</script>").Html
                + SecurityNotices.ForTeamMember(member, agent, notice, When, "<script>x</script>").Html
                + SecurityNotices.ForClient(client, agent, notice, When, "<script>x</script>").Html;
            Assert.DoesNotContain("<script>", html);
            Assert.DoesNotContain("<b>Ann</b>", html);
            Assert.DoesNotContain("<i>Bo</i>", html);
            Assert.DoesNotContain("<u>Cy</u>", html);
            Assert.DoesNotContain("<Tax>", html);
        }
    }
}
