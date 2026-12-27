using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26, batch 24 group A: the adviser sign-in and the web app's start-up shell.
//   Decision 46 (W01-23)  a sign-in ends 24 hours after it began (7 days with Remember me), however active
//   W10-07                an email's tracking link is never taken for a scanner's address
//   W10-08                the portal's gate lets the error page through
//   W10-12                the session and antiforgery cookies carry the Secure mark
//   W10-13                a mistyped Key Vault setting stops the start; a skipped key-ring block says so
//   W10-16                every controller says who may open it, and every POST says how it is protected
//   W10-22                the URL-space rule holds no branch that cannot run
//   W12-12                the platform address goes through WebAppUrlHelper (the placeholder is not an address)
//   KEY-8                 the key-ring lock step says when it gives up, and a timed-out call is tried again
//   W11-11                a key-ring move that fails part-way leaves nothing behind and is tried again
public class Batch24AccountTests
{
    // ---------------------------------------------------------------- decision 46

    [Fact]
    public void A_sign_in_is_over_24_hours_after_it_began_and_7_days_after_with_Remember_me()
    {
        var began = new DateTimeOffset(2026, 12, 7, 14, 0, 0, TimeSpan.Zero);
        Assert.Equal(TimeSpan.FromHours(24), PortalSignIn.SessionLimit);
        Assert.Equal(TimeSpan.FromDays(7), PortalSignIn.RememberedLimit);

        Assert.False(PortalSignIn.Ended(began, remembered: false, began.AddHours(23).AddMinutes(59)));
        Assert.True(PortalSignIn.Ended(began, remembered: false, began.AddHours(24)));
        Assert.True(PortalSignIn.Ended(began, remembered: false, began.AddDays(3)));

        Assert.False(PortalSignIn.Ended(began, remembered: true, began.AddHours(24)));
        Assert.False(PortalSignIn.Ended(began, remembered: true, began.AddDays(7).AddMinutes(-1)));
        Assert.True(PortalSignIn.Ended(began, remembered: true, began.AddDays(7)));
    }

