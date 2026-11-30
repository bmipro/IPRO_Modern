using System;
using System.Collections.Generic;
using System.Data.Common;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// 683, the whole-code audit of 2026-11-26: a ninth batch (the owner, 2026-11-30: "go ahead with 690 but can you add
// anything else"), each finding second-checked against the code first. The tests that need a class's own set-up
// live in that class (InvoiceReminders523Tests, AuditSix632Tests, GoogleCalendarTime601Tests,
// PollsStorageNightJobs668Tests, ECardCollection546Tests, DripRecoveryTests, SignUpNames620Tests,
// AuditBatch1678Tests); the ones that stand alone are here.
//   W05-10, A03-04, D03-03  a design or template key may be 80 characters; the columns storing it held 40 and 60
//   D02-06   a right password whose hash is due for renewal was treated as wrong
//   U01-02   the domain probe read a whole page of any size into memory
//   W05-11   "Select all" over about a thousand clients was answered 400
//   D01-09   a restore the database had rolled back was reported as done
//   W05-14   the SendGrid webhook read 30 MB before its first check
//   W08-08   Move up / Move down did nothing once two rows shared a position
//   W07-01   the blog's links lost the page they were on
//   W07-08, U01-07  a free address could be www, app, support...
public class NinthBatch683Tests
{
    // ---------------------------------------------------------------- W05-10, A03-04, D03-03

    [Fact]
    public async Task The_columns_that_store_a_design_or_template_key_hold_the_eighty_characters_a_key_may_have()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        // As production has had them since the tables were made: 40 and 60.
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE `ECards` MODIFY COLUMN `Occasion` varchar(40) CHARACTER SET utf8mb4 NOT NULL DEFAULT 'Birthday'");
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE `ELetters` MODIFY COLUMN `TemplateKey` varchar(60) CHARACTER SET utf8mb4 NOT NULL DEFAULT ''");
        Assert.Equal(40, await LengthAsync(db, "ECards", "Occasion"));
        Assert.Equal(60, await LengthAsync(db, "ELetters", "TemplateKey"));

        await StartupSchemaRepair.EnsureECardSchemaAsync(db);
        await StartupSchemaRepair.EnsureELetterSchemaAsync(db);
        Assert.Equal(StartupSchemaRepair.KeyLength, await LengthAsync(db, "ECards", "Occasion"));
        Assert.Equal(StartupSchemaRepair.KeyLength, await LengthAsync(db, "ELetters", "TemplateKey"));
        Assert.Equal(80, StartupSchemaRepair.KeyLength);

        // A second start finds them wide and changes nothing; a text column and a missing one are left alone.
        await StartupSchemaRepair.EnsureECardSchemaAsync(db);
        await StartupSchemaRepair.EnsureELetterSchemaAsync(db);
        Assert.False(await StartupSchemaRepair.WidenVarcharAsync(db, "ECards", "Occasion", 80, "THIS IS NOT SQL AND MUST NOT RUN"));
        Assert.False(await StartupSchemaRepair.WidenVarcharAsync(db, "ELetters", "Body", 80, "THIS IS NOT SQL AND MUST NOT RUN"));
        Assert.False(await StartupSchemaRepair.WidenVarcharAsync(db, "ECards", "NoSuchColumn", 80, "THIS IS NOT SQL AND MUST NOT RUN"));
        Assert.Equal(80, await LengthAsync(db, "ECards", "Occasion"));

