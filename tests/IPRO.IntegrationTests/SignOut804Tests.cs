using System;
using System.Linq;
using System.Threading.Tasks;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace IPRO.IntegrationTests;

// TODO 804 (the attack-style tests of 2026-12-25 and 12-26, the owner: "Build the fix batch"):
//   PT2-1  signing out ends the session on the server: a cookie copied before sign-out is refused after it;
//   PT1-1  an adviser's upload keeps the bare file name, whatever folder part was sent with it;
//   PT1-2  deleting a saved list says "deleted" only when one was;
//   PT1-3  the apps do not name their web server in a header.
public class SignOut804Tests
{
    [Fact]
    public async Task A_signed_out_session_is_ended_and_no_other_is()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var mine = EndedSessions.NewId();
        var other = EndedSessions.NewId();
        Assert.NotEqual(mine, other);
        Assert.Equal(32, mine.Length);

        await using (var db = testDb.CreateContext())
        {
            Assert.False(await EndedSessions.IsEndedAsync(db, mine));
            await EndedSessions.EndAsync(db, mine, DateTime.UtcNow);
            await EndedSessions.EndAsync(db, mine, DateTime.UtcNow);   // signing out twice is not an error
            Assert.True(await EndedSessions.IsEndedAsync(db, mine));
            Assert.False(await EndedSessions.IsEndedAsync(db, other));
            // A session from before 804 carries no id: nothing to end, nothing found.
            await EndedSessions.EndAsync(db, null, DateTime.UtcNow);
            await EndedSessions.EndAsync(db, string.Empty, DateTime.UtcNow);
            Assert.False(await EndedSessions.IsEndedAsync(db, null));
            Assert.False(await EndedSessions.IsEndedAsync(db, string.Empty));
        }

