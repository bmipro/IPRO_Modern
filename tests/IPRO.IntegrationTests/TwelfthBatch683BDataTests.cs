using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Xunit;
using WebLimits = IPRO.Web.Infrastructure.EndpointRateLimits;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: a twelfth batch, group B's limit and sign-in half (the public-site half
// is in TwelfthBatch683BTests). The owner decided both on 2026-12-01.
//   W10-05  300 pages a minute for one visitor, whatever the addresses; a signed-in adviser, team member or client is
//           counted on their own account; files and the machine doors are not counted
//   D02-04  a browser that has signed in to an account before may still try its password while the account is
//           locked, on five tries of its own; nobody else, and nothing gets worse for anyone
//
// The W10-05 tests run against a small server on a loopback port: the portal's real routing table and limiters in
// Program.cs's order (files, routing, the per-action limiter, the overall limit); as in RateLimitByAction582Tests the
// actions never run, the last middleware answers with the name of the action the request reached, and X-Test-Visitor
// stands in for the address Azure reports.
public class TwelfthBatch683BDataTests : IClassFixture<TwelfthBatch683BDataTests.PageLimitHost>
{
    private static int _visitors;
    private readonly PageLimitHost _host;

    public TwelfthBatch683BDataTests(PageLimitHost host) => _host = host;

    private static string NewVisitor()
    {
        var n = Interlocked.Increment(ref _visitors);
        return $"198.19.{n / 250}.{n % 250 + 1}";
    }

    // ---------------------------------------------------------------- W10-05

    // 683 (W10-05): the general limit counted each page address on its own, so a visitor asking for a different
    // address every time was never slowed (about 950 requests in a minute from one scanner, none refused). Three
    // hundred in a minute is now the most, whatever the addresses.
    [Fact]
    public async Task The_301st_page_in_a_minute_is_refused_whatever_its_address_and_the_machine_doors_still_answer()
    {
        Assert.Equal(300, OverallPageLimit.PagesAMinute);
        Assert.Equal("Too many requests. Please try again in a minute.", OverallPageLimit.Message);
        var visitor = NewVisitor();
        for (var i = 1; i <= OverallPageLimit.PagesAMinute; i++)
            Assert.Contains("HomeController.Index (", await _host.ReachedAsync(HttpMethod.Get, $"/Home/Index/{i}", visitor));

        // One more, at an address never asked for before. (Before: it passed, as every new address did.)
        var refused = await _host.SendAsync(HttpMethod.Get, "/Home/Index/301", visitor);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.Status);
        Assert.Equal(OverallPageLimit.Message, refused.Body);
        Assert.StartsWith("text/plain", refused.ContentType);
        Assert.Equal("no-store", refused.CacheControl);
        Assert.NotNull(refused.RetryAfterSeconds);
        Assert.InRange(refused.RetryAfterSeconds!.Value, 1, 60);

