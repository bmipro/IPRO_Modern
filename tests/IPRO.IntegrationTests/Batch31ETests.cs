using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Scheduler;
using IPRO.Utility;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using H = IPRO.IntegrationTests.SiteHandoverReturn572Tests;
using MemoryBlob = IPRO.IntegrationTests.BuilderImport571Tests.MemoryBlob;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 31, group E: doors and jobs that nothing slowed or bounded.
//   X04-01  a builder erasure counted as done on any 2xx, and the erase call followed redirects with the shared key
//   X05-05  a domain run (and the builder's housekeeping) that found a run under way held a worker for ten minutes;
//           the calls to Azure had no time limit of their own (those tests are in Batch31EAzureTests, below)
//   X05-03  builder packages were read and stored with no limit on how many at once
//   X02-01  invented tracking tokens and picture names were never counted
//   X02-05  wrong-secret calls to the email providers' report addresses were logged every time and never limited
public class Batch31ETests
{
    // ---------------------------------------------------------------- X04-01

    [Theory]
    [InlineData("{\"erased\":true}", true)]
    [InlineData(" { \"erased\" : true, \"more\" : 1 } ", true)]
    [InlineData("{\"erased\":false}", false)]
    [InlineData("{\"erased\":\"true\"}", false)]
    [InlineData("{\"Erased\":true}", false)]
    [InlineData("{}", false)]
    [InlineData("[true]", false)]
    [InlineData("true", false)]
    [InlineData("", false)]
    [InlineData("<html><body>Sign in</body></html>", false)]
    public void Only_the_builders_own_answer_says_a_draft_was_erased(string body, bool erased)
    {
        Assert.Equal(erased, BuilderBetaJob.SaysErased(body));
    }