        await using (var db = testDb.CreateContext())
        {
            var row = await db.EndedSessions.AsNoTracking().SingleAsync();
            Assert.Equal(EndedSessions.Key(mine), row.SessionKey);
            Assert.DoesNotContain(mine, row.SessionKey);                 // the id itself is not kept
            Assert.Equal(64, row.SessionKey.Length);
            Assert.InRange(row.EndsAt, DateTime.UtcNow.AddDays(7), DateTime.UtcNow.AddDays(9));
        }
    }

    [Fact]
    public async Task A_row_is_forgotten_once_no_cookie_of_that_session_can_be_alive()
    {
        Assert.True(EndedSessions.KeptFor > PortalSignIn.RememberedLimit);   // longer than the longest session
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        var old = EndedSessions.NewId();
        await using (var db = testDb.CreateContext())
        {
            await EndedSessions.EndAsync(db, old, DateTime.UtcNow - EndedSessions.KeptFor - TimeSpan.FromHours(1));
            Assert.True(await EndedSessions.IsEndedAsync(db, old));
            await EndedSessions.EndAsync(db, EndedSessions.NewId(), DateTime.UtcNow);   // the next sign-out clears it
            Assert.False(await EndedSessions.IsEndedAsync(db, old));
            Assert.Equal(1, await db.EndedSessions.CountAsync());
        }
    }

    [Fact]
    public async Task The_startup_step_makes_the_table_and_both_apps_run_it()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using (var db = testDb.CreateContext())
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE `EndedSessions`");
            Assert.False(await StartupSchemaRepair.EndedSessionsTableExistsAsync(db));
            await StartupSchemaRepair.EnsureEndedSessionsSchemaAsync(db);
            await StartupSchemaRepair.EnsureEndedSessionsSchemaAsync(db);   // and again: nothing to do
            Assert.True(await StartupSchemaRepair.EndedSessionsTableExistsAsync(db));
            await EndedSessions.EndAsync(db, EndedSessions.NewId(), DateTime.UtcNow);
        }
        foreach (var program in new[] { @"src\IPRO.Web\Program.cs", @"src\IPRO.Admin\Program.cs" })
            Assert.Contains("StartupSchemaRepair.EnsureEndedSessionsSchemaAsync(db)", Lock583.Read(program));
        // The portal does not start without the table: every signed-in request reads it.
        Assert.Contains("!await StartupSchemaRepair.EndedSessionsTableExistsAsync(db)", Lock583.Read(@"src\IPRO.Web\Program.cs"));
    }

    [Fact]
    public void Every_session_carries_an_id_and_both_sign_outs_end_it_before_the_cookie_is_dropped()
    {
        var signIn = Lock583.Read(@"src\IPRO.Web\Infrastructure\PortalSignIn.cs");
        Assert.Contains("yield return new Claim(IPRO.DataAccess.EndedSessions.ClaimType, sessionId);", signIn);
        // A cookie made again for the same open session keeps the id, or saving the profile would un-end nothing
        // but would leave the copied cookie's id different from the one signed out later.
        Assert.Contains("if (open.FindFirstValue(IPRO.DataAccess.EndedSessions.ClaimType) is { Length: > 0 } openId) sessionId = openId;", signIn);

        var client = Lock583.Read(@"src\IPRO.Web\Controllers\ClientPortalAccountController.cs");
        Assert.Contains("new(IPRO.DataAccess.EndedSessions.ClaimType, IPRO.DataAccess.EndedSessions.NewId())", client);

        const string end = "await IPRO.DataAccess.EndedSessions.EndAsync(_db, User.FindFirstValue(IPRO.DataAccess.EndedSessions.ClaimType), DateTime.UtcNow);";
        var adviser = Lock583.Read(@"src\IPRO.Web\Controllers\AccountController.cs");
        Assert.True(adviser.IndexOf(end, StringComparison.Ordinal) > 0);
        Assert.True(adviser.IndexOf(end, StringComparison.Ordinal) < adviser.IndexOf("await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);\r\n        return RedirectToAction(\"Login\");".Replace("\r\n", adviser.Contains("\r\n") ? "\r\n" : "\n"), StringComparison.Ordinal));
        Assert.True(client.IndexOf(end, StringComparison.Ordinal) > 0);
        Assert.True(client.IndexOf(end, StringComparison.Ordinal) < client.IndexOf("await HttpContext.SignOutAsync(\"ClientPortal\");", StringComparison.Ordinal));

        // Both revalidators refuse an ended session before anything else is read about the account.
        foreach (var file in new[] { @"src\IPRO.Web\Infrastructure\AgentCookieRevalidator.cs", @"src\IPRO.Web\Infrastructure\ClientPortalCookieRevalidator.cs" })
            Assert.Contains("if (await EndedSessions.IsEndedAsync(db, context.Principal?.FindFirstValue(EndedSessions.ClaimType)))", Lock583.Read(file));
    }

    [Theory]
    [InlineData(@"..\..\up.txt", "up.txt")]
    [InlineData(@"C:\Users\me\Documents\tax 2026.pdf", "tax 2026.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData(@"a/b\c.txt", "c.txt")]
    [InlineData("  plain.txt  ", "plain.txt")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void An_upload_keeps_the_bare_file_name(string? sent, string kept)
    {
        Assert.Equal(kept, KeptFileName.Bare(sent));
    }

    [Fact]
    public void The_adviser_upload_screens_use_the_bare_name_and_nothing_names_the_web_server()
    {
        foreach (var file in new[] { @"src\IPRO.Web\Controllers\ClientsController.cs", @"src\IPRO.Web\Controllers\DocumentsController.cs" })
        {
            var source = Lock583.Read(file);
            Assert.Contains("KeptFileName.Clip(IPRO.Web.Infrastructure.KeptFileName.Bare(file.FileName))", source);
            Assert.DoesNotContain("KeptFileName.Clip(Path.GetFileName(file.FileName))", source);
        }
        foreach (var program in new[] { @"src\IPRO.Web\Program.cs", @"src\IPRO.Admin\Program.cs" })
            Assert.Contains("builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);", Lock583.Read(program));

        var lists = Lock583.Read(@"src\IPRO.Web\Controllers\DocumentRequestsController.cs");
        Assert.Contains("if (deleted > 0) TempData[\"Success\"] = \"Saved list deleted.\";", lists);
        Assert.Contains("That saved list was not found.", lists);
    }
}