    [Fact]
    public async Task Signing_in_stamps_the_time_and_whether_Remember_me_was_ticked_for_an_adviser_and_a_team_member()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "b24stamp", "b24stamp@example.com");
        await Lock583.SeedTeamMemberAsync(testDb, agentId, "b24stamp-helper@example.com");
        var before = DateTimeOffset.UtcNow.AddSeconds(-2);

        var adviser = new TwoStepBrowser(testDb);
        await adviser.SignInWithPasswordAsync("b24stamp");
        Assert.InRange(PortalSignIn.SignedInAt(adviser.SignedIn)!.Value, before, DateTimeOffset.UtcNow.AddSeconds(2));
        Assert.False(PortalSignIn.Remembered(adviser.SignedIn));

        var remembered = new TwoStepBrowser(testDb);
        Assert.IsType<RedirectResult>(await remembered.AccountAsync(c => c.Login("b24stamp", Lock583.Password, rememberMe: true)));
        Assert.InRange(PortalSignIn.SignedInAt(remembered.SignedIn)!.Value, before, DateTimeOffset.UtcNow.AddSeconds(2));
        Assert.True(PortalSignIn.Remembered(remembered.SignedIn));

        var member = new TwoStepBrowser(testDb);
        await member.SignInWithPasswordAsync("b24stamp-helper@example.com");
        Assert.NotNull(member.SignedIn!.FindFirstValue("TeamMemberId"));
        Assert.InRange(PortalSignIn.SignedInAt(member.SignedIn)!.Value, before, DateTimeOffset.UtcNow.AddSeconds(2));
        Assert.False(PortalSignIn.Remembered(member.SignedIn));
    }

    [Fact]
    public async Task A_cookie_made_again_for_an_open_session_keeps_its_sign_in_time_and_a_new_sign_in_begins_now()
    {
        var adviser = new AgentUser { Id = 41, UserName = "b24keep", Email = "b24keep@example.com", FirstName = "Pat", LastName = "Lee", PasswordHash = "hash-one" };
        var other = new AgentUser { Id = 42, UserName = "b24other", Email = "b24other@example.com", FirstName = "Sam", LastName = "Roy", PasswordHash = "hash-two" };
        var helper = new TeamMember { Id = 7, AgentUserId = 41, FullName = "Alex Helper", Email = "b24keep-helper@example.com", PasswordHash = "hash-three" };
        AuthenticationProperties Reissue() => new() { IsPersistent = false, ExpiresUtc = DateTimeOffset.UtcNow.AddHours(8) };   // as Profile and Change Password make it

        var first = await MakeCookieAsync(null, PortalSignIn.Session(true), adviser);
        Assert.True(PortalSignIn.Remembered(first));

        // The same session, as it would be 20 hours after signing in.
        var twentyHoursAgo = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddHours(-20).ToUnixTimeSeconds());
        var open = Restamp(first, twentyHoursAgo, remembered: true);

        // Saving the profile, picking a colour, a new password: the 24 hours (or the week) do not begin again.
        var again = await MakeCookieAsync(open, Reissue(), adviser);
        Assert.Equal(twentyHoursAgo, PortalSignIn.SignedInAt(again));
        Assert.True(PortalSignIn.Remembered(again));
        Assert.Single(again.FindAll(PortalSignIn.SignedInAtClaimType));

        // Signing in again in the same browser is a new sign-in.
        var fresh = await MakeCookieAsync(open, PortalSignIn.Session(false), adviser);
        Assert.True(PortalSignIn.SignedInAt(fresh) > twentyHoursAgo.AddHours(19));
        Assert.False(PortalSignIn.Remembered(fresh));

        // Somebody else's open session gives nothing to this one: a team member of the same adviser, another adviser.
        var asHelper = await MakeCookieAsync(open, Reissue(), adviser, helper);
        Assert.True(PortalSignIn.SignedInAt(asHelper) > twentyHoursAgo.AddHours(19));
        Assert.False(PortalSignIn.Remembered(asHelper));
        var asOther = await MakeCookieAsync(open, Reissue(), other);
        Assert.True(PortalSignIn.SignedInAt(asOther) > twentyHoursAgo.AddHours(19));

        // A team member's own open session is kept for the team member.
        var helperOpen = Restamp(asHelper, twentyHoursAgo, remembered: false);
        var helperAgain = await MakeCookieAsync(helperOpen, Reissue(), adviser, helper);
        Assert.Equal(twentyHoursAgo, PortalSignIn.SignedInAt(helperAgain));
    }

    [Fact]
    public void The_age_of_a_session_is_read_from_its_stamp_and_a_cookie_from_before_from_its_issued_time()
    {
        var now = new DateTimeOffset(2026, 12, 8, 9, 0, 0, TimeSpan.Zero);
        ClaimsPrincipal Stamped(DateTimeOffset at, bool remembered) => Restamp(new ClaimsPrincipal(new ClaimsIdentity("Cookies")), at, remembered);
        var unstamped = new ClaimsPrincipal(new ClaimsIdentity("Cookies"));

        Assert.Equal(AgentCookieRevalidator.AgeVerdict.Ok, AgentCookieRevalidator.EvaluateAge(Stamped(now.AddHours(-23), false), new AuthenticationProperties(), now).Verdict);
        Assert.Equal(AgentCookieRevalidator.AgeVerdict.Ended, AgentCookieRevalidator.EvaluateAge(Stamped(now.AddHours(-25), false), new AuthenticationProperties(), now).Verdict);
        Assert.Equal(AgentCookieRevalidator.AgeVerdict.Ok, AgentCookieRevalidator.EvaluateAge(Stamped(now.AddDays(-6), true), new AuthenticationProperties(), now).Verdict);
        Assert.Equal(AgentCookieRevalidator.AgeVerdict.Ended, AgentCookieRevalidator.EvaluateAge(Stamped(now.AddDays(-8), true), new AuthenticationProperties(), now).Verdict);
        // The stamp decides, not how lately the cookie was renewed.
        Assert.Equal(AgentCookieRevalidator.AgeVerdict.Ended,
            AgentCookieRevalidator.EvaluateAge(Stamped(now.AddHours(-25), false), new AuthenticationProperties { IssuedUtc = now.AddMinutes(-1) }, now).Verdict);

        // From before decision 46: no stamp. A renewed cookie goes on from its issued time and is stamped with it.
        var sliding = AgentCookieRevalidator.EvaluateAge(unstamped, new AuthenticationProperties { IssuedUtc = now.AddHours(-3), ExpiresUtc = now.AddHours(5) }, now);
        Assert.Equal(new AgentCookieRevalidator.SessionAge(AgentCookieRevalidator.AgeVerdict.StampNow, now.AddHours(-3), false), sliding);
        // A "Remember me" cookie (kept, never renewed): its issued time is the sign-in, and its limit the week.
        var kept = AgentCookieRevalidator.EvaluateAge(unstamped,
            new AuthenticationProperties { IsPersistent = true, AllowRefresh = false, IssuedUtc = now.AddDays(-2), ExpiresUtc = now.AddDays(5) }, now);
        Assert.Equal(new AgentCookieRevalidator.SessionAge(AgentCookieRevalidator.AgeVerdict.StampNow, now.AddDays(-2), true), kept);
        Assert.Equal(AgentCookieRevalidator.AgeVerdict.Ended, AgentCookieRevalidator.EvaluateAge(unstamped,
            new AuthenticationProperties { IsPersistent = true, AllowRefresh = false, IssuedUtc = now.AddDays(-8) }, now).Verdict);
        // Neither a stamp nor an issued time: over.
        Assert.Equal(AgentCookieRevalidator.AgeVerdict.Ended, AgentCookieRevalidator.EvaluateAge(unstamped, new AuthenticationProperties(), now).Verdict);
        Assert.Equal(AgentCookieRevalidator.AgeVerdict.Ended, AgentCookieRevalidator.EvaluateAge(unstamped, null, now).Verdict);
    }

    [Fact]
    public async Task A_session_older_than_its_limit_is_signed_out_at_its_next_request_however_lately_it_was_used()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await Lock583.SeedAgentAsync(testDb, "b24day", "b24day@example.com");
        var browser = new TwoStepBrowser(testDb);
        await browser.SignInWithPasswordAsync("b24day");
        var session = browser.SignedIn!;
        var now = DateTimeOffset.UtcNow;
        AuthenticationProperties UsedAMinuteAgo() => new() { IssuedUtc = now.AddMinutes(-1), ExpiresUtc = now.AddHours(8).AddMinutes(-1) };

        // Just signed in: it stands, and nothing is written again.
        var (stands, standsSignedOut) = await ValidateAsync(testDb, session, UsedAMinuteAgo());
        Assert.NotNull(stands.Principal);
        Assert.False(stands.ShouldRenew);
        Assert.False(standsSignedOut);

        // 23 hours in: still stands. 25 hours in, used a minute ago: over, and the cookie is taken away.
        var (late, _) = await ValidateAsync(testDb, Restamp(session, now.AddHours(-23), remembered: false), UsedAMinuteAgo());
        Assert.NotNull(late.Principal);
        var (over, overSignedOut) = await ValidateAsync(testDb, Restamp(session, now.AddHours(-25), remembered: false), UsedAMinuteAgo());
        Assert.Null(over.Principal);
        Assert.True(overSignedOut);

        // With Remember me: 25 hours in stands, 8 days in is over.
        var (week, _) = await ValidateAsync(testDb, Restamp(session, now.AddHours(-25), remembered: true), UsedAMinuteAgo());
        Assert.NotNull(week.Principal);
        var (weekOver, weekSignedOut) = await ValidateAsync(testDb, Restamp(session, now.AddDays(-8), remembered: true), UsedAMinuteAgo());
        Assert.Null(weekOver.Principal);
        Assert.True(weekSignedOut);
    }

    // Review fix (batch 24): "before any database read" asserted, not only read. The request has no IPRODbContext at all,
    // so a check that reached for the database would throw instead of ending the session.
    [Fact]
    public async Task A_session_older_than_its_limit_is_ended_before_the_database_is_asked_anything()
    {
        var now = DateTimeOffset.UtcNow;
        var signedIn = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, "1") }, CookieAuthenticationDefaults.AuthenticationScheme));
        var scheme = new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler));

        (CookieValidatePrincipalContext Context, SignInRecorder Recorder) NoDatabase(DateTimeOffset began)
        {
            var recorder = new SignInRecorder();
            var services = new ServiceCollection();
            services.AddSingleton<IAuthenticationService>(recorder);
            var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
            var ticket = new AuthenticationTicket(PortalSignIn.WithSessionStamp(signedIn, began, remembered: false),
                new AuthenticationProperties { IssuedUtc = now.AddMinutes(-1), ExpiresUtc = now.AddHours(8).AddMinutes(-1) }, scheme.Name);
            return (new CookieValidatePrincipalContext(http, scheme, new CookieAuthenticationOptions(), ticket), recorder);
        }

        var (over, overRecorder) = NoDatabase(now.AddHours(-25));
        await new AgentCookieRevalidator().ValidatePrincipal(over);
        Assert.Null(over.Principal);
        Assert.True(overRecorder.SignedOut);

        // The same request within its limit does go on to the database (so the first part proves something).
        var (within, _) = NoDatabase(now.AddHours(-23));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AgentCookieRevalidator().ValidatePrincipal(within));
    }

    [Fact]
    public async Task A_session_from_before_the_limit_goes_on_from_its_issued_time_and_is_stamped_with_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await Lock583.SeedAgentAsync(testDb, "b24old", "b24old@example.com");
        var browser = new TwoStepBrowser(testDb);
        await browser.SignInWithPasswordAsync("b24old");
        var legacy = Unstamped(browser.SignedIn!);
        var now = DateTimeOffset.UtcNow;
        var issued = DateTimeOffset.FromUnixTimeSeconds(now.AddHours(-3).ToUnixTimeSeconds());

        // A cookie that is renewed as it is used: stamped with its issued time, and written again with the stamp in it.
        var (sliding, slidingSignedOut) = await ValidateAsync(testDb, legacy, new AuthenticationProperties { IssuedUtc = issued, ExpiresUtc = issued.AddHours(8) });
        Assert.False(slidingSignedOut);
        Assert.Equal(issued, PortalSignIn.SignedInAt(sliding.Principal));
        Assert.False(PortalSignIn.Remembered(sliding.Principal));
        Assert.True(sliding.ShouldRenew);
        Assert.Equal(legacy.FindFirstValue(ClaimTypes.NameIdentifier), sliding.Principal!.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Equal(legacy.FindFirstValue(PortalSignIn.PasswordClaimType), sliding.Principal.FindFirstValue(PortalSignIn.PasswordClaimType));

        // A "Remember me" cookie: read with its issued time, never written again (it would get a new week).
        var (kept, _) = await ValidateAsync(testDb, legacy,
            new AuthenticationProperties { IsPersistent = true, AllowRefresh = false, IssuedUtc = issued.AddDays(-2), ExpiresUtc = issued.AddDays(5) });
        Assert.Equal(issued.AddDays(-2), PortalSignIn.SignedInAt(kept.Principal));
        Assert.True(PortalSignIn.Remembered(kept.Principal));
        Assert.False(kept.ShouldRenew);

        // No issued time at all: over.
        var (none, noneSignedOut) = await ValidateAsync(testDb, legacy, new AuthenticationProperties());
        Assert.Null(none.Principal);
        Assert.True(noneSignedOut);
    }

    [Fact]
    public void The_guides_say_when_a_sign_in_ends()
    {
        Assert.Contains("a sign-in ends 24 hours after you signed in (7 days with **Remember me**)", Lock583.Read(@"DOCS\01_AGENT_ACCOUNT_AND_DASHBOARD.md"));
        Assert.Contains("24 hours after they signed in, however much they use iPro, or 7 days with **Remember me**", Lock583.Read(@"DOCS\31_TEAM_MEMBERS.md"));
    }

    // ---------------------------------------------------------------- W10-07

    [Theory]
    [InlineData("/t/c/n/wp-3kQ9xZ_aB7cD1eF5gH2jK4mN6pR8sT0")]
    [InlineData("/t/c/n/Wp_3kQ9xZ-aB7cD1eF5gH2jK4mN6pR8sT0")]
    [InlineData("/t/o/n/wp_3kQ9xZ-aB7cD1eF5gH2jK4mN6pR8sT0.gif")]
    [InlineData("/T/O/drip/WP-3kQ9xZ-aB7cD1eF5gH2jK4mN6pR8sT0.GIF")]
    public void An_emails_tracking_link_whose_token_starts_like_a_WordPress_name_is_not_a_probe(string path)
    {
        Assert.True(ScannerProbes.IsProbe(new PathString(path)), "the scanner filter alone takes it for a probe");
        Assert.True(ShellPaths.IsTrackingLink(new PathString(path)), path);
    }

    [Theory]
    [InlineData("/t/c/n/wp-login.php")]              // a file name is not a token
    [InlineData("/t/c/.git/config")]
    [InlineData("/t/o/n/.env")]
    [InlineData("/t/wp-admin")]
    [InlineData("/t/c/n/wp-admin/admin-ajax.php")]   // longer than a tracking link
    [InlineData("/t/x/n/wp-abc")]
    [InlineData("/t/o/n/wp-abc")]                    // the pixel ends .gif
    [InlineData("/wp-login.php")]
    [InlineData("/blog/t/c/n/wp-abc")]
    [InlineData("/")]
    public void Any_other_address_is_still_judged_by_the_scanner_filter(string path) =>
        Assert.False(ShellPaths.IsTrackingLink(new PathString(path)), path);

    [Fact]
    public void The_tracking_link_is_let_through_before_the_scanner_filter_answers()
    {
        var program = Lock583.Read(@"src\IPRO.Web\Program.cs");
        var own = program.IndexOf("    if (IPRO.Web.Infrastructure.ShellPaths.IsTrackingLink(context.Request.Path))\n    {\n        await next();\n        return;\n    }\n", StringComparison.Ordinal);
        var probes = program.IndexOf("    if (IPRO.Web.Infrastructure.ScannerProbes.IsProbe(context.Request.Path))", StringComparison.Ordinal);
        Assert.True(own > 0 && probes > own, "the tracking link is tested first, in the same step");
        Assert.True(probes - own < 300, "nothing else sits between the two tests");
        Assert.False(ShellPaths.IsTrackingLink(PathString.Empty));
    }

    // ---------------------------------------------------------------- W10-08

    [Fact]
    public void The_gate_lets_the_error_page_through_before_any_of_its_redirects()
    {
        Assert.True(ShellPaths.IsErrorPage("/error/500"));
        Assert.True(ShellPaths.IsErrorPage("/error/404"));
        Assert.True(ShellPaths.IsErrorPage("/Error/403"));
        Assert.False(ShellPaths.IsErrorPage("/errors"));
        Assert.False(ShellPaths.IsErrorPage("/Billing"));
        Assert.False(ShellPaths.IsErrorPage("/Clients/error/500"));
        Assert.False(ShellPaths.IsErrorPage(null));

        var program = Lock583.Read(@"src\IPRO.Web\Infrastructure\PortalAccessGate.cs");   // X06-01: the gate moved out of Program.cs
        var gate = program.IndexOf("            path = path[\"/portal\".Length..];", StringComparison.Ordinal);
        var pass = program.IndexOf("        if (IPRO.Web.Infrastructure.ShellPaths.IsErrorPage(path))\n        {\n            await next();\n            return;\n        }\n", StringComparison.Ordinal);
        var password = program.IndexOf("        if (mustChangePassword && !canChangePassword && !canLogout)", StringComparison.Ordinal);
        var twoStep = program.IndexOf("        if (twoStepSetupRequired && !canChangePassword && !canLogout && !canUseTwoStep)", StringComparison.Ordinal);
        var billing = program.IndexOf("IsAccessGatedAsync(gateAgentId)", StringComparison.Ordinal);
        Assert.True(gate > 0 && pass > gate, "inside the gate, after /portal is taken off the path");
        Assert.True(password > pass && twoStep > pass && billing > pass, "before the password, two-step and billing redirects");
    }

    // ---------------------------------------------------------------- W10-12

    [Fact]
    public void The_session_and_antiforgery_cookies_carry_the_Secure_mark()
    {
        var program = Lock583.Read(@"src\IPRO.Web\Program.cs");
        var session = program.IndexOf("builder.Services.AddSession(o =>", StringComparison.Ordinal);
        Assert.True(session > 0);
        var sessionEnd = program.IndexOf("});", session, StringComparison.Ordinal);
        Assert.Contains("    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;", program[session..sessionEnd]);
        // SameAsRequest for antiforgery: Always makes it refuse every request that is not HTTPS.
        Assert.Contains("builder.Services.AddAntiforgery(o => o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest);", program);
        var redirect = program.IndexOf("app.UseHttpsRedirection();", StringComparison.Ordinal);
        var useSession = program.IndexOf("app.UseSession();", StringComparison.Ordinal);
        Assert.True(redirect > 0 && useSession > redirect, "a plain HTTP request is redirected before a session or a token cookie can be made");
    }

    // ---------------------------------------------------------------- W10-13

    [Fact]
    public void A_Key_Vault_setting_that_is_no_key_address_stops_the_start_and_no_setting_still_means_not_locked()
    {
        Assert.Null(KeyRingVault.KeyUriOrThrow(null));
        Assert.Null(KeyRingVault.KeyUriOrThrow(""));
        Assert.Null(KeyRingVault.KeyUriOrThrow("   "));
        Assert.Equal(new Uri("https://ipro-test-keys.vault.azure.net/keys/dataprotection"),
            KeyRingVault.KeyUriOrThrow(" https://ipro-test-keys.vault.azure.net/keys/dataprotection "));

        foreach (var mistyped in new[]
                 {
                     "https://ipro-test-keys.vault.azure.net/secrets/dataprotection", "http://ipro-test-keys.vault.azure.net/keys/dataprotection",
                     "ipro-test-keys.vault.azure.net/keys/dataprotection", "https://example.com/keys/dataprotection", "dataprotection"
                 })
        {
            var refused = Assert.Throws<InvalidOperationException>(() => KeyRingVault.KeyUriOrThrow(mistyped));
            Assert.Contains("Azure__DataProtectionKeyId is set but is not a Key Vault key address", refused.Message);
            Assert.DoesNotContain(mistyped, refused.Message);   // the value itself is never printed
        }

        var program = Lock583.Read(@"src\IPRO.Web\Program.cs");
        Assert.Contains("    var keyVaultKey = IPRO.Web.Infrastructure.KeyRingVault.KeyUriOrThrow(keyVaultSetting);", program);
        Assert.DoesNotContain("KeyRingVault.KeyUri(keyVaultSetting)", program);
    }

    [Fact]
    public void On_App_Service_a_key_ring_block_that_is_skipped_says_so()
    {
        const string vault = "https://ipro-test-keys.vault.azure.net/keys/dataprotection";
        Assert.Null(KeyRingVault.SkippedWarning(onAppService: false, siteName: null, storageSetting: null, vaultSetting: vault));   // a developer's PC
        Assert.Null(KeyRingVault.SkippedWarning(onAppService: true, siteName: "ipro-test-web", storageSetting: "UseDevelopmentStorage=true", vaultSetting: vault));

        var noStorage = KeyRingVault.SkippedWarning(onAppService: true, siteName: "ipro-test-web", storageSetting: " ", vaultSetting: null);
        Assert.StartsWith("[KeyRing] WARNING: Azure__StorageConnectionString is not set", noStorage);
        Assert.DoesNotContain("NOT locked", noStorage);

        var noStorageWithVault = KeyRingVault.SkippedWarning(onAppService: true, siteName: "ipro-test-web", storageSetting: null, vaultSetting: vault);
        Assert.Contains("NOT locked with Key Vault, although Azure__DataProtectionKeyId is set", noStorageWithVault);
        Assert.DoesNotContain(vault, noStorageWithVault);

        Assert.StartsWith("[KeyRing] WARNING: WEBSITE_SITE_NAME is not set", KeyRingVault.SkippedWarning(true, null, "UseDevelopmentStorage=true", null));

        var program = Lock583.Read(@"src\IPRO.Web\Program.cs");
        var warning = program.IndexOf("if (IPRO.Web.Infrastructure.KeyRingVault.SkippedWarning(keyFolder != null, keyCopyName, keyCopyStorage,", StringComparison.Ordinal);
        var block = program.IndexOf("if (keyFolder != null && !string.IsNullOrWhiteSpace(keyCopyName) && !string.IsNullOrWhiteSpace(keyCopyStorage))", StringComparison.Ordinal);
        Assert.True(warning > 0 && block > warning, "the warning is decided outside the block it is about");
        Assert.Contains("    Console.WriteLine(keyRingSkipped);", program);
    }

    // ---------------------------------------------------------------- W10-16

    // The controllers whose every action is open to anyone, by design ([AllowAnonymous] on the class).
    private static readonly string[] OpenControllers =
    {
        nameof(AzureEmailEventsController), nameof(BuilderApiController), nameof(ClientDocumentController), nameof(ClientPortalAccountController),
        nameof(EmailPreferencesController), nameof(EmailTrackingController), nameof(ErrorController), nameof(HomeController), nameof(MediaController),
        nameof(PaymentsWebhookController), nameof(PollVoteController), nameof(PreviewController), nameof(PublicBookingController), nameof(PublicWebsiteController),
        nameof(SesEmailEventsController), nameof(TestimonialRequestController)
    };

    // The actions open to anyone inside a controller that otherwise needs a sign-in.
    private static readonly string[] OpenActions =
    {
        // The ways in, and out.
        "AccountController.Login", "AccountController.ForgotPassword", "AccountController.ForgotPasswordConfirmation", "AccountController.ResetPassword",
        "AccountController.Register", "AccountController.ValidatePromoCode", "AccountController.Logout", "AccountController.LogoutPage",
        "AccountController.AccessDenied", "AccountController.TeamSignIn",
        "TwoStepController.Verify", "TwoStepController.SendCode",
        // Links in emails, and the providers' own calls (each checks a signature or a token itself).
        "NewsletterController.Unsubscribe", "NewsletterController.UnsubscribeNow",
        "BillingController.Webhook",
        // 774: a phone's calendar reads it with no sign-in; the sealed link is the key.
        "CalendarLinkController.Feed"
    };

    // 683 (the sweeps of 2026-12-10, X02-06): every POST, PUT, PATCH and DELETE is checked by the filter Program.cs adds
    // for every action (AutoValidateAntiforgeryTokenAttribute), whatever the action's own attributes say, so an action
    // that names no verb is checked too. The only way round it is [IgnoreAntiforgeryToken]; each action that takes it is
    // named here with what protects it instead. A new one is a deliberate change to this list.
    internal static readonly (string Action, string Key)[] PostsWithoutAToken =
    {
        ("AzureEmailEventsController.Index", "Event Grid's shared secret, compared in fixed time"),
        ("BillingController.Webhook", "PayPal's signature, checked with PayPal"),
        ("BuilderApiController.LookOf", "the shared service key and the builder session"),
        ("BuilderApiController.Open", "the shared service key and the one-time pass"),
        ("BuilderApiController.Preview", "the shared service key and the builder session"),
        ("BuilderApiController.Return", "the shared service key and the builder session"),
        ("ClientDocumentController.Approve", "the invoice link's token"),
        ("ClientDocumentController.Decline", "the invoice link's token"),
        ("ClientDocumentController.Seen", "the invoice link's token (the page's script calls it)"),
        ("EmailPreferencesController.Confirm", "the confirmation email's token"),
        ("EmailPreferencesController.OneClick", "the preferences token in the List-Unsubscribe address (RFC 8058, the mail provider posts)"),
        ("EmailPreferencesController.Save", "the preferences token in the form"),
        ("EmailPreferencesController.Unsubscribe", "the preferences token in the form"),
        ("ErrorController.Status", "changes nothing; re-runs a refused POST to show its error page"),
        ("NewsletterController.UnsubscribeNow", "the unsubscribe token in the List-Unsubscribe address (RFC 8058, the mail provider posts)"),
        ("PaymentsWebhookController.Stripe", "the Stripe-Signature header"),
        ("PublicWebsiteController.SubmitLeadForm", "a form inside another site's page (no cookie to forge; its spam checks and limits)"),
        ("SesEmailEventsController.Index", "the SNS signature and the shared secret"),
    };

    [Fact]
    public void Every_portal_controller_says_who_may_open_it_and_a_new_open_one_must_be_listed_here()
    {
        var controllers = PortalControllers();
        Assert.True(controllers.Count >= 45, "the portal's controllers were found");

        var unlisted = new List<string>();
        foreach (var type in controllers)
        {
            var classAuthorize = type.IsDefined(typeof(AuthorizeAttribute), true);
            var classAnonymous = type.IsDefined(typeof(AllowAnonymousAttribute), true);
            foreach (var action in Actions(type))
            {
                var open = classAnonymous
                           || action.IsDefined(typeof(AllowAnonymousAttribute), true)
                           || !(classAuthorize || action.IsDefined(typeof(AuthorizeAttribute), true));
                if (!open) continue;
                var name = type.Name + "." + action.Name;
                if (!OpenControllers.Contains(type.Name) && !OpenActions.Contains(name)) unlisted.Add(name);
            }
        }
        Assert.True(unlisted.Count == 0,
            "open to anyone without a sign-in, and not in this test's lists (add [Authorize], or list it here on purpose): " + string.Join(", ", unlisted.Distinct()));

        // A listed controller really is marked open, so the list cannot hide one that merely forgot [Authorize].
        foreach (var name in OpenControllers)
        {
            var type = Assert.Single(controllers, c => c.Name == name);
            Assert.True(type.IsDefined(typeof(AllowAnonymousAttribute), true), name + " is listed as open but does not say [AllowAnonymous]");
        }
        // The one controller with no rule on the class: every action there that is not a way in says [Authorize].
        Assert.False(typeof(AccountController).IsDefined(typeof(AuthorizeAttribute), true));
        Assert.True(typeof(AccountController).GetMethod(nameof(AccountController.SetPortalAccentColor))!.IsDefined(typeof(AuthorizeAttribute), true));
    }

    [Fact]
    public void Every_portal_POST_checks_the_antiforgery_token_or_says_why_not()
    {
        // X02-06: the check is on for every action by default, as SuperAdmin's (A01-13). Batch32CTests runs the filter.
        var program = Lock583.Read(@"src\IPRO.Web\Program.cs");
        Assert.Contains("o.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());", program);
        // ...and the line is live code, not a comment (the review of batch 32: a commented-out line passed the pin).
        Assert.Contains(program.Split('\n'), line => line.Trim() == "o.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute());");

        // The actions that answer a POST (an unsafe verb named, or no verb named at all) and skip the check.
        var skipping = new List<string>();
        var verbless = new List<string>();
        foreach (var type in PortalControllers())
        {
            var classSkips = type.IsDefined(typeof(IgnoreAntiforgeryTokenAttribute), true);
            foreach (var action in Actions(type))
            {
                var verbs = action.GetCustomAttributes(true).OfType<IActionHttpMethodProvider>().SelectMany(a => a.HttpMethods).ToList();
                var answersAPost = verbs.Count == 0 || verbs.Any(m => !HttpMethods.IsGet(m) && !HttpMethods.IsHead(m));
                if (!answersAPost) continue;
                var skips = action.IsDefined(typeof(IgnoreAntiforgeryTokenAttribute), true)
                            || (classSkips && !action.IsDefined(typeof(ValidateAntiForgeryTokenAttribute), true));
                if (!skips) continue;
                var name = type.Name + "." + action.Name;
                skipping.Add(name);
                if (verbs.Count == 0) verbless.Add(name);
            }
        }
        Assert.Equal(PostsWithoutAToken.Select(p => p.Action).OrderBy(n => n, StringComparer.Ordinal).ToArray(),
            skipping.Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray());
        Assert.All(PostsWithoutAToken, p => Assert.False(string.IsNullOrWhiteSpace(p.Key), p.Action + " says what protects it"));
        // An action that skips the check names its verb, so it answers nothing it was not meant for. The error page is
        // the one exception: it is re-run with whatever verb the failed request used.
        Assert.Equal(new[] { "ErrorController.Status" }, verbless.Distinct().ToArray());
    }

    // ---------------------------------------------------------------- W10-22

    [Fact]
    public void The_url_space_rule_holds_no_branch_for_an_address_it_is_never_handed()
    {
        var program = Lock583.Read(@"src\IPRO.Web\Program.cs");
        var rule = program.IndexOf("// THE URL-SPACE RULE.", StringComparison.Ordinal);
        var routing = program.IndexOf("app.UseRouting();", StringComparison.Ordinal);
        Assert.True(rule > 0 && routing > rule);
        var body = program[rule..routing];
        // "publicwebsite" is a never-shadowed prefix: such an address is not handed to the rule, so it has no branch.
        Assert.Contains("\"account\" or \"billing\" or \"publicwebsite\"", program);
        Assert.DoesNotContain("requestedPath.Equals(", body);
        Assert.DoesNotContain("requestedPath.StartsWith(", body);
        Assert.DoesNotContain("PublicWebsite/DownloadLeadMagnet", body);
        // The two cases left: the front page, and a page by its address.
        Assert.Contains("        if (string.IsNullOrWhiteSpace(requestedPath))\n        {\n            context.Request.Path = \"/PublicWebsite\";\n        }\n        else\n        {\n            context.Request.Path = \"/PublicWebsite/Page\";\n            context.Request.QueryString = existingQuery.Add(\"slug\", requestedPath);\n        }\n", body);
        // The last line of the address test was always true, and the tenant resolver nobody asked for is not registered.
        Assert.DoesNotContain("|| !platformDomains.Contains(host);", program);
        Assert.DoesNotContain("ITenantResolver", program);
    }

    // ---------------------------------------------------------------- W12-12

    [Fact]
    public void The_platform_address_is_never_the_placeholder_and_follows_the_second_key()
    {
        // The tracked appsettings.json holds the placeholder; an environment that set only App:PortalBaseUrl was sent there.
        Assert.Equal("https://portal.example.test", PlatformAliasHosts.PlatformBase(Config(("App:BaseUrl", "https://yourdomain.com"), ("App:PortalBaseUrl", "https://portal.example.test/"))));
        Assert.DoesNotContain("yourdomain.com", PlatformAliasHosts.PlatformBase(Config(("App:BaseUrl", "https://yourdomain.com"))));
        Assert.Equal("https://portal.example.test/",
            PlatformAliasHosts.PageUrl(Config(("App:BaseUrl", "https://yourdomain.com"), ("App:PortalBaseUrl", "https://portal.example.test")), "/"));

        // A real value is used as it was, and with no value the default is as before.
        Assert.Equal("https://app.example.test", PlatformAliasHosts.PlatformBase(Config(("App:BaseUrl", " https://app.example.test/ "))));
        Assert.Equal("https://app.example.test", PlatformAliasHosts.PlatformBase(Config(("App:BaseUrl", "https://app.example.test"), ("App:PortalBaseUrl", "https://portal.example.test"))));
        Assert.Equal("https://app.iproadvisers.com", PlatformAliasHosts.PlatformBase(Config()));

        // The URL-space rule asks the same helper which host is the platform's own.
        var program = Lock583.Read(@"src\IPRO.Web\Program.cs");
        Assert.Contains("    var baseUrl = IPRO.Utility.WebAppUrlHelper.GetWebAppBaseUrl(configuration);", program);
        Assert.DoesNotContain("var baseUrl = configuration[\"App:BaseUrl\"];", program);
    }

    // ---------------------------------------------------------------- KEY-8

    [Fact]
    public async Task The_lock_step_tries_again_after_a_vault_call_that_timed_out_and_says_so_when_it_gives_up()
    {
        var folder = TempFolder("b24k8");
        try
        {
            MakePlainKey(folder);
            var encryptor = new FailingEncryptor(() => new TaskCanceledException("the vault did not answer in time"));
            using var provider = LockProvider(folder, encryptor);
            var service = ActivatorUtilities.CreateInstance<KeyRingLockService>(provider);

            var waits = new List<int>();
            var line = await service.RunAsync(attempt => { waits.Add(attempt); return TimeSpan.Zero; }, CancellationToken.None);

            // A timed-out call is a cancelled call; it used to end the step on its first try, silently.
            Assert.Equal(KeyRingLockService.Tries, encryptor.Calls);
            Assert.Equal(Enumerable.Range(1, KeyRingLockService.Tries), waits);
            Assert.Equal(KeyRingLockService.GaveUpLine, line);
            Assert.StartsWith("[KeyRing] NOT locked with Key Vault: the lock step gave up after 12 tries.", line);
        }
        finally
        {
            Directory.Delete(folder.FullName, recursive: true);
        }
    }

    [Fact]
    public async Task The_lock_step_ends_quietly_when_the_app_is_stopping()
    {
        var folder = TempFolder("b24k8s");
        try
        {
            MakePlainKey(folder);
            var encryptor = new FailingEncryptor(() => new InvalidOperationException("not reached"));
            using var provider = LockProvider(folder, encryptor);
            var service = ActivatorUtilities.CreateInstance<KeyRingLockService>(provider);
            using var stopping = new CancellationTokenSource();
            stopping.Cancel();

            Assert.Null(await service.RunAsync(_ => TimeSpan.FromMinutes(5), stopping.Token));
            Assert.Equal(0, encryptor.Calls);
        }
        finally
        {
            Directory.Delete(folder.FullName, recursive: true);
        }
    }

    // ---------------------------------------------------------------- W11-11

    [Fact]
    public void A_key_ring_move_that_fails_part_way_leaves_no_part_behind_and_is_done_again_at_the_next_read()
    {
        var own = TempFolder("b24own");
        var shared = TempFolder("b24shared");
        try
        {
            const string first = "key-11111111-1111-1111-1111-111111111111";
            const string second = "key-22222222-2222-2222-2222-222222222222";
            Directory.CreateDirectory(shared.FullName);
            Key("11111111-1111-1111-1111-111111111111").Save(Path.Combine(shared.FullName, first + ".xml"));
            Key("22222222-2222-2222-2222-222222222222").Save(Path.Combine(shared.FullName, second + ".xml"));
            // The second key cannot be written: a folder stands where its file must go.
            Directory.CreateDirectory(own.FullName);
            var inTheWay = Path.Combine(own.FullName, second + ".xml");
            Directory.CreateDirectory(inTheWay);

            MirroredKeyRepository Repository() => new(own, new EmptyCopy(), NullLoggerFactory.Instance, shared);

            // The read fails (Data Protection tries again and makes no new key), and no key file is left in the own folder:
            // before, the one key that did get in became the whole ring, and the other was never taken.
            Assert.Throws<IOException>(() => Repository().GetAllElements());
            Assert.Empty(Directory.GetFiles(own.FullName, "*.xml"));
            Assert.False(File.Exists(Path.Combine(shared.FullName, MirroredKeyRepository.MovedNote)));
            Assert.Throws<IOException>(() => Repository().GetAllElements());   // and again, for as long as it cannot be done
            Assert.Empty(Directory.GetFiles(own.FullName, "*.xml"));

            // Once the folder can be written, the next read takes the whole ring.
            Directory.Delete(inTheWay);
            var ring = Repository().GetAllElements();
            Assert.Equal(new[] { "11111111-1111-1111-1111-111111111111", "22222222-2222-2222-2222-222222222222" },
                ring.Select(k => k.Attribute("id")!.Value).OrderBy(id => id, StringComparer.Ordinal).ToArray());
            Assert.True(File.Exists(Path.Combine(own.FullName, first + ".xml")));
            Assert.True(File.Exists(Path.Combine(own.FullName, second + ".xml")));
            Assert.True(File.Exists(Path.Combine(shared.FullName, MirroredKeyRepository.MovedNote)));
        }
        finally
        {
            foreach (var folder in new[] { own, shared })
            {
                folder.Refresh();
                if (folder.Exists) folder.Delete(recursive: true);
            }
        }
    }

    // Review fix (batch 24): a key file that cannot be READ for the moment fails the move as a failed write does. Before,
    // it was skipped, the other key was taken and became the whole ring, and the skipped key was never taken.
    [Fact]
    public void A_key_ring_move_waits_for_a_key_file_it_cannot_read_and_skips_only_a_file_that_is_not_a_key()
    {
        var own = TempFolder("b24ownread");
        var shared = TempFolder("b24sharedread");
        try
        {
            const string first = "key-33333333-3333-3333-3333-333333333333";
            const string second = "key-44444444-4444-4444-4444-444444444444";
            Directory.CreateDirectory(shared.FullName);
            Key("33333333-3333-3333-3333-333333333333").Save(Path.Combine(shared.FullName, first + ".xml"));
            Key("44444444-4444-4444-4444-444444444444").Save(Path.Combine(shared.FullName, second + ".xml"));
            File.WriteAllText(Path.Combine(shared.FullName, "notes.xml"), "not a key file, and not XML");

            MirroredKeyRepository Repository() => new(own, new EmptyCopy(), NullLoggerFactory.Instance, shared);

            // Something else holds the second key open (as Kudu can): nothing is taken, and the read is tried again.
            using (new FileStream(Path.Combine(shared.FullName, second + ".xml"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<IOException>(() => Repository().GetAllElements());
                own.Refresh();
                Assert.True(!own.Exists || Directory.GetFiles(own.FullName, "*.xml").Length == 0);
                Assert.False(File.Exists(Path.Combine(shared.FullName, MirroredKeyRepository.MovedNote)));
            }

            // Once it can be read, the next read takes both keys; the file that is not XML is left where it is.
            var ring = Repository().GetAllElements();
            Assert.Equal(new[] { "33333333-3333-3333-3333-333333333333", "44444444-4444-4444-4444-444444444444" },
                ring.Select(k => k.Attribute("id")!.Value).OrderBy(id => id, StringComparer.Ordinal).ToArray());
            Assert.False(File.Exists(Path.Combine(own.FullName, "notes.xml")));
            Assert.True(File.Exists(Path.Combine(shared.FullName, MirroredKeyRepository.MovedNote)));
        }
        finally
        {
            foreach (var folder in new[] { own, shared })
            {
                folder.Refresh();
                if (folder.Exists) folder.Delete(recursive: true);
            }
        }
    }

    // ================================================================ harness

    // The cookie PortalSignIn makes for a request whose open session is `open` (null: nobody signed in).
    private static async Task<ClaimsPrincipal> MakeCookieAsync(ClaimsPrincipal? open, AuthenticationProperties props, AgentUser adviser, TeamMember? member = null)
    {
        var recorder = new SignInRecorder();
        var services = new ServiceCollection();
        services.AddSingleton<IAuthenticationService>(recorder);
        var http = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = open ?? new ClaimsPrincipal(new ClaimsIdentity())
        };
        if (member == null) await PortalSignIn.AdviserAsync(http, adviser, props, null);
        else await PortalSignIn.TeamMemberAsync(http, member, adviser, props, null);
        return Assert.IsType<ClaimsPrincipal>(recorder.SignedIn);
    }

    // The portal's cookie check (AgentCookieRevalidator.ValidatePrincipal) run on one ticket; true when it signed out.
    private static async Task<(CookieValidatePrincipalContext Context, bool SignedOut)> ValidateAsync(
        TestDatabase testDb, ClaimsPrincipal principal, AuthenticationProperties properties)
    {
        await using var db = testDb.CreateContext();
        var recorder = new SignInRecorder();
        var services = new ServiceCollection();
        services.AddSingleton(db);
        services.AddSingleton<IAuthenticationService>(recorder);
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var scheme = new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler));
        var context = new CookieValidatePrincipalContext(http, scheme, new CookieAuthenticationOptions(),
            new AuthenticationTicket(principal, properties, scheme.Name));
        await new AgentCookieRevalidator().ValidatePrincipal(context);
        return (context, recorder.SignedOut);
    }

    private static ClaimsPrincipal Unstamped(ClaimsPrincipal user) =>
        new(new ClaimsIdentity(
            user.Claims.Where(c => c.Type != PortalSignIn.SignedInAtClaimType && c.Type != PortalSignIn.RememberedClaimType),
            CookieAuthenticationDefaults.AuthenticationScheme));

    private static ClaimsPrincipal Restamp(ClaimsPrincipal user, DateTimeOffset signedInAt, bool remembered) =>
        PortalSignIn.WithSessionStamp(Unstamped(user), signedInAt, remembered);

    private sealed class SignInRecorder : IAuthenticationService
    {
        public ClaimsPrincipal? SignedIn { get; private set; }
        public bool SignedOut { get; private set; }

        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;

        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
        {
            SignedIn = principal;
            return Task.CompletedTask;
        }

        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
        {
            SignedOut = true;
            return Task.CompletedTask;
        }
    }

    private static List<Type> PortalControllers() =>
        typeof(AccountController).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && typeof(ControllerBase).IsAssignableFrom(t))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

    // What MVC takes for an action: a public method of the controller's own that is not marked [NonAction].
    private static IEnumerable<MethodInfo> Actions(Type controller) =>
        controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName && !m.IsGenericMethodDefinition
                        && m.GetBaseDefinition().DeclaringType != typeof(object)
                        && !m.IsDefined(typeof(NonActionAttribute), true));

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    private static DirectoryInfo TempFolder(string name) =>
        new(Path.Combine(Path.GetTempPath(), "ipro-" + name + "-" + Guid.NewGuid().ToString("N")[..12]));

    private static XElement Key(string id) =>
        new("key", new XAttribute("id", id), new XAttribute("version", "1"), new XElement("creationDate", "2026-12-06T17:00:00Z"));

    // One real Data Protection key in the folder, its secret in plain XML (the portal before Key Vault).
    private static void MakePlainKey(DirectoryInfo folder)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().SetApplicationName("ipro-b24-test").PersistKeysToFileSystem(folder);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IDataProtectionProvider>().CreateProtector("ipro-b24").Protect("hello");
        var file = Assert.Single(Directory.GetFiles(folder.FullName, "key-*.xml"));
        Assert.True(KeyRingLocking.HoldsPlainSecret(XElement.Load(file)), "the key is plain, so the lock step has something to lock");
    }

    // The portal's services as far as the lock step needs them: the ring in `folder`, and an encryptor in place of Key Vault.
    private static ServiceProvider LockProvider(DirectoryInfo folder, IXmlEncryptor encryptor)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDataProtection().SetApplicationName("ipro-b24-test");
        services.AddOptions<KeyManagementOptions>().Configure(o =>
        {
            o.XmlRepository = new MirroredKeyRepository(folder, new EmptyCopy(), NullLoggerFactory.Instance);
            o.XmlEncryptor = encryptor;
        });
        return services.BuildServiceProvider();
    }

    private sealed class FailingEncryptor : IXmlEncryptor
    {
        private readonly Func<Exception> _failure;
        public FailingEncryptor(Func<Exception> failure) => _failure = failure;
        public int Calls { get; private set; }

        public EncryptedXmlInfo Encrypt(XElement plaintextElement)
        {
            Calls++;
            throw _failure();
        }
    }

    // A second copy in storage that can be read and holds nothing (an app that never had one).
    private sealed class EmptyCopy : IKeyCopyStore
    {
        public IReadOnlyList<(string Name, XElement Element)> ReadAll() => new List<(string, XElement)>();
        public void Write(string name, XElement element) { }
        public int Replace(string name, XElement element) => 0;
        public int DeleteEarlierVersions(string name) => 0;
    }
}