    [Fact]
    public async Task An_erasure_is_done_only_on_200_from_the_address_asked_saying_erased()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        db.BuilderTenantErasures.Add(new BuilderTenantErasure { Tenant = "t_batch31e_tenant" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var builder = new ScriptedBuilder();
        var clients = new NamedClients(builder);
        BuilderBetaJob Job() => new(db, new MemoryBlob(), clients, BuilderConfiguration(), NullLogger<BuilderBetaJob>.Instance);

        // A page that is not the builder's answer, with 200: a sign-in or parking page.
        builder.Answer = _ => Text(HttpStatusCode.OK, "<html><body>Sign in</body></html>", "text/html");
        await Job().RunAsync();
        db.ChangeTracker.Clear();
        var owed = await db.BuilderTenantErasures.AsNoTracking().SingleAsync();
        Assert.Equal(1, owed.Attempts);
        Assert.Contains("without saying", owed.LastError);

        // 200 with nothing in it, and another 2xx: neither is the builder saying it erased.
        builder.Answer = _ => new HttpResponseMessage(HttpStatusCode.OK);
        await Job().RunAsync();
        db.ChangeTracker.Clear();
        builder.Answer = _ => Text(HttpStatusCode.Accepted, "{\"erased\":true}", "application/json");
        await Job().RunAsync();
        db.ChangeTracker.Clear();
        owed = await db.BuilderTenantErasures.AsNoTracking().SingleAsync();
        Assert.Equal(3, owed.Attempts);
        Assert.Contains("202", owed.LastError);

        // A redirect that was not followed (the client Program.cs sets up follows none) is an answer of 302.
        builder.Answer = _ =>
        {
            var moved = new HttpResponseMessage(HttpStatusCode.Found);
            moved.Headers.Location = new Uri("https://elsewhere.example.test/signin");
            return moved;
        };
        await Job().RunAsync();
        db.ChangeTracker.Clear();
        owed = await db.BuilderTenantErasures.AsNoTracking().SingleAsync();
        Assert.Equal(4, owed.Attempts);
        Assert.Contains("302", owed.LastError);

        // And an answer that came from another address (a redirect some client did follow) is never taken,
        // whatever it says.
        builder.Answer = _ =>
        {
            var elsewhere = Text(HttpStatusCode.OK, "{\"erased\":true}", "application/json");
            elsewhere.RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://elsewhere.example.test/signin");
            return elsewhere;
        };
        await Job().RunAsync();
        db.ChangeTracker.Clear();
        owed = await db.BuilderTenantErasures.AsNoTracking().SingleAsync();
        Assert.Equal(5, owed.Attempts);
        Assert.Contains("redirect", owed.LastError);

        // The builder's own answer: done.
        builder.Answer = _ => Text(HttpStatusCode.OK, "{\"erased\":true}", "application/json");
        await Job().RunAsync();
        db.ChangeTracker.Clear();
        Assert.False(await db.BuilderTenantErasures.AnyAsync());

        // Every call went to the builder's erase address, on the client that follows no redirect.
        Assert.Equal(6, builder.Asked.Count);
        Assert.All(builder.Asked, address => Assert.Equal("https://builder.example.test/internal/erase", address));
        Assert.All(clients.Names, name => Assert.Equal(BuilderBetaJob.BuilderClientName, name));
    }

    // ---------------------------------------------------------------- X05-05: the jobs

    [Fact]
    public void Neither_job_waits_on_a_storage_lock_and_neither_is_retried()
    {
        var domainRun = typeof(DomainAutomationJob).GetMethod(nameof(DomainAutomationJob.RunAsync), Type.EmptyTypes)!;
        Assert.Null(domainRun.GetCustomAttribute<Hangfire.DisableConcurrentExecutionAttribute>());
        Assert.Null(typeof(DomainAutomationJob).GetCustomAttribute<Hangfire.DisableConcurrentExecutionAttribute>());
        Assert.Equal(0, domainRun.GetCustomAttribute<Hangfire.AutomaticRetryAttribute>()!.Attempts);

        var builderRun = typeof(BuilderBetaJob).GetMethod(nameof(BuilderBetaJob.RunAsync), Type.EmptyTypes)!;
        Assert.Null(builderRun.GetCustomAttribute<Hangfire.DisableConcurrentExecutionAttribute>());
        Assert.Null(typeof(BuilderBetaJob).GetCustomAttribute<Hangfire.DisableConcurrentExecutionAttribute>());
        Assert.Equal(0, typeof(BuilderBetaJob).GetCustomAttribute<Hangfire.AutomaticRetryAttribute>()!.Attempts);
    }

    [Fact]
    public async Task A_run_that_finds_one_under_way_returns_at_once_and_touches_nothing()
    {
        // No database, no services: a skipped run must not reach any of them.
        var taken = new SemaphoreSlim(0, 1);
        var log = new RecordingLogger();

        var started = DateTime.UtcNow;
        await new DomainAutomationJob(null!, null!, null!, new ConfigurationBuilder().Build(), log.For<DomainAutomationJob>()) { RunGate = taken }.RunAsync();
        await new BuilderBetaJob(null!, null!, null!, null!, log.For<BuilderBetaJob>()) { RunGate = taken }.RunAsync();

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "a skipped run waits for nothing");
        Assert.Equal(0, taken.CurrentCount);   // and it did not give back a place it never had
        Assert.Equal(2, log.Lines.Count(line => line.Level == LogLevel.Warning && line.Text.Contains("was skipped", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_run_gives_its_place_back_when_it_ends()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();

        var domainGate = new SemaphoreSlim(1, 1);
        await new DomainAutomationJob(db, null!, null!, new ConfigurationBuilder().Build(), NullLogger<DomainAutomationJob>.Instance) { RunGate = domainGate }.RunAsync();
        Assert.Equal(1, domainGate.CurrentCount);

        var builderGate = new SemaphoreSlim(1, 1);
        await new BuilderBetaJob(db, new MemoryBlob(), new NamedClients(new ScriptedBuilder()), BuilderConfiguration(), NullLogger<BuilderBetaJob>.Instance) { RunGate = builderGate }.RunAsync();
        Assert.Equal(1, builderGate.CurrentCount);

        // The app's own gate is one per job and database: the same for two runs on this database.
        Assert.Same(OneRunAtATime.For("domain-automation", db), OneRunAtATime.For("domain-automation", db));
        Assert.NotSame(OneRunAtATime.For("domain-automation", db), OneRunAtATime.For("builder-beta", db));
    }

    // ---------------------------------------------------------------- X05-03

    [Fact]
    public async Task A_package_that_finds_every_place_taken_is_told_to_try_again_and_one_that_gets_a_place_gives_it_back()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var seeded = await H.SeedFittingSiteAsync(db, blob);
        await BuilderBeta.SetAsync(db, seeded.Site.AgentUserId, enabled: true, adviserPublishes: false, "owner");
        var pass = await BuilderBeta.IssuePassAsync(db, seeded.Site, false, DateTime.UtcNow);
        var token = (await BuilderBeta.RedeemPassAsync(db, pass, DateTime.UtcNow)).Granted!.Token;
        db.ChangeTracker.Clear();

        // Every place taken: after the (shortened) wait, 503 with iPro's sentence and when to come back.
        var full = new SemaphoreSlim(0, 1);
        var busy = Api(db, blob, token);
        busy.IntakeGate = full;
        busy.IntakeWait = TimeSpan.FromMilliseconds(50);
        var refused = Assert.IsType<ObjectResult>(await busy.Preview(null));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, refused.StatusCode);
        Assert.StartsWith("iPro is busy taking in other advisers", BuilderApiController.Busy);
        Assert.Contains("iPro is busy taking in other advisers", JsonSerializer.Serialize(refused.Value));   // (the apostrophe after it is escaped in JSON)
        Assert.Equal("30", busy.Response.Headers.RetryAfter.ToString());
        Assert.Equal(0, full.CurrentCount);   // it did not give back a place it never had
        db.ChangeTracker.Clear();

        // A place free: the package is looked at (this session has no hand-over yet, so it is refused for that,
        // not for being busy), and the place is free again afterwards.
        var free = new SemaphoreSlim(1, 1);
        var taken = Api(db, blob, token);
        taken.IntakeGate = free;
        var answered = await taken.Return();
        Assert.IsType<UnprocessableEntityObjectResult>(answered);
        Assert.Equal(1, free.CurrentCount);

        Assert.InRange(BuilderApiController.IntakeSlots, 2, 3);
    }

    // ---------------------------------------------------------------- X02-01

    [Fact]
    public void Misses_are_counted_per_visitor_for_a_minute_and_a_hit_takes_one_back()
    {
        var key = "test-door " + Guid.NewGuid().ToString("N");
        var other = "test-door " + Guid.NewGuid().ToString("N");
        var at = new DateTime(2026, 12, 10, 15, 0, 0, DateTimeKind.Utc);

        Assert.False(MissLimit.IsOver(key, 60, at));
        for (var i = 1; i <= 60; i++) Assert.False(MissLimit.Miss(key, 60, at.AddMilliseconds(i)));
        Assert.False(MissLimit.IsOver(key, 60, at.AddSeconds(1)));
        Assert.True(MissLimit.Miss(key, 60, at.AddSeconds(2)));
        Assert.True(MissLimit.IsOver(key, 60, at.AddSeconds(3)));
        Assert.False(MissLimit.IsOver(other, 60, at.AddSeconds(3)));   // another visitor's count is their own

        // A hit takes one miss back.
        MissLimit.Hit(key, at.AddSeconds(4));
        Assert.False(MissLimit.IsOver(key, 60, at.AddSeconds(5)));

        // The minute over, the count starts again.
        Assert.True(MissLimit.Miss(key, 60, at.AddSeconds(6)));
        var later = at + MissLimit.Window + TimeSpan.FromSeconds(1);
        Assert.False(MissLimit.IsOver(key, 60, later));
        Assert.False(MissLimit.Miss(key, 60, later));

        // Hits alone are never counted: a visitor with no misses has no counter, and hits bank nothing.
        var onlyHits = "test-door " + Guid.NewGuid().ToString("N");
        for (var i = 0; i < 5000; i++) MissLimit.Hit(onlyHits, at);
        Assert.False(MissLimit.IsOver(onlyHits, 60, at));
        for (var i = 1; i <= 60; i++) Assert.False(MissLimit.Miss(onlyHits, 60, at.AddMilliseconds(i)));
        Assert.True(MissLimit.Miss(onlyHits, 60, at.AddSeconds(1)));
    }

    // The review of batch 31: past the allowance the pixel answered 429 with a sentence, which is a broken picture
    // in a real reader's email. The picture is always served; past the allowance only the database is left alone.
    // The misses here are real ones: tokens of a real kind (an e-card) that match no row of a real database.
    [Fact]
    public async Task Invented_tracking_tokens_are_always_served_the_picture_and_past_the_allowance_the_database_is_not_read()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var (firstId, firstToken, secondId, secondToken) = await SeedTwoCardsAsync(db);
        var visitor = FreshAddress();
        var limit = MissLimit.TrackingMissesAMinute;
        var counter = MissLimit.KeyFor(EmailTrackingController.MissDoor, RequestFrom(visitor));

        // Invented tokens up to the allowance: each is served the picture, and each is counted.
        byte[]? ordinaryPicture = null;
        string? ordinaryCaching = null;
        for (var i = 0; i < limit; i++)
        {
            var asked = Tracking(visitor, db);
            var served = Assert.IsType<FileContentResult>(await asked.Open("ecard", Guid.NewGuid().ToString("N")));
            ordinaryPicture ??= served.FileContents;
            ordinaryCaching ??= asked.Response.Headers.CacheControl.ToString();
        }
        Assert.False(MissLimit.IsOver(counter, limit, DateTime.UtcNow));

        // A real open from the same address is recorded, and takes one miss back: the next miss does not put the
        // visitor over, the one after it does.
        Assert.IsType<FileContentResult>(await Tracking(visitor, db).Open("ecard", firstToken));
        Assert.NotNull(await OpenedAtAsync(testDb, firstId));
        Assert.IsType<FileContentResult>(await Tracking(visitor, db).Open("ecard", Guid.NewGuid().ToString("N")));
        Assert.False(MissLimit.IsOver(counter, limit, DateTime.UtcNow));
        Assert.IsType<FileContentResult>(await Tracking(visitor, db).Open("ecard", Guid.NewGuid().ToString("N")));
        Assert.True(MissLimit.IsOver(counter, limit, DateTime.UtcNow));

        // Past the allowance: the same picture with the same headers as any open, no 429, no "come back later".
        // The database is not read: a real card opened from this address in this minute is not recorded.
        var over = Tracking(visitor, db);
        var picture = Assert.IsType<FileContentResult>(await over.Open("ecard", secondToken));
        Assert.Equal("image/gif", picture.ContentType);
        Assert.Equal(ordinaryPicture, picture.FileContents);
        Assert.Equal(ordinaryCaching, over.Response.Headers.CacheControl.ToString());
        Assert.Contains("no-store", ordinaryCaching);
        Assert.Equal(StatusCodes.Status200OK, over.Response.StatusCode);
        Assert.Equal(string.Empty, over.Response.Headers.RetryAfter.ToString());
        Assert.Null(await OpenedAtAsync(testDb, secondId));

        // With no database at all behind the controller the answer is the same: nothing was asked of it.
        Assert.IsType<FileContentResult>(await Tracking(visitor).Open("ecard", secondToken));

        // Another visitor is not affected: the same card opened from another address is recorded.
        Assert.IsType<FileContentResult>(await Tracking(FreshAddress(), db).Open("ecard", secondToken));
        Assert.NotNull(await OpenedAtAsync(testDb, secondId));
    }