        // Every other page is refused too, however it is spelled; a search engine's crawler gets the same answer.
        foreach (var path in new[] { "/", "/portal/Dashboard", "/Account/Login", "/PublicWebsite/Page?slug=about", "/email-preferences?token=x", "/Newsletter/Unsubscribe?token=x", "/no/such/page" })
            Assert.Equal(HttpStatusCode.TooManyRequests, (await _host.SendAsync(HttpMethod.Get, path, visitor)).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _host.SendAsync(HttpMethod.Get, "/Home/Index/302", visitor, userAgent: "Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")).Status);

        // What is not a page still answers for this visitor: the builder's own calls, the email and payment
        // providers' notices, the one-click unsubscribes, an email's pictures and links.
        foreach (var (method, path, action) in new[]
        {
            (HttpMethod.Post, "/builder-api/session", "BuilderApiController.Open ("),
            (HttpMethod.Post, "/SesEmailEvents", "SesEmailEventsController.Index ("),
            (HttpMethod.Post, "/AzureEmailEvents", "AzureEmailEventsController.Index ("),
            (HttpMethod.Post, "/payments/stripe/webhook", "PaymentsWebhookController.Stripe ("),
            (HttpMethod.Post, "/billing/webhook", "BillingController.Webhook ("),
            (HttpMethod.Post, "/Newsletter/SendGridEvents", "NewsletterController.SendGridEvents ("),
            (HttpMethod.Post, "/Newsletter/Unsubscribe", "NewsletterController.UnsubscribeNow ("),
            (HttpMethod.Post, "/email-preferences", "EmailPreferencesController.OneClick ("),
            (HttpMethod.Get, "/t/o/news/abc.gif", "EmailTrackingController.Open ("),
            (HttpMethod.Get, "/t/c/news/abc", "EmailTrackingController.Click ("),
            (HttpMethod.Get, "/media/newsletters/picture.png", "MediaController.Get ("),
        })
        {
            Assert.Contains(action, await _host.ReachedAsync(method, path, visitor));
        }
        // The health addresses and the job dashboard (not mapped on this server: "no action", but never 429).
        foreach (var path in new[] { "/health", "/health/version", "/health/imaging", "/hangfire", "/hangfire/jobs/enqueued" })
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await _host.SendAsync(HttpMethod.Get, path, visitor)).Status);
        // A file under wwwroot is answered before the limit is ever asked.
        var file = await _host.SendAsync(HttpMethod.Get, "/css/site.css", visitor);
        Assert.Equal(HttpStatusCode.OK, file.Status);
        Assert.StartsWith("text/css", file.ContentType);

        // Another visitor is not held back by this one.
        Assert.Contains("HomeController.Index (", await _host.ReachedAsync(HttpMethod.Get, "/Home/Index/1", NewVisitor()));
    }

    // 683 (W10-05): "pictures, styles and scripts do not count, only pages" (the owner), nor do the doors one address
    // rightly knocks on many times. Three hundred of each first, then the whole allowance of pages is still there.
    [Fact]
    public async Task Files_and_the_machine_doors_use_none_of_a_visitors_three_hundred_pages()
    {
        var visitor = NewVisitor();
        for (var i = 0; i <= OverallPageLimit.PagesAMinute; i++)
            Assert.Equal(HttpStatusCode.OK, (await _host.SendAsync(HttpMethod.Get, "/css/site.css", visitor)).Status);
        for (var i = 0; i <= OverallPageLimit.PagesAMinute; i++)
            Assert.Contains("BuilderApiController.Open (", await _host.ReachedAsync(HttpMethod.Post, "/builder-api/session", visitor));
        for (var i = 0; i < 40; i++)
        {
            Assert.Contains("EmailTrackingController.Open (", await _host.ReachedAsync(HttpMethod.Get, $"/t/o/news/token{i}.gif", visitor));
            Assert.Contains("SesEmailEventsController.Index (", await _host.ReachedAsync(HttpMethod.Post, "/SesEmailEvents", visitor));
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await _host.SendAsync(HttpMethod.Get, "/health", visitor)).Status);
        }

        for (var i = 1; i <= OverallPageLimit.PagesAMinute; i++)
            Assert.Contains("HomeController.Index (", await _host.ReachedAsync(HttpMethod.Get, $"/Home/Index/{i}", visitor));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _host.SendAsync(HttpMethod.Get, "/Home/Index/301", visitor)).Status);
    }

    // 683 (W10-05), the owner 2026-12-01: "a signed-in adviser or client is counted on their own account, so an office
    // of advisers behind one internet address does not share one allowance".
    [Fact]
    public async Task Two_signed_in_advisers_behind_one_address_each_have_their_own_three_hundred()
    {
        var office = NewVisitor();
        var first = _host.PortalCookie(new Claim(ClaimTypes.NameIdentifier, "7101"));
        var second = _host.PortalCookie(new Claim(ClaimTypes.NameIdentifier, "7102"));

        for (var i = 1; i <= OverallPageLimit.PagesAMinute; i++)
            Assert.Contains("HomeController.Index (", await _host.ReachedAsync(HttpMethod.Get, $"/Home/Index/{i}", office, first));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _host.SendAsync(HttpMethod.Get, "/Home/Index/301", office, first)).Status);

        // The colleague at the next desk, the same address: untouched. (Counted by address they would be refused.)
        for (var i = 1; i <= OverallPageLimit.PagesAMinute; i++)
            Assert.Contains("HomeController.Index (", await _host.ReachedAsync(HttpMethod.Get, $"/Home/Index/{i}", office, second));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _host.SendAsync(HttpMethod.Get, "/Home/Index/301", office, second)).Status);

        // So are the first adviser's team member (their own account), a client in the waiting room, and anyone in
        // the office who is not signed in (the address's own allowance).
        var member = _host.PortalCookie(new Claim(ClaimTypes.NameIdentifier, "7101"), new Claim("TeamMemberId", "5501"));
        var client = _host.ClientCookie(new Claim(ClaimTypes.NameIdentifier, "9101"));
        Assert.Contains("HomeController.Index (", await _host.ReachedAsync(HttpMethod.Get, "/Home/Index/1", office, member));
        Assert.Contains("HomeController.Index (", await _host.ReachedAsync(HttpMethod.Get, "/Home/Index/1", office, client));
        Assert.Contains("HomeController.Index (", await _host.ReachedAsync(HttpMethod.Get, "/Home/Index/1", office));

        // The account is the adviser's wherever they are: from another address the first one is still used up.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _host.SendAsync(HttpMethod.Get, "/Home/Index/1", NewVisitor(), first)).Status);
    }

    // 683 (W10-05): a cookie that is not a good session names nobody: its sender is counted by address, like any
    // visitor. Only a session the app itself sealed, not past its end, is counted on its account.
    [Fact]
    public async Task An_expired_or_made_up_session_cookie_is_counted_by_the_visitors_address()
    {
        var visitor = NewVisitor();
        for (var i = 1; i <= OverallPageLimit.PagesAMinute; i++)
            Assert.Contains("HomeController.Index (", await _host.ReachedAsync(HttpMethod.Get, $"/Home/Index/{i}", visitor));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await _host.SendAsync(HttpMethod.Get, "/Home/Index/301", visitor)).Status);

        var name = _host.PortalCookieName;
        var expired = _host.PortalCookie(DateTimeOffset.UtcNow.AddMinutes(-5), new Claim(ClaimTypes.NameIdentifier, "7201"));
        var good = _host.PortalCookie(new Claim(ClaimTypes.NameIdentifier, "7202"));
        var tampered = good[..^6] + (good.EndsWith("AAAAAA", StringComparison.Ordinal) ? "BBBBBB" : "AAAAAA");
        foreach (var cookie in new[] { expired, tampered, $"{name}=made-up", $"{name}=", $"IPRO.ClientPortal=made-up" })
            Assert.Equal(HttpStatusCode.TooManyRequests, (await _host.SendAsync(HttpMethod.Get, "/Home/Index/302", visitor, cookie)).Status);
        // The good session, from that same used-up address, is its own account.
        Assert.Contains("HomeController.Index (", await _host.ReachedAsync(HttpMethod.Get, "/Home/Index/303", visitor, good));

        // The name each request is counted under, asked directly.
        string Who(string address, string? cookie)
        {
            var http = new DefaultHttpContext { RequestServices = _host.Services };
            http.Connection.RemoteIpAddress = IPAddress.Parse(address);
            if (cookie != null) http.Request.Headers.Cookie = cookie;
            return OverallPageLimit.WhoIsAsking(http);
        }
        Assert.Equal("visitor:203.0.113.77", Who("203.0.113.77", null));
        Assert.Equal("visitor:203.0.113.77", Who("203.0.113.77", expired));
        Assert.Equal("visitor:203.0.113.77", Who("203.0.113.77", tampered));
        Assert.Equal("visitor:203.0.113.77", Who("203.0.113.77", $"{name}=made-up"));
        Assert.Equal("visitor:2001:db8:5:6::/64", Who("2001:db8:5:6::1234", null));   // IPv6 by its /64, as every per-visitor limit
        Assert.Equal("adviser:7202", Who("203.0.113.77", good));
        Assert.Equal("member:5502", Who("203.0.113.77", _host.PortalCookie(new Claim(ClaimTypes.NameIdentifier, "7202"), new Claim("TeamMemberId", "5502"))));
        Assert.Equal("client:9102", Who("203.0.113.77", _host.ClientCookie(new Claim(ClaimTypes.NameIdentifier, "9102"))));
        Assert.Equal("visitor:203.0.113.77", Who("203.0.113.77", _host.ClientCookie(DateTimeOffset.UtcNow.AddMinutes(-5), new Claim(ClaimTypes.NameIdentifier, "9103"))));
        // Both sessions in one browser (an adviser looking at their own client portal): the adviser's.
        Assert.Equal("adviser:7202", Who("203.0.113.77", good + "; " + _host.ClientCookie(new Claim(ClaimTypes.NameIdentifier, "9102"))));
        // No services to read a session with: the address.
        var bare = new DefaultHttpContext();
        bare.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.78");
        bare.Request.Headers.Cookie = good;
        Assert.Equal("visitor:203.0.113.78", OverallPageLimit.WhoIsAsking(bare));
    }

    // 683 (W10-05): the branded error page is the same request run again (456); it is not counted a second time, and
    // the health addresses are told from a page that merely begins with the same letters.
    [Fact]
    public void A_request_run_again_as_the_error_page_and_the_health_addresses_are_not_counted()
    {
        static DefaultHttpContext At(string path)
        {
            var http = new DefaultHttpContext();
            http.Request.Path = path;
            return http;
        }
        Assert.False(OverallPageLimit.IsExempt(At("/about")));
        Assert.False(OverallPageLimit.IsExempt(At("/error/404")));   // asked for directly, it is a page like any other
        var rerun = At("/error/404");
        rerun.Features.Set<IStatusCodeReExecuteFeature>(new StatusCodeReExecuteFeature());
        Assert.True(OverallPageLimit.IsExempt(rerun));

        Assert.True(OverallPageLimit.IsExempt(At("/health")));
        Assert.True(OverallPageLimit.IsExempt(At("/health/version")));
        Assert.True(OverallPageLimit.IsExempt(At("/hangfire/jobs")));
        Assert.False(OverallPageLimit.IsExempt(At("/healthy-living")));
        Assert.False(OverallPageLimit.IsExempt(At("/hangfires")));
    }

    // ---------------------------------------------------------------- D02-04: the lock itself

    private const string MarkOne = "0123456789abcdef0123456789abcdef";
    private const string MarkTwo = "fedcba9876543210fedcba9876543210";

    // 683 (D02-04), the owner 2026-12-01: five wrong passwords lock an account for 15 minutes, whoever typed them, so
    // anyone who knew a sign-in name could keep its holder out without end. A browser that has signed in to the
    // account before still gets its password checked; every other browser is locked out exactly as before.
    [Fact]
    public async Task During_a_lock_a_known_browsers_right_password_signs_in_and_the_lock_stays_for_everyone_else()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "patlee", "pat@lee.example.com");
        var account = new SignInAccount(SignInAccountKind.Adviser, agentId);
        var now = DateTime.UtcNow;
        await LockAsync(testDb, account, now);
        var before = await StateAsync(testDb, account);
        Assert.Equal(5, before.Count);
        Assert.NotNull(before.LockedUntil);
        Assert.NotNull(before.NoticeAt);

        // A stranger's browser with the RIGHT password: refused, as since 583.
        var stranger = await TryAsync(testDb, account, Lock583.Password, now, known: null);
        Assert.False(stranger.Succeeded);
        Assert.True(stranger.Locked);

        // A mark for some other account, or something that is no mark: the same.
        var other = new SignInAccount(SignInAccountKind.Adviser, agentId + 1000);
        foreach (var notAMark in new[]
        {
            new Dictionary<SignInAccount, string> { [other] = MarkOne },
            new Dictionary<SignInAccount, string> { [new SignInAccount(SignInAccountKind.TeamMember, agentId)] = MarkOne },
            new Dictionary<SignInAccount, string> { [account] = "" },
            new Dictionary<SignInAccount, string> { [account] = "not a mark; DROP" },
            new Dictionary<SignInAccount, string> { [account] = new string('a', 65) },
        })
        {
            var refused = await TryAsync(testDb, account, Lock583.Password, now, notAMark);
            Assert.False(refused.Succeeded);
            Assert.True(refused.Locked);
        }
        Assert.Empty(await KnownRowsAsync(testDb));
        Assert.Equal(before, await StateAsync(testDb, account));

        // The holder's own browser: the password is checked, and it is right. (Before: refused like the stranger.)
        var holder = await TryAsync(testDb, account, Lock583.Password, now, new Dictionary<SignInAccount, string> { [account] = MarkOne });
        Assert.True(holder.Succeeded);
        Assert.Equal(new[] { account }, holder.Matched.ToArray());
        Assert.Equal(new[] { account }, holder.SignedInThroughLock.ToArray());
        Assert.Empty(holder.LockedNow);
        Assert.Empty(holder.LockEndedNow);

        // The lock is left to run out: the stranger gets no fresh guesses from the holder's sign-in, and is still out.
        Assert.Equal(before, await StateAsync(testDb, account));
        Assert.Empty(await KnownRowsAsync(testDb));   // the mark's own count is forgotten with the right password
        var strangerAgain = await TryAsync(testDb, account, Lock583.Password, now.AddMinutes(1), known: null);
        Assert.False(strangerAgain.Succeeded);
        Assert.True(strangerAgain.Locked);

        // The log says the holder got in through the lock.
        var log = new RecordingLogger();
        SignInLockout.LogLocks(log, holder, SignInDoor.Portal, "198.51.100.7");
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning
            && l.Text.Contains("Signed in while the sign-in was locked, from a browser that had signed in to it before") && l.Text.Contains($"Adviser {agentId}"));
    }

    // 683 (D02-04): "a wrong password from a marked browser during a lock must not make things worse for anyone
    // else". It is counted against that browser's mark alone: five of its own, then its own 15 minutes.
    [Fact]
    public async Task A_known_browsers_wrong_passwords_use_its_own_five_tries_and_leave_the_account_exactly_as_it_was()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "patlee", "pat@lee.example.com");
        var account = new SignInAccount(SignInAccountKind.Adviser, agentId);
        var now = DateTime.UtcNow;
        await LockAsync(testDb, account, now, minutes: 60);   // the stranger keeps it locked for the whole test
        var before = await StateAsync(testDb, account);
        var mark = new Dictionary<SignInAccount, string> { [account] = MarkOne };

        // Four wrong passwords: each is CHECKED (so the answer is "wrong", not "locked"), and nobody is locked by it.
        for (var n = 1; n <= 4; n++)
        {
            var wrong = await TryAsync(testDb, account, $"wrong-{n}", now, mark);
            Assert.False(wrong.Succeeded);
            Assert.False(wrong.Locked);
            Assert.Empty(wrong.LockedNow);
            Assert.False(wrong.UnknownNameLockedNow);
        }
        // The fifth uses the mark up: now this browser reads the lock sentence too.
        var fifth = await TryAsync(testDb, account, "wrong-5", now, mark);
        Assert.False(fifth.Succeeded);
        Assert.True(fifth.Locked);
        Assert.Empty(fifth.LockedNow);   // no account was locked by it: no lock email, no "locked" log line
        // ...and for its 15 minutes even the right password is not checked from it.
        var sixth = await TryAsync(testDb, account, Lock583.Password, now.AddMinutes(1), mark);
        Assert.False(sixth.Succeeded);
        Assert.True(sixth.Locked);

        // The account: count, lock and lock notice exactly as they were before those six tries.
        Assert.Equal(before, await StateAsync(testDb, account));
        // The tries were counted where they belong: one row, under the mark's own name.
        var row = Assert.Single(await KnownRowsAsync(testDb));
        Assert.Equal(SignInLockout.KnownKeyPrefix + MarkOne, row.NameKey);
        Assert.Equal("known:" + MarkOne, row.NameKey);
        Assert.Equal(5, row.FailedSignInCount);
        Assert.NotNull(row.SignInLockedUntil);
        Assert.InRange(row.SignInLockedUntil!.Value, now.AddMinutes(14), now.AddMinutes(16));

        // Another browser of the holder's has tries of its own.
        var second = await TryAsync(testDb, account, Lock583.Password, now.AddMinutes(2), new Dictionary<SignInAccount, string> { [account] = MarkTwo });
        Assert.True(second.Succeeded);
        Assert.Equal(new[] { account }, second.SignedInThroughLock.ToArray());

        // After the mark's own 15 minutes it has a new run of five, while the account is still locked.
        var later = await TryAsync(testDb, account, Lock583.Password, now.AddMinutes(16), mark);
        Assert.True(later.Succeeded);
        Assert.Equal(new[] { account }, later.SignedInThroughLock.ToArray());
        Assert.Empty(await KnownRowsAsync(testDb));
        Assert.Equal(before, await StateAsync(testDb, account));
    }

    // 683 (D02-04): without a lock the mark changes nothing, and the rule holds for a team member's and a client's
    // sign-in as for the adviser's.
    [Fact]
    public async Task The_mark_matters_only_during_a_lock_and_works_for_team_members_and_clients_too()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "patlee", "pat@lee.example.com");
        var memberId = await Lock583.SeedTeamMemberAsync(testDb, agentId, "helper@example.com");
        var clientId = await Lock583.SeedClientAsync(testDb, agentId, "kim@example.com", Lock583.Password);
        var now = DateTime.UtcNow;

        // Not locked: a wrong password counts against the account as it always did, mark or no mark.
        var adviser = new SignInAccount(SignInAccountKind.Adviser, agentId);
        var mark = new Dictionary<SignInAccount, string> { [adviser] = MarkOne };
        var wrong = await TryAsync(testDb, adviser, "wrong", now, mark);
        Assert.False(wrong.Succeeded);
        Assert.False(wrong.Locked);
        Assert.Equal(1, (await StateAsync(testDb, adviser)).Count);
        var right = await TryAsync(testDb, adviser, Lock583.Password, now, mark);
        Assert.True(right.Succeeded);
        Assert.Empty(right.SignedInThroughLock);
        Assert.Equal(0, (await StateAsync(testDb, adviser)).Count);
        Assert.Empty(await KnownRowsAsync(testDb));

        foreach (var account in new[] { new SignInAccount(SignInAccountKind.TeamMember, memberId), new SignInAccount(SignInAccountKind.Client, clientId) })
        {
            await LockAsync(testDb, account, now);
            var before = await StateAsync(testDb, account);
            var locked = await TryAsync(testDb, account, Lock583.Password, now, known: null);
            Assert.False(locked.Succeeded);
            Assert.True(locked.Locked);
            var fromKnown = await TryAsync(testDb, account, Lock583.Password, now, new Dictionary<SignInAccount, string> { [account] = MarkTwo });
            Assert.True(fromKnown.Succeeded);
            Assert.Equal(new[] { account }, fromKnown.SignedInThroughLock.ToArray());
            Assert.Equal(before, await StateAsync(testDb, account));
        }
    }

    // ---------------------------------------------------------------- D02-04: the mark

    // 683 (D02-04): the mark is a cookie the app seals: for one account and one browser, 90 days, made under one
    // password. Anything else is no mark.
    [Fact]
    public void A_mark_is_good_for_its_own_account_and_password_for_ninety_days_and_nothing_else_is_a_mark()
    {
        Assert.Equal(TimeSpan.FromDays(90), KnownBrowsers.RememberFor);
        var keys = new EphemeralDataProtectionProvider();
        var adviser = new SignInAccount(SignInAccountKind.Adviser, 41);
        const string Hash = "the-password-hash-on-file";

        // A sign-in that worked sets it.
        var signIn = Request(keys);
        KnownBrowsers.Remember(signIn, adviser, Hash);
        var set = Assert.Single(SetCookies(signIn));
        var name = set.Name.ToString();
        var value = set.Value.ToString();
        Assert.Equal(KnownBrowsers.CookieName(adviser), name);
        Assert.StartsWith(KnownBrowsers.CookiePrefix, name);
        Assert.Equal(KnownBrowsers.CookiePrefix.Length + 12, name.Length);
        Assert.True(set.HttpOnly);
        Assert.True(set.Secure);
        Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Lax, set.SameSite);
        Assert.Equal("/", set.Path.ToString());
        Assert.NotNull(set.Expires);
        Assert.InRange(set.Expires!.Value, DateTimeOffset.UtcNow.AddDays(89), DateTimeOffset.UtcNow.AddDays(91));
        // It holds no secret in the clear: neither the account nor the password hash can be read from it.
        Assert.DoesNotContain(Hash, value);
        Assert.DoesNotContain("Adviser", value);

        // The next request from that browser carries it: this browser is known for that account.
        var id = KnownBrowsers.MarkId(Request(keys, $"{name}={value}"), adviser, Hash);
        Assert.NotNull(id);
        Assert.Equal(32, id!.Length);
        Assert.All(id, ch => Assert.True(char.IsAsciiLetterOrDigit(ch)));
        Assert.Equal(id, Assert.Single(KnownBrowsers.Marks(Request(keys, $"{name}={value}"), adviser, Hash)!).Value);

        // A changed password: a mark made under the earlier one is no mark.
        Assert.Null(KnownBrowsers.MarkId(Request(keys, $"{name}={value}"), adviser, "a-new-password-hash"));
        // Another account, even under that account's own cookie name: no mark for it.
        var colleague = new SignInAccount(SignInAccountKind.Adviser, 42);
        var sameIdOtherKind = new SignInAccount(SignInAccountKind.TeamMember, 41);
        Assert.NotEqual(KnownBrowsers.CookieName(adviser), KnownBrowsers.CookieName(colleague));
        Assert.NotEqual(KnownBrowsers.CookieName(adviser), KnownBrowsers.CookieName(sameIdOtherKind));
        Assert.Null(KnownBrowsers.MarkId(Request(keys, $"{name}={value}"), colleague, Hash));
        Assert.Null(KnownBrowsers.MarkId(Request(keys, $"{KnownBrowsers.CookieName(colleague)}={value}"), colleague, Hash));
        Assert.Null(KnownBrowsers.MarkId(Request(keys, $"{KnownBrowsers.CookieName(sameIdOtherKind)}={value}"), sameIdOtherKind, Hash));
        // A value someone altered or made up, an empty one, none at all.
        var altered = value[..20] + (value[20] == 'A' ? 'B' : 'A') + value[21..];
        Assert.Null(KnownBrowsers.MarkId(Request(keys, $"{name}={altered}"), adviser, Hash));
        Assert.Null(KnownBrowsers.MarkId(Request(keys, $"{name}=made-up"), adviser, Hash));
        Assert.Null(KnownBrowsers.MarkId(Request(keys, $"{name}="), adviser, Hash));
        Assert.Null(KnownBrowsers.MarkId(Request(keys), adviser, Hash));
        Assert.Null(KnownBrowsers.Marks(Request(keys), adviser, Hash));
        // Sealed by other keys (another server, or the key ring lost): an unknown browser, not an error.
        Assert.Null(KnownBrowsers.MarkId(Request(new EphemeralDataProtectionProvider(), $"{name}={value}"), adviser, Hash));
        // A request with no services (a controller under test): no mark is read and none is set.
        var bare = new DefaultHttpContext();
        bare.Request.Headers.Cookie = $"{name}={value}";
        Assert.Null(KnownBrowsers.MarkId(bare, adviser, Hash));
        KnownBrowsers.Remember(bare, adviser, Hash);
        Assert.Empty(SetCookies(bare));
        Assert.Null(KnownBrowsers.MarkId(null, adviser, Hash));

        // Past its end it is no mark (sealed here with the app's own purpose, as the app would have 91 days ago).
        string Sealed(DateTime ends, string markId = MarkOne, string kind = "Adviser", int accountId = 41) =>
            keys.CreateProtector(KnownBrowsers.Purpose).Protect(JsonSerializer.Serialize(new { K = kind, I = accountId, M = markId, P = TwoStepGate.Fingerprint(Hash), E = ends.Ticks }));
        Assert.Equal(MarkOne, KnownBrowsers.MarkId(Request(keys, $"{name}={Sealed(DateTime.UtcNow.AddDays(1))}"), adviser, Hash));
        Assert.Null(KnownBrowsers.MarkId(Request(keys, $"{name}={Sealed(DateTime.UtcNow.AddMinutes(-1))}"), adviser, Hash));
        Assert.Null(KnownBrowsers.MarkId(Request(keys, $"{name}={Sealed(DateTime.UtcNow.AddDays(1), markId: "short")}"), adviser, Hash));
        Assert.Null(KnownBrowsers.MarkId(Request(keys, $"{name}={Sealed(DateTime.UtcNow.AddDays(1), accountId: 42)}"), adviser, Hash));

        // The next sign-in from that browser renews the mark under the same id (the test below says why).
        var again = Request(keys, $"{name}={value}");
        KnownBrowsers.Remember(again, adviser, Hash);
        var renewed = Assert.Single(SetCookies(again));
        Assert.Equal(name, renewed.Name.ToString());
        Assert.Equal(id, KnownBrowsers.MarkId(Request(keys, $"{name}={renewed.Value}"), adviser, Hash));

        // Several accounts in one browser: each has its own mark, and only the good ones are handed on.
        var both = Request(keys, $"{name}={value}");
        var marks = KnownBrowsers.Marks(both, new[] { (adviser, (string?)Hash), (colleague, (string?)Hash) });
        Assert.Equal(new[] { adviser }, marks!.Keys.ToArray());
    }

    // 683 (D02-04, the review of batch 12): one browser, one count of tries. Every sign-in used to make a mark with a
    // NEW id while the earlier marks stayed good for their own 90 days, each counted apart: someone copying the
    // browser's cookies on several days held several allowances of five. A browser that carries a good mark now
    // keeps its id, and only the end date moves on.
    [Fact]
    public void A_browser_keeps_one_mark_id_however_often_it_signs_in_and_only_its_end_moves_on()
    {
        var keys = new EphemeralDataProtectionProvider();
        var adviser = new SignInAccount(SignInAccountKind.Adviser, 41);
        var name = KnownBrowsers.CookieName(adviser);
        const string Hash = "the-password-hash-on-file";
        // What a sealed mark says inside: its id and its end.
        (string Id, DateTime Ends) Inside(string value)
        {
            using var mark = JsonDocument.Parse(keys.CreateProtector(KnownBrowsers.Purpose).Unprotect(value));
            return (mark.RootElement.GetProperty("M").GetString()!, new DateTime(mark.RootElement.GetProperty("E").GetInt64(), DateTimeKind.Utc));
        }
        // A sign-in from a browser that sends `cookies`: the mark it is given.
        string SignIn(string? cookies, string passwordHash = Hash)
        {
            var http = Request(keys, cookies);
            KnownBrowsers.Remember(http, adviser, passwordHash);
            return Assert.Single(SetCookies(http)).Value.ToString();
        }

        // A browser with no mark: a new id, good for 90 days.
        var first = SignIn(null);
        var firstId = Inside(first).Id;
        Assert.Equal(32, firstId.Length);
        Assert.InRange(Inside(first).Ends, DateTime.UtcNow.AddDays(89), DateTime.UtcNow.AddDays(91));

        // It signs in again, carrying that mark: the SAME id. (Before: a new one each time.)
        var second = SignIn($"{name}={first}");
        Assert.Equal(firstId, Inside(second).Id);
        var third = SignIn($"{name}={second}");
        Assert.Equal(firstId, Inside(third).Id);
        Assert.NotEqual(first, third);   // sealed anew each time; what it says is the same id

        // A mark with ten days left (sealed here as the app would have, 80 days ago): the same id, and its end is
        // moved on to 90 days from now.
        var tenDaysLeft = keys.CreateProtector(KnownBrowsers.Purpose).Protect(JsonSerializer.Serialize(
            new { K = "Adviser", I = 41, M = MarkOne, P = TwoStepGate.Fingerprint(Hash), E = DateTime.UtcNow.AddDays(10).Ticks }));
        var renewed = SignIn($"{name}={tenDaysLeft}");
        Assert.Equal(MarkOne, Inside(renewed).Id);
        Assert.True(Inside(renewed).Ends > Inside(tenDaysLeft).Ends);
        Assert.InRange(Inside(renewed).Ends, DateTime.UtcNow.AddDays(89), DateTime.UtcNow.AddDays(91));

        // No good mark to renew, so a new id: another browser (no mark at all)...
        Assert.NotEqual(firstId, Inside(SignIn(null)).Id);
        // ...a mark made under an earlier password (a password change starts every browser anew)...
        var afterPasswordChange = SignIn($"{name}={third}", "a-new-password-hash");
        Assert.NotEqual(firstId, Inside(afterPasswordChange).Id);
        Assert.NotNull(KnownBrowsers.MarkId(Request(keys, $"{name}={afterPasswordChange}"), adviser, "a-new-password-hash"));
        // ...a mark past its end, a made-up one, or another account's.
        var ended = keys.CreateProtector(KnownBrowsers.Purpose).Protect(JsonSerializer.Serialize(
            new { K = "Adviser", I = 41, M = MarkOne, P = TwoStepGate.Fingerprint(Hash), E = DateTime.UtcNow.AddMinutes(-1).Ticks }));
        Assert.NotEqual(MarkOne, Inside(SignIn($"{name}={ended}")).Id);
        Assert.Equal(32, Inside(SignIn($"{name}=made-up")).Id.Length);
        var colleagues = keys.CreateProtector(KnownBrowsers.Purpose).Protect(JsonSerializer.Serialize(
            new { K = "Adviser", I = 42, M = MarkOne, P = TwoStepGate.Fingerprint(Hash), E = DateTime.UtcNow.AddDays(10).Ticks }));
        Assert.NotEqual(MarkOne, Inside(SignIn($"{name}={colleagues}")).Id);
    }

    // ---------------------------------------------------------------- D02-04: through the sign-in pages

    // 683 (D02-04): the adviser portal's own pages. A sign-in that works marks the browser; during a lock that
    // browser signs in and a stranger's does not; a wrong password from it reads "invalid", not "locked"; the mark
    // goes with the password it was made under. (Each refusal here takes 1.5 seconds on purpose: 583.)
    [Fact]
    public async Task The_portal_marks_a_browser_at_sign_in_and_lets_only_that_browser_in_during_a_lock()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "patlee", "pat@lee.example.com");
        var account = new SignInAccount(SignInAccountKind.Adviser, agentId);
        var keys = new EphemeralDataProtectionProvider();
        var mine = new MarkedBrowser(testDb, keys);

        Assert.IsType<RedirectResult>(await mine.AccountAsync(c => c.Login("patlee", Lock583.Password)));
        Assert.True(mine.Cookies.ContainsKey(KnownBrowsers.CookieName(account)));
        var firstId = await MarkOfAsync(mine, keys, testDb, account);
        Assert.NotNull(firstId);
        // A copy of that browser's cookies, as they are now (for the end of the test).
        var asItWas = new MarkedBrowser(testDb, keys);
        foreach (var cookie in mine.Cookies) asItWas.Cookies[cookie.Key] = cookie.Value;

        // Someone else's five wrong passwords lock the account.
        await LockAsync(testDb, account, DateTime.UtcNow);
        var before = await StateAsync(testDb, account);

        // A browser that never signed in, with the RIGHT password: locked out.
        var stranger = new MarkedBrowser(testDb, keys);
        Assert.Equal(SignInMessages.PortalLocked, Lock583.Error(await stranger.AccountAsync(c => c.Login("patlee", Lock583.Password))));
        Assert.Null(stranger.SignedIn);

        // The holder's browser, a wrong password first: it was checked, so the answer is the ordinary one.
        Assert.Equal("Invalid username or password.", Lock583.Error(await mine.AccountAsync(c => c.Login("patlee", "a-typo"))));
        Assert.Equal(before, await StateAsync(testDb, account));
        Assert.Empty(mine.LockNotices.Queued);

        // Then the right one: in, to the Dashboard, while the lock stays for everyone else.
        mine.SignOut();
        var signedIn = Assert.IsType<RedirectResult>(await mine.AccountAsync(c => c.Login("patlee", Lock583.Password)));
        Assert.Equal("/portal/Dashboard", signedIn.Url);
        Assert.NotNull(mine.SignedIn);
        Assert.Equal(before, await StateAsync(testDb, account));
        Assert.Contains(mine.Log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("Signed in while the sign-in was locked"));
        // The sign-in renewed this browser's mark; it did not make a second one (one browser, one count of tries).
        Assert.Equal(firstId, await MarkOfAsync(mine, keys, testDb, account));

        // Change Password from that browser, still during the lock: the current password is checked (it is a known
        // browser), the new one is saved, and the browser gets a new mark made under the new password.
        var oldMark = mine.Cookies[KnownBrowsers.CookieName(account)];
        Assert.IsType<RedirectResult>(await mine.AccountAsync(c => c.ChangePassword(Lock583.Password, "a-new-password-1", "a-new-password-1")));
        Assert.NotEqual(oldMark, mine.Cookies[KnownBrowsers.CookieName(account)]);
        var afterTheChange = await MarkOfAsync(mine, keys, testDb, account);
        Assert.NotNull(afterTheChange);
        Assert.NotEqual(firstId, afterTheChange);   // a new password starts every browser anew

        // Locked again by the stranger. A mark made under the OLD password is no mark: someone who signed in while
        // they knew the old password is a stranger again, even with the new password in hand.
        await LockAsync(testDb, account, DateTime.UtcNow);
        Assert.Equal(SignInMessages.PortalLocked, Lock583.Error(await asItWas.AccountAsync(c => c.Login("patlee", "a-new-password-1"))));
        // The browser that changed it is known under the new one.
        mine.SignOut();
        Assert.IsType<RedirectResult>(await mine.AccountAsync(c => c.Login("patlee", "a-new-password-1")));
        Assert.NotNull(mine.SignedIn);
        Assert.Equal(afterTheChange, await MarkOfAsync(mine, keys, testDb, account));
    }

    // 683 (D02-04): the client portal the same way, and two-step sign-in unchanged: with it on, the browser is marked
    // only once the code was right, never after the password alone.
    [Fact]
    public async Task A_clients_browser_is_marked_too_and_with_two_step_on_the_mark_comes_only_after_the_code()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var agentId = await Lock583.SeedAgentAsync(testDb, "patlee", "pat@lee.example.com");
        var clientId = await Lock583.SeedClientAsync(testDb, agentId, "kim@example.com", Lock583.Password);
        var client = new SignInAccount(SignInAccountKind.Client, clientId);
        var keys = new EphemeralDataProtectionProvider();

        // The client signs in: their browser is marked for their portal sign-in.
        var kim = new MarkedBrowser(testDb, keys);
        Assert.IsType<RedirectToActionResult>(await kim.ClientAsync(c => c.Login("kim@example.com", Lock583.Password)));
        Assert.True(kim.Cookies.ContainsKey(KnownBrowsers.CookieName(client)));
        // Locked by someone guessing at their email.
        await LockAsync(testDb, client, DateTime.UtcNow);
        var before = await StateAsync(testDb, client);
        var stranger = new MarkedBrowser(testDb, keys);
        Assert.Equal(SignInMessages.ClientPortalLocked, Lock583.Error(await stranger.ClientAsync(c => c.Login("kim@example.com", Lock583.Password))));
        kim.SignOut();
        Assert.IsType<RedirectToActionResult>(await kim.ClientAsync(c => c.Login("kim@example.com", Lock583.Password)));
        Assert.NotNull(kim.SignedIn);
        Assert.Equal(before, await StateAsync(testDb, client));

        // The adviser has two-step sign-in on (codes by email).
        await TwoStep593.TurnOnEmailAsync(testDb, agentId);
        var adviser = new SignInAccount(SignInAccountKind.Adviser, agentId);
        var pat = new MarkedBrowser(testDb, keys);
        var toTheCodePage = Assert.IsType<RedirectResult>(await pat.AccountAsync(c => c.Login("patlee", Lock583.Password)));
        Assert.Equal(TwoStepGate.VerifyPath, toTheCodePage.Url);
        // The password alone: signed in to nothing, and no mark.
        Assert.Null(pat.SignedIn);
        Assert.False(pat.Cookies.ContainsKey(KnownBrowsers.CookieName(adviser)));
        // The emailed code: signed in, and now the browser is known.
        var code = pat.Notices.Codes.Last(c => !c.ForSetup).Code;
        Assert.IsType<RedirectResult>(await pat.TwoStepAsync(c => c.Verify(code)));
        Assert.NotNull(pat.SignedIn);
        Assert.True(pat.Cookies.ContainsKey(KnownBrowsers.CookieName(adviser)));
    }

    // ---------------------------------------------------------------- harness: the lock

    private sealed record LockState(int Count, DateTime? LockedUntil, DateTime? NoticeAt);

    // What the account's own row says: the count, the lock and when the lock email last went.
    private static async Task<LockState> StateAsync(TestDatabase testDb, SignInAccount account)
    {
        await using var db = testDb.CreateContext();
        switch (account.Kind)
        {
            case SignInAccountKind.TeamMember:
                var member = await db.TeamMembers.AsNoTracking().SingleAsync(t => t.Id == account.Id);
                return new LockState(member.FailedSignInCount, member.SignInLockedUntil, member.SignInLockNoticeAt);
            case SignInAccountKind.Client:
                var client = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == account.Id);
                return new LockState(client.FailedSignInCount, client.SignInLockedUntil, client.SignInLockNoticeAt);
            default:
                var agent = await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == account.Id);
                return new LockState(agent.FailedSignInCount, agent.SignInLockedUntil, agent.SignInLockNoticeAt);
        }
    }

    // The state five wrong passwords leave: the count at five, the lock in force, and the lock email claimed.
    private static async Task LockAsync(TestDatabase testDb, SignInAccount account, DateTime now, int minutes = 15)
    {
        var table = account.Kind switch
        {
            SignInAccountKind.TeamMember => "TeamMembers",
            SignInAccountKind.Client => "Clients",
            _ => "AgentUsers"
        };
        await Lock583.SetLockAsync(testDb, table, account.Id, SignInLockout.WrongPasswordsBeforeLock, now.AddMinutes(minutes));
        await using var db = testDb.CreateContext();
        await SignInLockout.ClaimNoticeAsync(db, account, now);
    }

    // One password check as the sign-in pages make it. The password "is right" when it is Lock583.Password.
    private static async Task<SignInAttempt> TryAsync(TestDatabase testDb, SignInAccount account, string typed, DateTime now,
        IReadOnlyDictionary<SignInAccount, string>? known)
    {
        await using var db = testDb.CreateContext();
        var door = account.Kind == SignInAccountKind.Client ? SignInDoor.ClientPortal : SignInDoor.Portal;
        return await SignInLockout.TryAsync(db, door, "the-name-typed",
            new[] { new SignInCandidate(account, () => typed == Lock583.Password) }, now, known);
    }

    private static async Task<List<SignInNameLock>> KnownRowsAsync(TestDatabase testDb)
    {
        await using var db = testDb.CreateContext();
        return await db.SignInNameLocks.AsNoTracking().Where(n => n.NameKey.StartsWith("known:")).ToListAsync();
    }

    // ---------------------------------------------------------------- harness: the mark

    private static DefaultHttpContext Request(IDataProtectionProvider keys, string? cookie = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(keys);
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        if (cookie != null) http.Request.Headers.Cookie = cookie;
        return http;
    }

    // The id of the mark a browser holds for an adviser's account, read as the app reads it (under the password the
    // account has now); null when it holds none that is good.
    private static async Task<string?> MarkOfAsync(MarkedBrowser browser, IDataProtectionProvider keys, TestDatabase testDb, SignInAccount adviser)
    {
        await using var db = testDb.CreateContext();
        var passwordHash = (await db.AgentUsers.AsNoTracking().SingleAsync(a => a.Id == adviser.Id)).PasswordHash;
        var name = KnownBrowsers.CookieName(adviser);
        return browser.Cookies.TryGetValue(name, out var value) ? KnownBrowsers.MarkId(Request(keys, $"{name}={value}"), adviser, passwordHash) : null;
    }

    private static IList<SetCookieHeaderValue> SetCookies(HttpContext http) =>
        SetCookieHeaderValue.ParseList(http.Response.Headers.SetCookie.Select(v => v ?? string.Empty).ToList());

    // A browser at the sign-in pages: its cookies go from one request to the next (as TwoStepBrowser's do), and the
    // server it talks to has Data Protection among its services, as the app does, so KnownBrowsers can seal and read
    // its mark. Every browser of one test is given the same keys: they are the one server's.
    private sealed class MarkedBrowser
    {
        private readonly TestDatabase _db;
        private readonly IDataProtectionProvider _keys;
        public Dictionary<string, string> Cookies { get; } = new(StringComparer.Ordinal);
        public ClaimsPrincipal? SignedIn { get; private set; }
        public RecordingTwoStepNotices Notices { get; } = new();
        public RecordingLockNotices LockNotices { get; } = new();
        public RecordingLogger Log { get; } = new();

        public MarkedBrowser(TestDatabase db, IDataProtectionProvider keys)
        {
            _db = db;
            _keys = keys;
        }

        public void SignOut() => SignedIn = null;

        private TwoStepGate Gate(IPRODbContext db) => new(db, _keys, Notices, LockNotices, Log.For<TwoStepGate>());

        public Task<IActionResult> AccountAsync(Func<AccountController, Task<IActionResult>> act) =>
            RunAsync(db => new AccountController(new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()), null!, new UnitOfWork(db), null!, db,
                null!, null!, Log.For<AccountController>(), Lock583.Config, null!, new PasswordHasher<TeamMember>(), LockNotices, Gate(db)), act);

        public Task<IActionResult> TwoStepAsync(Func<TwoStepController, Task<IActionResult>> act) =>
            RunAsync(db => new TwoStepController(db, new AgentService(new UnitOfWork(db), new PasswordHasher<AgentUser>()), Gate(db), Notices, LockNotices,
                new PasswordHasher<TeamMember>(), Log.For<TwoStepController>()), act);

        public Task<IActionResult> ClientAsync(Func<ClientPortalAccountController, Task<IActionResult>> act) =>
            RunAsync(db => new ClientPortalAccountController(db, new PasswordHasher<Client>(), LockNotices, Log.For<ClientPortalAccountController>()), act);

        private async Task<IActionResult> RunAsync<T>(Func<IPRODbContext, T> make, Func<T, Task<IActionResult>> act) where T : Controller
        {
            await using var db = _db.CreateContext();
            var controller = make(db);
            var services = new ServiceCollection();
            services.AddSingleton<IAuthenticationService>(new Recorder(this));
            services.AddSingleton(_keys);
            var http = new DefaultHttpContext
            {
                RequestServices = services.BuildServiceProvider(),
                User = SignedIn ?? new ClaimsPrincipal(new ClaimsIdentity())
            };
            http.Connection.RemoteIpAddress = IPAddress.Parse("198.51.100.12");
            if (Cookies.Count > 0) http.Request.Headers.Cookie = string.Join("; ", Cookies.Select(c => $"{c.Key}={c.Value}"));
            controller.ControllerContext = new ControllerContext { HttpContext = http };
            controller.TempData = new TempDataDictionary(http, new NoTempData());
            controller.Url = new TwoStepBrowser.LocalUrls();
            var result = await act(controller);
            foreach (var header in SetCookies(http))
            {
                var name = header.Name.ToString();
                if (header.Expires is { } expires && expires < DateTimeOffset.UtcNow) Cookies.Remove(name);
                else Cookies[name] = header.Value.ToString();
            }
            return result;
        }

        private sealed class Recorder : IAuthenticationService
        {
            private readonly MarkedBrowser _browser;
            public Recorder(MarkedBrowser browser) => _browser = browser;
            public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => Task.FromResult(AuthenticateResult.NoResult());
            public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
            public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
            public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties)
            {
                _browser.SignedIn = principal;
                return Task.CompletedTask;
            }
            public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties)
            {
                _browser.SignedIn = null;
                return Task.CompletedTask;
            }
        }

        private sealed class NoTempData : ITempDataProvider
        {
            public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
            public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
        }
    }

    // ---------------------------------------------------------------- harness: the server for W10-05

    public sealed record Reply(HttpStatusCode Status, string Body, string ContentType, string CacheControl, int? RetryAfterSeconds);

    public sealed class PageLimitHost : IAsyncLifetime
    {
        private WebApplication? _app;
        private HttpClient _client = null!;

        public IServiceProvider Services => _app!.Services;

        public async Task InitializeAsync()
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                ApplicationName = "IPRO.Web",
                ContentRootPath = Path.Combine(Lock583.RepoRoot(), "src", "IPRO.Web"),
                EnvironmentName = "Production"
            });
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            WebLimits.AddEndpointRateLimits(builder.Services);
            // The portal's two sessions, under the names Program.cs gives them.
            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddCookie()
                .AddCookie(OverallPageLimit.ClientPortalScheme, o => o.Cookie.Name = "IPRO.ClientPortal");
            builder.Services.AddControllersWithViews().AddApplicationPart(typeof(PublicWebsiteController).Assembly);
            // Keys that live as long as this server (nothing is written to the PC's own key folder).
            builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());

            var app = builder.Build();
            app.Use((context, next) =>
            {
                if (IPAddress.TryParse(context.Request.Headers["X-Test-Visitor"].ToString(), out var visitor))
                    context.Connection.RemoteIpAddress = visitor;
                return next(context);
            });
            // Program.cs's order: files first, then routing, the per-action limiter, the overall limit.
            app.UseStaticFiles();
            app.UseRouting();
            app.UseRateLimiter();
            app.UseOverallPageLimit();
            app.Use((HttpContext context, RequestDelegate _) =>
            {
                var endpoint = context.GetEndpoint();
                context.Response.StatusCode = endpoint == null ? StatusCodes.Status404NotFound : StatusCodes.Status200OK;
                return context.Response.WriteAsync(endpoint?.DisplayName ?? "no action");
            });
            app.MapControllerRoute("portal", "portal/{controller=Dashboard}/{action=Index}/{id?}");
            app.MapControllerRoute("default", "{controller=Home}/{action=Index}/{id?}");
            await app.StartAsync();
            _app = app;
            _client = new HttpClient(new SocketsHttpHandler { UseCookies = false }) { BaseAddress = new Uri(app.Urls.First()) };
        }

        public async Task DisposeAsync()
        {
            _client?.Dispose();
            if (_app != null) await _app.DisposeAsync();
        }

        public string PortalCookieName => CookieOptionsOf(CookieAuthenticationDefaults.AuthenticationScheme).Cookie.Name!;

        // A session cookie as the app seals one: "name=value", for the Cookie header.
        public string PortalCookie(params Claim[] claims) => PortalCookie(DateTimeOffset.UtcNow.AddHours(8), claims);
        public string PortalCookie(DateTimeOffset ends, params Claim[] claims) => SealCookie(CookieAuthenticationDefaults.AuthenticationScheme, ends, claims);
        public string ClientCookie(params Claim[] claims) => ClientCookie(DateTimeOffset.UtcNow.AddHours(8), claims);
        public string ClientCookie(DateTimeOffset ends, params Claim[] claims) => SealCookie(OverallPageLimit.ClientPortalScheme, ends, claims);

        private CookieAuthenticationOptions CookieOptionsOf(string scheme) =>
            Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);

        private string SealCookie(string scheme, DateTimeOffset ends, Claim[] claims)
        {
            var options = CookieOptionsOf(scheme);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(claims, scheme)),
                new AuthenticationProperties { IssuedUtc = ends.AddHours(-8), ExpiresUtc = ends }, scheme);
            return $"{options.Cookie.Name}={options.TicketDataFormat.Protect(ticket)}";
        }

        public async Task<string> ReachedAsync(HttpMethod method, string path, string visitor, string? cookie = null)
        {
            var answer = await SendAsync(method, path, visitor, cookie);
            Assert.True(answer.Status == HttpStatusCode.OK, $"{method} {path} from {visitor}: {(int)answer.Status} {answer.Body}");
            return answer.Body;
        }

        public async Task<Reply> SendAsync(HttpMethod method, string path, string visitor, string? cookie = null, string? userAgent = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(_client.BaseAddress!, path));
            request.Headers.TryAddWithoutValidation("X-Test-Visitor", visitor);
            if (cookie != null) request.Headers.TryAddWithoutValidation("Cookie", cookie);
            if (userAgent != null) request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            // A fresh connection per request, as RateLimitByAction582Tests sends them (a POST on a pooled connection
            // the loopback server has just closed is never retried).
            request.Headers.ConnectionClose = true;
            if (method != HttpMethod.Get) request.Content = new FormUrlEncodedContent(Array.Empty<KeyValuePair<string, string>>());
            using var response = await _client.SendAsync(request);
            var retryAfter = response.Headers.TryGetValues("Retry-After", out var values) && int.TryParse(values.FirstOrDefault(), out var seconds) ? seconds : (int?)null;
            return new Reply(response.StatusCode, await response.Content.ReadAsStringAsync(),
                response.Content.Headers.ContentType?.ToString() ?? string.Empty,
                response.Headers.CacheControl?.ToString() ?? string.Empty,
                retryAfter);
        }
    }
}
