using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Communication.Email;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.DataAccess.Repositories;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Controllers;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 17 group V: email sending and delivery reports.
//   W06-12  a tracked link to an accented address redirects in ASCII (the server refuses a non-ASCII header)
//   W06-14  a long bounce diagnostic is clipped to the column; the suppression goes before the record; the Azure
//           batch lets go of a failed event's rows
//   W06-18  a sender-level Azure rejection (404, DomainNotLinked, InvalidSenderUserName) waits instead of failing
//           every recipient for good
//   W06-19  Azure's "Suppressed" status suppresses the client the way a hard bounce does
// W06-09 (a paused send at three attempts) was already fixed by D02-01: SendClaimsTests and SendThrottlePauseTests.
public class Batch17EmailTests
{
    private const string Key = "a-tracking-signing-key-683-17";
    private const string TopicArn = "arn:aws:sns:ca-central-1:000000000000:ipro-ses-events-test";
    private const string AzureSecret = "azure-s3cret-683";

    // ---- W06-12: a tracked link to an accented address ---------------------------------------------

    [Fact]
    public async Task A_tracked_link_to_an_accented_address_redirects_to_its_ascii_form()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var token = await SentCardTokenAsync(db);
        // https://example.ca/<a-grave>-propos?q=<e-acute>, built from char codes so this file stays ASCII.
        var target = "https://example.ca/" + (char)0xE0 + "-propos?q=" + (char)0xE9;
        var config = Config(("Email:TrackingSigningKey", Key));

        var result = await TrackingController(db, config).Click("ecard", token, target, EmailTrackingLinks.Sign("ecard", token, target, Key));