    // The review of batch 31: once a package is stored its place at the gate is free again, so the notice to iPro's
    // staff (an email call, which can be slow) is not sent from inside it.
    [Fact]
    public async Task A_stored_package_gives_its_place_back_before_iPros_staff_are_told_and_gives_it_back_once()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var blob = new MemoryBlob();
        var seeded = await H.SeedFittingSiteAsync(db, blob);
        await BuilderBeta.SetAsync(db, seeded.Site.AgentUserId, enabled: true, adviserPublishes: false, "owner");
        var pass = await BuilderBeta.IssuePassAsync(db, seeded.Site, false, DateTime.UtcNow);
        var token = (await BuilderBeta.RedeemPassAsync(db, pass, DateTime.UtcNow)).Granted!.Token;
        db.ChangeTracker.Clear();

        var gate = new SemaphoreSlim(1, 1);   // one place: giving it back twice would throw
        var staff = new GateWatchingEmail(gate);
        var file = Assert.IsType<FileContentResult>(await Api(db, blob, token, email: staff).Handover());
        var package = H.Return(file.FileContents, t => H.Block(t, "about", 0)["heading"] = "About the bakery");

        var sending = Api(db, blob, token, package, staff);
        sending.IntakeGate = gate;
        var sent = Assert.IsType<ObjectResult>(await sending.Return());