        // The key is cut at the same number where SuperAdmin makes it, and the model says so for a new database.
        Assert.Contains("return slug.Length > 80 ? slug[..80] : slug;", Read(@"src\IPRO.Admin\Controllers\ECardDesignsController.cs"));
        Assert.Contains("return slug.Length > 80 ? slug[..80] : slug;", Read(@"src\IPRO.Admin\Controllers\ELetterTemplatesController.cs"));
        Assert.Equal(80, db.Model.FindEntityType(typeof(ECard))!.FindProperty(nameof(ECard.Occasion))!.GetMaxLength());
        Assert.Equal(80, db.Model.FindEntityType(typeof(ELetter))!.FindProperty(nameof(ELetter.TemplateKey))!.GetMaxLength());
    }

    // ---------------------------------------------------------------- D02-06

    [Fact]
    public async Task A_right_password_whose_hash_is_due_for_renewal_is_a_right_password()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        // A hash made with fewer rounds than today's: the framework answers "right, and worth renewing".
        var older = new PasswordHasher<AgentUser>(Options.Create(new PasswordHasherOptions { IterationCount = 10_000 }));
        var user = new AgentUser { UserName = "renewal", Email = "renewal@example.test" };
        user.PasswordHash = older.HashPassword(user, "A right password 2026");
        var today = new PasswordHasher<AgentUser>();
        Assert.Equal(PasswordVerificationResult.SuccessRehashNeeded, today.VerifyHashedPassword(user, user.PasswordHash, "A right password 2026"));

        var agents = new AgentService(new UnitOfWork(db), today);
        Assert.True(agents.PasswordMatches(user, "A right password 2026"));
        Assert.False(agents.PasswordMatches(user, "A wrong password 2026"));
        Assert.False(agents.PasswordMatches(user, ""));

        // The same answer is taken as right at the other two doors; none of the three asks for Success alone.
        foreach (var file in new[]
                 {
                     @"src\IPRO.Business\Services\AgentService.cs",
                     @"src\IPRO.Admin\Controllers\AdminController.cs",
                     @"src\IPRO.Web\Controllers\ClientPortalAccountController.cs",
                 })
        {
            var src = Read(file);
            Assert.Contains("!= PasswordVerificationResult.Failed", src);
            Assert.DoesNotContain("== PasswordVerificationResult.Success", src);
        }
    }

    // ---------------------------------------------------------------- U01-02

    [Fact]
    public async Task The_domain_probe_reads_the_head_of_a_page_and_no_more()
    {
        // A page that never ends: the read stops at the limit.
        var endless = new EndlessStream();
        var head = await DomainCheckService.ReadHeadAsync(endless, DomainCheckService.ProbeMostBytes, CancellationToken.None);
        Assert.Equal(64 * 1024, DomainCheckService.ProbeMostBytes);
        Assert.Equal(DomainCheckService.ProbeMostBytes, head.Length);
        Assert.True(endless.Served <= DomainCheckService.ProbeMostBytes, $"{endless.Served} bytes were taken from the page");

        // A short page is read whole, and what the probe looks for is found in it.
        var page = "<html><body><h1>404 Web Site not found.</h1></body></html>";
        using var small = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(page));
        Assert.Equal(page, await DomainCheckService.ReadHeadAsync(small, DomainCheckService.ProbeMostBytes, CancellationToken.None));

        // And a page that stops answering is given up on.
        using var gaveUp = new CancellationTokenSource();
        gaveUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DomainCheckService.ReadHeadAsync(new EndlessStream(), 1024, gaveUp.Token));

        var src = Read(@"src\IPRO.Utility\DomainCheckService.cs");
        var probe = src[src.IndexOf("A5-M-SSRF: the factory client follows redirects", StringComparison.Ordinal)..];
        probe = probe[..probe.IndexOf("Custom domain has not been configured inside Azure", StringComparison.Ordinal)];
        Assert.Contains("HttpCompletionOption.ResponseHeadersRead, probeTime.Token)", probe);
        Assert.Contains("probeTime.CancelAfter(TimeSpan.FromSeconds(10));", probe);
        Assert.Contains("await ReadHeadAsync(page, ProbeMostBytes, probeTime.Token)", probe);
        Assert.DoesNotContain("ReadAsStringAsync", probe);
    }

    // ---------------------------------------------------------------- W05-11

    [Fact]
    public void Select_all_on_a_long_client_list_fits_in_the_card_and_letter_forms()
    {
        Assert.Equal(20_000, SendForms.MostFormValues);
        foreach (var controller in new[] { typeof(ECardsController), typeof(ELettersController) })
        {
            var post = controller.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Single(m => m.Name == "Create" && m.GetCustomAttribute<HttpPostAttribute>() != null);
            Assert.Contains(post.GetParameters(), p => p.Name == "clientIds" && p.ParameterType == typeof(int[]));
            var limits = post.GetCustomAttribute<RequestFormLimitsAttribute>();
            Assert.NotNull(limits);
            Assert.Equal(SendForms.MostFormValues, limits!.ValueCountLimit);
            Assert.NotNull(post.GetCustomAttribute<ValidateAntiForgeryTokenAttribute>());
        }
    }

    // ---------------------------------------------------------------- D01-09

    [Fact]
    public async Task A_restore_the_database_undid_is_not_taken_for_one_refused_row()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var holder = testDb.CreateContext();
        await using var waiter = testDb.CreateContext();
        await holder.Database.ExecuteSqlRawAsync("CREATE TABLE `LockProbe683` (`Id` int NOT NULL PRIMARY KEY, `V` int NOT NULL)");
        await holder.Database.ExecuteSqlRawAsync("INSERT INTO `LockProbe683` (`Id`, `V`) VALUES (1, 0)");

        // A value already taken: this one row is refused, the restore goes on (as before).
        var duplicate = await Assert.ThrowsAnyAsync<DbException>(() => waiter.Database.ExecuteSqlRawAsync("INSERT INTO `LockProbe683` (`Id`, `V`) VALUES (1, 0)"));
        Assert.False(ClientRecycleBin.UndoesTheRestore(duplicate));

        // A lock that does not come free: not one row's refusal. The restore ends and says so.
        await using (var held = await holder.Database.BeginTransactionAsync())
        {
            await holder.Database.ExecuteSqlRawAsync("UPDATE `LockProbe683` SET `V` = 1 WHERE `Id` = 1");
            await waiter.Database.OpenConnectionAsync();
            await waiter.Database.ExecuteSqlRawAsync("SET SESSION innodb_lock_wait_timeout = 1");
            var waited = await Assert.ThrowsAnyAsync<DbException>(() => waiter.Database.ExecuteSqlRawAsync("UPDATE `LockProbe683` SET `V` = 2 WHERE `Id` = 1"));
            Assert.True(ClientRecycleBin.UndoesTheRestore(waited), waited.Message);
            await held.RollbackAsync();
        }

        var bin = Read(@"src\IPRO.DataAccess\ClientRecycleBin.cs");
        Assert.Contains("catch (DbException ex) when (!UndoesTheRestore(ex))", bin);
        Assert.Contains("MySqlConnector.MySqlErrorCode.LockDeadlock or MySqlConnector.MySqlErrorCode.LockWaitTimeout", bin);
        var controller = Read(@"src\IPRO.Web\Controllers\ClientsController.cs");
        var restore = controller[controller.IndexOf("public async Task<IActionResult> Restore(int id)", StringComparison.Ordinal)..];
        restore = restore[..restore.IndexOf("public async Task<IActionResult> AddComment(", StringComparison.Ordinal)];
        Assert.Contains("catch (System.Data.Common.DbException ex)", restore);
        Assert.Contains("was not restored: the database was busy. Nothing was changed. Please try again.", restore);
        Assert.Contains("return RedirectToAction(nameof(RecycleBin));", restore);
    }

    // ---------------------------------------------------------------- W05-14

    [Fact]
    public void The_sendgrid_webhook_asks_its_three_questions_before_it_reads_the_body()
    {
        Assert.Equal(1_000_000, NewsletterController.SendGridEventsMostBytes);
        var action = typeof(NewsletterController).GetMethod("SendGridEvents")!;
        Assert.NotNull(action.GetCustomAttribute<RequestSizeLimitAttribute>());
        Assert.NotNull(action.GetCustomAttribute<Microsoft.AspNetCore.Authorization.AllowAnonymousAttribute>());

        var src = Read(@"src\IPRO.Web\Controllers\NewsletterController.cs");
        Assert.Contains("[RequestSizeLimit(SendGridEventsMostBytes)]", src);
        var body = src[src.IndexOf("public async Task<IActionResult> SendGridEvents()", StringComparison.Ordinal)..];
        var read = body.IndexOf("Request.EnableBuffering();", StringComparison.Ordinal);
        Assert.True(read > 0);
        foreach (var question in new[]
                 {
                     "if (string.IsNullOrWhiteSpace(publicKey))",
                     "if (string.IsNullOrWhiteSpace(signature) || string.IsNullOrWhiteSpace(timestamp))",
                     "if (!SendGridTimestampIsFresh(timestamp, DateTimeOffset.UtcNow))",
                 })
        {
            var at = body.IndexOf(question, StringComparison.Ordinal);
            Assert.True(at > 0 && at < read, question);
        }
        Assert.True(read < body.IndexOf("rawBody = await reader.ReadToEndAsync();", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- W08-08

    [Fact]
    public void Move_up_and_move_down_work_when_two_rows_share_a_position()
    {
        static List<Row> Rows(params (string Name, int Order)[] rows) => rows.Select(r => new Row(r.Name) { Order = r.Order }).ToList();
        static string Shown(List<Row> rows) => string.Join(",", rows.OrderBy(r => r.Order).Select(r => r.Name));
        static void Move(List<Row> rows, string name, string direction) =>
            WebsitePagesController.MoveItem(rows, rows.Single(r => r.Name == name), direction, r => r.Order, (r, v) => r.Order = v);

        // Two rows on one number (one deleted, one added): the third row moves up, and stays moved.
        var tied = Rows(("a", 0), ("b", 2), ("c", 2));
        Move(tied, "c", "up");
        Assert.Equal("a,c,b", Shown(tied));
        Assert.Equal(3, tied.Select(r => r.Order).Distinct().Count());
        Move(tied, "c", "up");
        Assert.Equal("c,a,b", Shown(tied));
        Move(tied, "c", "down");
        Assert.Equal("a,c,b", Shown(tied));

        // Every row on the same number.
        var all = Rows(("a", 5), ("b", 5), ("c", 5), ("d", 5));
        Move(all, "a", "down");
        Assert.Equal("b,a,c,d", Shown(all));
        Move(all, "d", "up");
        Assert.Equal("b,a,d,c", Shown(all));

        // With no ties it is the swap it always was: only the two rows change, and they change numbers.
        var plain = Rows(("a", 10), ("b", 20), ("c", 30));
        Move(plain, "c", "up");
        Assert.Equal(new[] { 10, 30, 20 }, new[] { "a", "b", "c" }.Select(n => plain.Single(r => r.Name == n).Order));

        // The ends stay the ends, and nothing is renumbered for a move that cannot be made.
        var ends = Rows(("a", 0), ("b", 0));
        Move(ends, "a", "up");
        Move(ends, "b", "down");
        Assert.Equal(new[] { 0, 0 }, ends.Select(r => r.Order));
    }

    private sealed class Row(string name)
    {
        public string Name { get; } = name;
        public int Order { get; set; }
    }

    // ---------------------------------------------------------------- W07-01

    [Fact]
    public void A_blog_link_is_built_from_the_address_the_visitor_used()
    {
        // A page of an adviser's website: the request was rewritten, the visitor's own address kept aside.
        var blog = new DefaultHttpContext();
        blog.Request.Path = "/PublicWebsite/Page";
        blog.Items[PublicPath.ItemKey] = "/blog";
        Assert.Equal("/blog", PublicPath.Of(blog));

        var home = new DefaultHttpContext();
        home.Request.Path = "/PublicWebsite";
        home.Items[PublicPath.ItemKey] = "/";
        Assert.Equal("/", PublicPath.Of(home));

        // Two leading slashes would be read by a browser as another site's address.
        var doubled = new DefaultHttpContext();
        doubled.Request.Path = "/PublicWebsite/Page";
        doubled.Items[PublicPath.ItemKey] = "//evil.example/blog";
        Assert.Equal("/evil.example/blog", PublicPath.Of(doubled));

        // Nothing rewritten (the portal's preview): the request's own path, as before.
        var preview = new DefaultHttpContext();
        preview.Request.Path = "/portal/WebsitePages/Preview/7";
        Assert.Equal("/portal/WebsitePages/Preview/7", PublicPath.Of(preview));

        Assert.Contains("context.Items[\"IproPublicPath\"] =", Read(@"src\IPRO.Web\Program.cs"));
        Assert.Equal("IproPublicPath", PublicPath.ItemKey);
        foreach (var shell in new[] { "_ModernManagedPage", "_ClassicManagedPage", "_EditorialManagedPage" })
        {
            var view = Read($@"src\IPRO.Web\Views\PublicWebsite\{shell}.cshtml");
            Assert.Contains("href=\"@(IPRO.Web.Infrastructure.PublicPath.Of(Context))?post=@post.Id\"", view);
            Assert.Contains("href=\"@IPRO.Web.Infrastructure.PublicPath.Of(Context)\" lang=\"@en\">&larr; All posts</a>", view);
            Assert.DoesNotContain("Context.Request.Path", view);
        }
    }

    // ---------------------------------------------------------------- W07-08, U01-07

    [Theory]
    [InlineData("www", true)]
    [InlineData("WWW", true)]
    [InlineData("app", true)]
    [InlineData("api", true)]
    [InlineData("admin", true)]
    [InlineData("portal", true)]
    [InlineData("support", true)]
    [InlineData("login", true)]
    [InlineData("billing", true)]
    [InlineData("secure", true)]
    [InlineData("help", true)]
    [InlineData("status", true)]
    [InlineData("mail", true)]
    [InlineData("autodiscover", true)]
    [InlineData("support.247advisers.com", true)]
    [InlineData(" www.247advisers.com. ", true)]
    [InlineData("support1", false)]
    [InlineData("supportive", false)]
    [InlineData("janesmith", false)]
    [InlineData("janesmith.247advisers.com", false)]
    [InlineData("apple", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void A_free_address_cannot_be_a_name_the_platform_keeps(string? name, bool kept)
    {
        Assert.Equal(kept, FreeAddressNames.IsReserved(name));
    }

    [Fact]
    public void Sign_up_and_superadmin_both_ask_before_giving_a_free_address()
    {
        var signUp = Read(@"src\IPRO.Web\Controllers\AccountController.cs");
        Assert.Contains("while (IPRO.Utility.FreeAddressNames.IsReserved(candidate) || await _agents.DomainExistsAsync(candidate))", signUp);
        Assert.Contains("if (baseName.Length > SignUpNameLength) baseName = baseName[..SignUpNameLength];", signUp);
        Assert.Equal(50, AccountController.SignUpNameLength);

        var admin = Read(@"src\IPRO.Admin\Controllers\AgentsController.cs");
        var asked = admin.IndexOf("IPRO.Utility.FreeAddressNames.IsReserved(domain[..^(zone.Length + 1)])", StringComparison.Ordinal);
        Assert.True(asked > 0);
        // Only when the value changes, so an older record is not refused for an unrelated edit.
        Assert.Contains("if (!string.Equals(current, domain, StringComparison.OrdinalIgnoreCase) &&", admin[(asked - 260)..asked]);

        var names = typeof(IPRO.Web.Models.AgentRegistrationViewModel);
        foreach (var field in new[] { "FirstName", "LastName" })
            Assert.Equal(80, names.GetProperty(field)!.GetCustomAttribute<System.ComponentModel.DataAnnotations.StringLengthAttribute>()!.MaximumLength);
    }

    // ---------------------------------------------------------------- helpers

    private static async Task<long> LengthAsync(IPRODbContext db, string table, string column)
    {
        await using var check = db.Database.GetDbConnection().CreateCommand();
        check.CommandText =
            "SELECT COALESCE(MAX(CHARACTER_MAXIMUM_LENGTH), -1) FROM INFORMATION_SCHEMA.COLUMNS " +
            $"WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{table}' AND COLUMN_NAME = '{column}';";
        await db.Database.OpenConnectionAsync();
        try { return Convert.ToInt64(await check.ExecuteScalarAsync()); }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private sealed class EndlessStream : Stream
    {
        public long Served { get; private set; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Served; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var give = Math.Min(count, 4096);
            Array.Fill(buffer, (byte)'x', offset, give);
            Served += give;
            return give;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var give = Math.Min(buffer.Length, 4096);
            buffer.Span[..give].Fill((byte)'x');
            Served += give;
            return ValueTask.FromResult(give);
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