        var redirect = Assert.IsType<RedirectResult>(result);
        Assert.Equal("https://example.ca/%C3%A0-propos?q=%C3%A9", redirect.Url);
        Assert.All(redirect.Url, ch => Assert.True(ch <= 0x7F, "the Location header must be ASCII"));
    }

    [Fact]
    public void An_accented_host_goes_out_in_punycode_and_an_ascii_address_is_left_exactly_as_signed()
    {
        Assert.Equal("https://xn--caf-dma.example/menu", EmailTrackingController.AsciiLocation("https://caf" + (char)0xE9 + ".example/menu"));
        const string ascii = "https://www.example-adviser.test/News?a=1%20b#Top";
        Assert.Equal(ascii, EmailTrackingController.AsciiLocation(ascii));
    }

    // ---- W06-14: a long bounce diagnostic ----------------------------------------------------------

    [Fact]
    public void A_reason_is_clipped_to_the_column_and_a_short_one_is_kept()
    {
        Assert.Equal(1000, SesEmailEventsController.ReasonMaxLength);
        Assert.Equal(1000, SesEmailEventsController.ClipReason(new string('x', 5000)).Length);
        Assert.Equal("smtp; 550 5.1.1 user unknown", SesEmailEventsController.ClipReason("smtp; 550 5.1.1 user unknown"));
        Assert.Equal(string.Empty, SesEmailEventsController.ClipReason(null));
    }

    [Fact]
    public async Task A_hard_bounce_from_Amazon_with_a_long_diagnostic_is_recorded_and_suppresses_the_client()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var messageId = "ses-long-" + Guid.NewGuid().ToString("N")[..12];
        var (recipientId, clientId) = await SeedNewsletterRecipientAsync(db, messageId);
        await StrictAsync(db);   // as production: an over-long value is refused, never cut by the server
        var diagnostic = "smtp; 550 5.1.1 " + new string('d', 3000);
        var bounce = "\"bounce\":{\"bounceType\":\"Permanent\",\"bounceSubType\":\"General\",\"bouncedRecipients\":[{\"emailAddress\":\"x@example.test\",\"diagnosticCode\":\"" +
                     diagnostic + "\"}],\"timestamp\":\"2026-12-01T12:00:00.000Z\"}";

        Assert.IsType<OkResult>(await PostSesAsync(db, Envelope(SesEvent("Bounce", messageId, bounce))));
        db.ChangeTracker.Clear();

        var row = await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.Id == recipientId);
        Assert.Equal(NewsLetterRecipientStatus.Bounced, row.Status);
        Assert.Equal(1000, row.FailureReason.Length);
        Assert.StartsWith("smtp; 550 5.1.1", row.FailureReason);
        var client = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
        Assert.NotNull(client.EmailOptOutAt);
        Assert.Equal("ses:bounced:newsletter", client.EmailOptOutSource);
    }

    [Fact]
    public async Task A_hard_bounce_from_Azure_with_a_long_status_message_is_recorded_and_suppresses_the_client()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var messageId = "acs-long-" + Guid.NewGuid().ToString("N")[..12];
        var (recipientId, clientId) = await SeedNewsletterRecipientAsync(db, messageId);
        await StrictAsync(db);

        var result = await PostAzureAsync(db, DeliveryReport(messageId, "Bounced", "550 5.1.1 " + new string('m', 3000)));

        Assert.IsType<OkResult>(result);
        db.ChangeTracker.Clear();
        var row = await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.Id == recipientId);
        Assert.Equal(NewsLetterRecipientStatus.Bounced, row.Status);
        Assert.Equal(1000, row.FailureReason.Length);
        var client = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
        Assert.NotNull(client.EmailOptOutAt);
        Assert.Equal("acs:bounced:newsletter", client.EmailOptOutSource);
    }

    [Fact]
    public void Both_endpoints_suppress_before_recording_and_the_Azure_batch_lets_go_of_a_failed_event()
    {
        var ses = Read(@"src\IPRO.Web\Controllers\SesEmailEventsController.cs");
        var sesSuppress = ses.IndexOf("if (hardBounce) await _correlation.SuppressForHardBounceAsync(match.Value, messageId, \"ses\");", StringComparison.Ordinal);
        var sesRecord = ses.IndexOf("await _correlation.RecordAsync(match.Value, mapped, messageId, ClipReason(reason), occurredAt, \"ses\");", StringComparison.Ordinal);
        Assert.True(sesSuppress > 0 && sesRecord > sesSuppress, "SES: the suppression must come before the record, with the reason clipped");

        var azure = Read(@"src\IPRO.Web\Controllers\AzureEmailEventsController.cs");
        var azureSuppress = azure.IndexOf("await _correlation.SuppressForHardBounceAsync(match.Value, messageId, \"acs\");", StringComparison.Ordinal);
        var azureRecord = azure.IndexOf("await _correlation.RecordAsync(match.Value, mapped, messageId, SesEmailEventsController.ClipReason(reason), occurredAt, \"acs\");", StringComparison.Ordinal);
        Assert.True(azureSuppress > 0 && azureRecord > azureSuppress, "Azure: the suppression must come before the record, with the reason clipped");

        var catchAt = azure.IndexOf("catch (Exception ex)", azureRecord, StringComparison.Ordinal);
        var clearAt = azure.IndexOf("_db.ChangeTracker.Clear();", StringComparison.Ordinal);
        Assert.True(catchAt > 0 && clearAt > catchAt && clearAt < azure.IndexOf("suppressionEventFailed = true;", catchAt, StringComparison.Ordinal),
            "Azure: the catch must clear the change tracker before the next event of the batch");
    }

    // ---- W06-18: a sender-level Azure rejection ----------------------------------------------------

    [Fact]
    public async Task An_Azure_404_for_the_sending_account_waits_for_the_fix_instead_of_failing_the_recipient()
    {
        var service = AzureService(_ => throw new RequestFailedException(404, "The sender domain is not linked."));
        var result = await service.SendDetailedAsync("client@example.com", "Client", "s", "<p>x</p>");
        Assert.False(result.Success);
        Assert.True(result.IsTransient);
    }

    [Theory]
    [InlineData("DomainNotLinked")]
    [InlineData("InvalidSenderUserName")]
    public async Task An_Azure_sender_error_code_waits_for_the_fix_whatever_the_status(string errorCode)
    {
        var service = AzureService(_ => throw new RequestFailedException(400, "sender problem", errorCode, null));
        var result = await service.SendDetailedAsync("client@example.com", "Client", "s", "<p>x</p>");
        Assert.False(result.Success);
        Assert.True(result.IsTransient);
    }

    [Fact]
    public async Task A_recipient_or_message_rejection_from_Azure_is_still_final()
    {
        var service = AzureService(_ => throw new RequestFailedException(400, "bad recipient", "BadRequest", null));
        var result = await service.SendDetailedAsync("client@example.com", "Client", "s", "<p>x</p>");
        Assert.False(result.Success);
        Assert.False(result.IsTransient);
    }

    // ---- W06-19: Azure's "Suppressed" --------------------------------------------------------------

    [Fact]
    public void Suppressed_suppresses_and_a_receivers_filter_still_does_not()
    {
        Assert.True(AzureEmailEventsController.ShouldSuppressOnStatus("Suppressed"));
        Assert.True(AzureEmailEventsController.ShouldSuppressOnStatus("Bounced"));
        Assert.False(AzureEmailEventsController.ShouldSuppressOnStatus("Quarantined"));
        Assert.False(AzureEmailEventsController.ShouldSuppressOnStatus("FilteredSpam"));
        Assert.False(AzureEmailEventsController.ShouldSuppressOnStatus("Failed"));
    }

    [Fact]
    public async Task A_Suppressed_report_from_Azure_suppresses_the_client_like_a_hard_bounce()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var messageId = "acs-supp-" + Guid.NewGuid().ToString("N")[..12];
        var (recipientId, clientId) = await SeedNewsletterRecipientAsync(db, messageId);

        Assert.IsType<OkResult>(await PostAzureAsync(db, DeliveryReport(messageId, "Suppressed", "The recipient address is suppressed.")));
        db.ChangeTracker.Clear();

        var row = await db.NewsLetterRecipients.AsNoTracking().SingleAsync(r => r.Id == recipientId);
        Assert.Equal(NewsLetterRecipientStatus.Dropped, row.Status);
        var client = await db.Clients.AsNoTracking().SingleAsync(c => c.Id == clientId);
        Assert.NotNull(client.EmailOptOutAt);
        Assert.Equal("acs:bounced:newsletter", client.EmailOptOutSource);
    }

    // ---- helpers ------------------------------------------------------------------------------------

    private static IConfiguration Config(params (string Key, string Value)[] pairs) =>
        new ConfigurationBuilder().AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => (string?)p.Value)).Build();

    private static AgentUser NewAgent() => new()
    {
        UserName = $"b17v-{Guid.NewGuid():N}"[..20],
        Email = $"b17v-{Guid.NewGuid():N}"[..12] + "@example.test",
        FirstName = "Batch", LastName = "Seventeen", CompanyName = "Seventeen Co",
        DomainName = $"b17v-{Guid.NewGuid():N}"[..24],
        Country = "Canada", Province = "Ontario",
        TrialEndsAt = DateTime.UtcNow.AddDays(10)
    };

    private static async Task<string> SentCardTokenAsync(IPRODbContext db)
    {
        var agent = NewAgent();
        db.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "Re", LastName = "Cipient", Email = $"c-{Guid.NewGuid():N}"[..12] + "@example.test" };
        db.Add(client);
        await db.SaveChangesAsync();
        var card = new ECard { AgentUserId = agent.Id, Occasion = "Birthday", Subject = "Happy birthday", Status = ECardStatuses.Sent };
        db.Add(card);
        await db.SaveChangesAsync();
        var recipient = new ECardRecipient
        {
            ECardId = card.Id, ClientId = client.Id, Email = client.Email, RecipientName = "Reader",
            Status = ECardRecipientStatuses.Sent, SentAt = DateTime.UtcNow.AddMinutes(-10), TrackingToken = Guid.NewGuid().ToString("N")
        };
        db.Add(recipient);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return recipient.TrackingToken;
    }

    private static async Task<(int RecipientId, int ClientId)> SeedNewsletterRecipientAsync(IPRODbContext db, string messageId)
    {
        var agent = NewAgent();
        db.Add(agent);
        await db.SaveChangesAsync();
        var newsletter = new NewsLetter { AgentUserId = agent.Id, Subject = "December", HtmlBody = "<p>x</p>" };
        db.Add(newsletter);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "C", LastName = "Reader", Email = $"{Guid.NewGuid():N}"[..12] + "@example.test" };
        db.Add(client);
        await db.SaveChangesAsync();
        var recipient = new NewsLetterRecipient
        {
            NewsLetterId = newsletter.Id, ClientId = client.Id, Email = client.Email, RecipientName = "C",
            UnsubscribeToken = Guid.NewGuid().ToString("N"), SendGridMessageId = messageId, Status = NewsLetterRecipientStatus.Sent
        };
        db.Add(recipient);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (recipient.Id, client.Id);
    }

    // The context keeps this one connection open, so every statement the endpoint runs uses a session that
    // refuses an over-long value ("Data too long"), as production's server does, whatever the local server's default.
    private static async Task StrictAsync(IPRODbContext db)
    {
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("SET SESSION sql_mode = CONCAT_WS(',', NULLIF(@@SESSION.sql_mode, ''), 'STRICT_TRANS_TABLES')");
    }

    private static EmailTrackingController TrackingController(IPRODbContext db, IConfiguration config)
    {
        var consent = new EmailConsentService(db, config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        return new EmailTrackingController(db, new NewsLetterService(new UnitOfWork(db), consent, db),
            new EmailDeliveryTracker(db, NullLogger<EmailDeliveryTracker>.Instance, consent), config,
            NullLogger<EmailTrackingController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = TestEmailRecorder.PlatformRequest() }
        };
    }

    private static string Envelope(string message) =>
        JsonSerializer.Serialize(new Dictionary<string, string>
        {
            ["Type"] = "Notification",
            ["MessageId"] = "m-17",
            ["TopicArn"] = TopicArn,
            ["Message"] = message,
            ["Timestamp"] = "2026-12-01T12:00:00.000Z",
            ["SignatureVersion"] = "2",
            ["Signature"] = "c2ln",
            ["SigningCertURL"] = "https://sns.ca-central-1.amazonaws.com/SimpleNotificationService-abc.pem",
        });

    private static string SesEvent(string eventType, string messageId, string detail) =>
        "{\"eventType\":\"" + eventType + "\",\"mail\":{\"timestamp\":\"2026-12-01T11:59:00.000Z\",\"messageId\":\"" + messageId +
        "\",\"tags\":{\"ipro_entity\":[\"newsletter\"]}}," + detail + "}";

    private static async Task<IActionResult> PostSesAsync(IPRODbContext db, string body)
    {
        var consent = new EmailConsentService(db, new ConfigurationBuilder().Build(), NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var uow = new UnitOfWork(db);
        var settings = new EmailSettings { Ses = new SesSettings { EventSecret = "s3cret", EventTopicArn = TopicArn } };
        var controller = new SesEmailEventsController(db, new NewsLetterService(uow, consent, db),
            new EmailDeliveryTracker(db, NullLogger<EmailDeliveryTracker>.Instance, consent), consent,
            Options.Create(settings), new TrustingSns(), NullLogger<SesEmailEventsController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = Request("s3cret", body) };
        return await controller.Index();
    }

    private static string DeliveryReport(string messageId, string status, string statusMessage) =>
        JsonSerializer.Serialize(new object[]
        {
            new Dictionary<string, object>
            {
                ["eventType"] = "Microsoft.Communication.EmailDeliveryReportReceived",
                ["data"] = new Dictionary<string, object>
                {
                    ["messageId"] = messageId,
                    ["status"] = status,
                    ["deliveryStatusDetails"] = new Dictionary<string, string> { ["statusMessage"] = statusMessage },
                    ["deliveryAttemptTimeStamp"] = "2026-12-01T12:00:00Z",
                },
            },
        });

    private static async Task<IActionResult> PostAzureAsync(IPRODbContext db, string body)
    {
        var config = Config(("Email:AzureEventWebhookSecret", AzureSecret));
        var consent = new EmailConsentService(db, config, NullLogger<EmailConsentService>.Instance, Array.Empty<IUnsubscribeNotifier>());
        var controller = new AzureEmailEventsController(db, new NewsLetterService(new UnitOfWork(db), consent, db),
            new EmailDeliveryTracker(db, NullLogger<EmailDeliveryTracker>.Instance, consent), consent, config,
            NullLogger<AzureEmailEventsController>.Instance);
        controller.ControllerContext = new ControllerContext { HttpContext = Request(AzureSecret, body) };
        return await controller.Index();
    }

    private static DefaultHttpContext Request(string secret, string body)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.QueryString = new QueryString("?secret=" + Uri.EscapeDataString(secret));
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        ctx.Request.ContentLength = Encoding.UTF8.GetByteCount(body);
        return ctx;
    }

    private static AzureEmailService AzureService(Func<EmailMessage, Task<string>> sendCore)
    {
        var settings = Options.Create(new EmailSettings
        {
            Provider = "Azure",
            AzureCommunicationConnectionString = "endpoint=https://x.canada.communication.azure.com/;accesskey=abc"
        });
        return new AzureEmailService(settings, NullLogger<AzureEmailService>.Instance, new EmailSendGate(settings))
        {
            ClientFactory = _ => new StubEmailClient(sendCore)
        };
    }

    private sealed class StubEmailClient : EmailClient
    {
        private readonly Func<EmailMessage, Task<string>> _sendCore;
        public StubEmailClient(Func<EmailMessage, Task<string>> sendCore) => _sendCore = sendCore;

        public override async Task<EmailSendOperation> SendAsync(WaitUntil wait, EmailMessage message, CancellationToken cancellationToken = default)
        {
            var id = await _sendCore(message);
            return new StubOperation(id);
        }

        private sealed class StubOperation : EmailSendOperation
        {
            private readonly string _id;
            public StubOperation(string id) => _id = id;
            public override string Id => _id;
        }
    }

    private sealed class TrustingSns : ISnsTrust
    {
        public Task<bool> VerifyAsync(SnsEnvelope envelope) => Task.FromResult(true);
        public Task<bool> ConfirmSubscriptionAsync(string subscribeUrl) => Task.FromResult(true);
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        var path = Path.Combine(dir!, relative);
        return File.Exists(path) ? File.ReadAllText(path) : string.Empty;
    }
}