        Assert.Equal(StatusCodes.Status202Accepted, sent.StatusCode);
        Assert.Equal(new[] { 1 }, staff.PlacesFreeWhenAsked.ToArray());   // one notice, sent with the place already free
        Assert.Equal(1, gate.CurrentCount);
    }


    [Fact]
    public async Task Pictures_that_are_not_there_are_counted_and_a_picture_that_is_served_never_is()
    {
        var blob = new MemoryBlob();
        blob.Files["https://blob.example.test/agent-logos/logo.png"] = new byte[] { 1, 2, 3 };

        // The review of batch 31: what each answer lets a mail proxy keep. A picture for a year (it never changes),
        // "not there" for five minutes (so the proxy does not ask again on every open), a refusal not at all.
        Assert.Equal(300, MissLimit.MediaMissesAMinute);
        var notThere = Media(blob, FreshAddress());
        Assert.IsType<NotFoundResult>(await notThere.Get("agent-logos", "deleted.png"));
        Assert.Equal("public, max-age=300", notThere.Response.Headers.CacheControl.ToString());
        Assert.Equal(MediaController.MissingCacheControl, notThere.Response.Headers.CacheControl.ToString());
        var notServed = Media(blob, FreshAddress());
        Assert.IsType<NotFoundResult>(await notServed.Get("agent-documents", "x.pdf"));
        Assert.Equal(MediaController.MissingCacheControl, notServed.Response.Headers.CacheControl.ToString());
        var there = Media(blob, FreshAddress());
        Assert.IsType<FileStreamResult>(await there.Get("agent-logos", "logo.png"));
        Assert.Equal("public, max-age=31536000, immutable", there.Response.Headers.CacheControl.ToString());

        // A mail proxy fetching a newsletter with one deleted picture beside a good one, for hundreds of readers.
        var proxy = FreshAddress();
        for (var i = 0; i < 200; i++)
        {
            Assert.IsType<NotFoundResult>(await Media(blob, proxy).Get("agent-logos", "deleted.png"));
            Assert.IsType<FileStreamResult>(await Media(blob, proxy).Get("agent-logos", "logo.png"));
        }

        // Only hits, however many: never refused.
        var reader = FreshAddress();
        for (var i = 0; i < 300; i++) Assert.IsType<FileStreamResult>(await Media(blob, reader).Get("agent-logos", "logo.png"));

        // Only invented names (a container that is not served counts too): refused past the allowance, until the
        // minute is over, before storage is asked.
        var guesser = FreshAddress();
        Assert.IsType<NotFoundResult>(await Media(blob, guesser).Get("agent-documents", "x.pdf"));
        for (var i = 1; i <= MissLimit.MediaMissesAMinute; i++)
            Assert.IsType<NotFoundResult>(await Media(blob, guesser).Get("agent-logos", "guess-" + i + ".png"));
        var refusedBy = Media(blob, guesser);
        var refused = Assert.IsType<ContentResult>(await refusedBy.Get("agent-logos", "guess-more.png"));
        Assert.Equal(StatusCodes.Status429TooManyRequests, refused.StatusCode);
        Assert.Equal("no-store", refusedBy.Response.Headers.CacheControl.ToString());


        // Another visitor still gets the picture.
        Assert.IsType<FileStreamResult>(await Media(blob, FreshAddress()).Get("agent-logos", "logo.png"));
    }

    // ---------------------------------------------------------------- X02-05

    [Fact]
    public async Task Wrong_secret_calls_to_Azures_report_address_are_logged_once_and_refused_past_the_allowance()
    {
        var visitor = FreshAddress();
        var log = new RecordingLogger();

        for (var i = 0; i < MissLimit.WrongSecretsAMinute; i++)
            Assert.IsType<UnauthorizedResult>(await AzureReport(log, visitor, "wrong", "[]").Index());
        var refused = Assert.IsType<ContentResult>(await AzureReport(log, visitor, "wrong", "[]").Index());
        Assert.Equal(StatusCodes.Status429TooManyRequests, refused.StatusCode);

        // Thirty-one refusals, one line.
        Assert.Equal(1, log.Lines.Count(line => line.Level == LogLevel.Warning && line.Text.Contains("shared secret did not match", StringComparison.Ordinal)));

        // The right secret from the same address is never counted or refused: it is read (and this body is no report).
        Assert.IsType<BadRequestResult>(await AzureReport(log, visitor, AzureSecret, "not a report").Index());
    }

    [Fact]
    public async Task Wrong_secret_calls_to_Amazons_report_address_are_logged_once_and_refused_past_the_allowance()
    {
        var visitor = FreshAddress();
        var log = new RecordingLogger();

        for (var i = 0; i < MissLimit.WrongSecretsAMinute; i++)
            Assert.IsType<UnauthorizedResult>(await SesReport(log, visitor, "wrong", "{}").Index());
        var refused = Assert.IsType<ContentResult>(await SesReport(log, visitor, "wrong", "{}").Index());
        Assert.Equal(StatusCodes.Status429TooManyRequests, refused.StatusCode);

        Assert.Equal(1, log.Lines.Count(line => line.Level == LogLevel.Warning && line.Text.Contains("shared secret did not match", StringComparison.Ordinal)));

        // The right secret from the same address is read (and this body is no SNS message).
        Assert.IsType<BadRequestResult>(await SesReport(log, visitor, SesSecret, "not a message").Index());
    }

    // ---------------------------------------------------------------- helpers

    private const string ServiceKey = "service-key-for-tests-0123456789abcdef";
    private const string AzureSecret = "azure-secret-for-batch-31e";
    private const string SesSecret = "ses-secret-for-batch-31e";

    // An address of the range kept for tests of networks (198.18.0.0/15), new for each use.
    private static IPAddress FreshAddress() =>
        new(new byte[] { 198, 18, (byte)Random.Shared.Next(1, 255), (byte)Random.Shared.Next(1, 255) });

    private static DefaultHttpContext RequestFrom(IPAddress visitor)
    {
        var context = new DefaultHttpContext();
        context.Request.Host = new HostString("localhost");   // iPro's own address (678, audit D-2)
        context.Connection.RemoteIpAddress = visitor;
        return context;
    }

    private static IConfiguration BuilderConfiguration() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["App:BaseUrl"] = "https://portal.example.test/",
        ["Builder:BaseUrl"] = "https://builder.example.test",
        ["Builder:ServiceKey"] = ServiceKey
    }).Build();

    // With no database (null), a request that reaches the database fails inside the controller.
    private static EmailTrackingController Tracking(IPAddress visitor, IPRODbContext? db = null)
    {
        if (db == null)
            return new(null!, null!, null!, BuilderConfiguration(), NullLogger<EmailTrackingController>.Instance)
            {
                ControllerContext = new ControllerContext { HttpContext = RequestFrom(visitor) }
            };
        var consent = new IPRO.Business.Services.EmailConsentService(db, BuilderConfiguration(),
            NullLogger<IPRO.Business.Services.EmailConsentService>.Instance, Array.Empty<IPRO.Business.Services.IUnsubscribeNotifier>());
        return new(db,
            new IPRO.Business.Services.NewsLetterService(new IPRO.DataAccess.Repositories.UnitOfWork(db), consent, db),
            new IPRO.Business.Services.EmailDeliveryTracker(db, NullLogger<IPRO.Business.Services.EmailDeliveryTracker>.Instance, consent),
            BuilderConfiguration(), NullLogger<EmailTrackingController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = RequestFrom(visitor) }
        };
    }

    // One e-card sent ten minutes ago to two clients (past the first minute, in which a load is the mail system's).
    private static async Task<(int FirstId, string FirstToken, int SecondId, string SecondToken)> SeedTwoCardsAsync(IPRODbContext db)
    {
        var agent = new AgentUser
        {
            UserName = $"b31e-{Guid.NewGuid():N}"[..20], Email = "agent-b31e@example.com",
            FirstName = "Tracking", LastName = "Pixel", DomainName = $"b31e-{Guid.NewGuid():N}"[..24]
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var bo = new Client { AgentUserId = agent.Id, FirstName = "Bo", LastName = "Lane", Email = "bo-b31e@example.com" };
        var di = new Client { AgentUserId = agent.Id, FirstName = "Di", LastName = "Fox", Email = "di-b31e@example.com" };
        db.AddRange(bo, di);
        var card = new ECard { AgentUserId = agent.Id, Occasion = "simple-birthday", Subject = "Happy Birthday" };
        db.Add(card);
        await db.SaveChangesAsync();
        var first = new ECardRecipient
        {
            ECardId = card.Id, ClientId = bo.Id, Email = bo.Email, RecipientName = "Bo Lane",
            Status = ECardRecipientStatuses.Sent, SentAt = DateTime.UtcNow.AddMinutes(-10), TrackingToken = Guid.NewGuid().ToString("N")
        };
        var second = new ECardRecipient
        {
            ECardId = card.Id, ClientId = di.Id, Email = di.Email, RecipientName = "Di Fox",
            Status = ECardRecipientStatuses.Sent, SentAt = DateTime.UtcNow.AddMinutes(-10), TrackingToken = Guid.NewGuid().ToString("N")
        };
        db.AddRange(first, second);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (first.Id, first.TrackingToken, second.Id, second.TrackingToken);
    }

    private static async Task<DateTime?> OpenedAtAsync(TestDatabase testDb, int recipientId)
    {
        await using var db = testDb.CreateContext();
        return await db.ECardRecipients.AsNoTracking().Where(r => r.Id == recipientId).Select(r => r.OpenedAt).SingleAsync();
    }

    private static MediaController Media(IBlobStorageService blob, IPAddress visitor) =>
        new(blob, NullLogger<MediaController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = RequestFrom(visitor) }
        };

    private static DefaultHttpContext Report(IPAddress visitor, string secret, string body)
    {
        var context = RequestFrom(visitor);
        context.Request.QueryString = new QueryString("?secret=" + Uri.EscapeDataString(secret));
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        context.Request.ContentLength = Encoding.UTF8.GetByteCount(body);
        return context;
    }

    // No database and no services: a call with a wrong secret, or one whose body is no report, reaches none of them.
    private static AzureEmailEventsController AzureReport(RecordingLogger log, IPAddress visitor, string secret, string body)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Email:AzureEventWebhookSecret"] = AzureSecret })
            .Build();
        return new AzureEmailEventsController(null!, null!, null!, null!, config, log.For<AzureEmailEventsController>())
        {
            ControllerContext = new ControllerContext { HttpContext = Report(visitor, secret, body) }
        };
    }

    private static SesEmailEventsController SesReport(RecordingLogger log, IPAddress visitor, string secret, string body)
    {
        var settings = new EmailSettings { Ses = new SesSettings { EventSecret = SesSecret, EventTopicArn = "arn:aws:sns:ca-central-1:000000000000:batch31e" } };
        return new SesEmailEventsController(null!, null!, null!, null!, Options.Create(settings), null!, log.For<SesEmailEventsController>())
        {
            ControllerContext = new ControllerContext { HttpContext = Report(visitor, secret, body) }
        };
    }

    // The builder's server at iPro's door, as Batch25BuilderTests builds it, with every feature granted. With `email`,
    // iPro has a staff mailbox set up and that service to reach it by; with `body`, the package the builder sends.
    private static BuilderApiController Api(IPRODbContext db, IBlobStorageService blob, string bearer, byte[]? body = null, IEmailService? email = null)
    {
        var services = new ServiceCollection().AddSingleton(blob);
        if (email != null) services.AddSingleton(email);
        var configuration = email == null ? BuilderConfiguration() : new ConfigurationBuilder().AddConfiguration(BuilderConfiguration())
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Support:NotificationEmail"] = "staff@example.test" }).Build();
        var controller = new BuilderApiController(db, new Lock583.GrantAll(), configuration, services.BuildServiceProvider(), new WebRoot(), NullLogger<BuilderApiController>.Instance);
        var context = new DefaultHttpContext();
        context.Request.Headers.Authorization = "Bearer " + bearer;
        context.Request.Headers[BuilderApiController.ServiceKeyHeader] = ServiceKey;
        if (body != null)
        {
            context.Request.Body = new MemoryStream(body);
            context.Request.ContentLength = body.Length;
        }
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        return controller;
    }

    // A web root with nothing in it (a site with a starter banner would look for the banner's file there).
    private sealed class WebRoot : Microsoft.AspNetCore.Hosting.IWebHostEnvironment
    {
        public string WebRootPath { get; set; } = Path.Combine(Path.GetTempPath(), "ipro-b31e-webroot");
        public Microsoft.Extensions.FileProviders.IFileProvider WebRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        public string ApplicationName { get; set; } = "IPRO.Web";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public string EnvironmentName { get; set; } = "Production";
    }

    // iPro's email service, noting how many places the gate had free each time it was asked to send.
    private sealed class GateWatchingEmail(SemaphoreSlim gate) : IEmailService
    {
        public List<int> PlacesFreeWhenAsked { get; } = new();

        public Task<bool> SendAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            PlacesFreeWhenAsked.Add(gate.CurrentCount);
            return Task.FromResult(true);
        }
        public Task<EmailSendResult> SendDetailedAsync(string toEmail, string toName, string subject, string htmlBody, string? textBody = null,
            IDictionary<string, string>? customArgs = null, string? replyToEmail = null, string? replyToName = null, string? listUnsubscribeUrl = null)
        {
            PlacesFreeWhenAsked.Add(gate.CurrentCount);
            return Task.FromResult(EmailSendResult.Sent("test"));
        }
        public Task<bool> SendBulkAsync(IEnumerable<EmailRecipient> recipients, string subject, string htmlBody, string? textBody = null) => Task.FromResult(true);
        public Task<bool> SendTemplateAsync(string toEmail, string toName, string templateId, object templateData) => Task.FromResult(true);
    }

    private static HttpResponseMessage Text(HttpStatusCode status, string body, string mediaType) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    // The builder, answering what the test sets, and remembering each address it was asked at.
    private sealed class ScriptedBuilder : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } = _ => Text(HttpStatusCode.OK, "{\"erased\":true}", "application/json");
        public List<string> Asked { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Asked.Add(request.RequestUri!.ToString());
            Assert.Equal(ServiceKey, request.Headers.GetValues("X-Ipro-Service-Key").Single());
            return Task.FromResult(Answer(request));
        }
    }

    // A client factory that remembers which client was asked for.
    private sealed class NamedClients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public List<string> Names { get; } = new();

        public HttpClient CreateClient(string name)
        {
            Names.Add(name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }
}

// 683 (audit 2026-11-26, X05-05): each call to Azure has a time limit of its own, and a call past it fails the way
// any failed call does. In ConfigHazardTests' collection: AzureDomainAutomationService.SiteNameProvider is a seam
// for the whole process.
[Collection(ConfigHazardTests.AzureStatics)]
public class Batch31EAzureTests : IDisposable
{
    public Batch31EAzureTests() => AzureDomainAutomationService.SiteNameProvider = () => "ipro-prod-web";
    public void Dispose() => AzureDomainAutomationService.SiteNameProvider = () => Environment.GetEnvironmentVariable("WEBSITE_SITE_NAME");

    [Fact]
    public void The_limits_are_short_for_reads_and_longer_where_Azure_works_before_it_answers()
    {
        var service = Service(new SilentAzure());
        Assert.InRange(service.CallTimeout, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(30));
        Assert.Equal(TimeSpan.FromSeconds(100), service.WriteTimeout);   // a binding keeps what it always had too
        // The certificate order keeps what it always had: it is where Azure is slowest.
        Assert.Equal(TimeSpan.FromSeconds(100), service.CertificateOrderTimeout);
    }

    [Fact]
    public async Task A_binding_Azure_does_not_answer_fails_within_the_limit_as_any_failed_call_does()
    {
        var azure = new SilentAzure();
        var service = Service(azure);
        service.CallTimeout = TimeSpan.FromMilliseconds(200);
        service.WriteTimeout = TimeSpan.FromMilliseconds(200);
        service.CertificateOrderTimeout = TimeSpan.FromMilliseconds(200);

        var started = DateTime.UtcNow;
        var result = await service.EnsureDomainAsync("www.batch31e.example.test");

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(30), "the call must not wait for the client's 100 seconds");
        Assert.False(result.Success);
        Assert.False(result.BindingCreated);
        Assert.StartsWith("Azure automation failed: Azure did not answer within", result.Message);
        Assert.Equal(1, azure.Hung);   // the binding; nothing was asked after it
    }

    [Fact]
    public async Task A_removal_Azure_does_not_answer_fails_within_the_limit_and_is_asked_again_by_the_caller()
    {
        var azure = new SilentAzure();
        var service = Service(azure);
        service.CallTimeout = TimeSpan.FromMilliseconds(200);

        var result = await service.RemoveDomainAsync("www.batch31e.example.test");

        Assert.False(result.Success);
        Assert.StartsWith("Azure cleanup failed: Azure did not answer within", result.Message);
        Assert.Equal(1, azure.Hung);
    }

    [Fact]
    public async Task The_sign_in_for_the_access_token_has_the_limit_too()
    {
        var azure = new SilentAzure { TokenHangs = true };
        var service = Service(azure);
        service.CallTimeout = TimeSpan.FromMilliseconds(200);

        var result = await service.EnsureDomainAsync("www.batch31e.example.test");

        Assert.False(result.Success);
        Assert.StartsWith("Azure automation failed: Azure did not answer within", result.Message);
    }

    private static AzureDomainAutomationService Service(SilentAzure azure) => new(
        azure,
        Options.Create(new AzureDomainAutomationOptions
        {
            Enabled = true,
            TenantId = "tenant", ClientId = "client", ClientSecret = "secret",
            SubscriptionId = "sub", ResourceGroup = "rg",
            WebAppName = "ipro-prod-web",
            AppServicePlanResourceId = "/subscriptions/sub/resourceGroups/rg/providers/Microsoft.Web/serverfarms/plan",
        }),
        NullLogger<AzureDomainAutomationService>.Instance,
        new ConfigurationBuilder().Build());

    // Azure that takes the request and never answers (until the caller gives up). The sign-in answers unless told not to.
    private sealed class SilentAzure : HttpMessageHandler, IHttpClientFactory
    {
        public bool TokenHangs { get; init; }
        public int Hung { get; private set; }

        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var isSignIn = request.RequestUri!.Host.Equals("login.microsoftonline.com", StringComparison.OrdinalIgnoreCase);
            if (isSignIn && !TokenHangs)
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"token\",\"expires_in\":3600}", Encoding.UTF8, "application/json") };

            if (!isSignIn) Hung++;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("never reached");
        }
    }
}
