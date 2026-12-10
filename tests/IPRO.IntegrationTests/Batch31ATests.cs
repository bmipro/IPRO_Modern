using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Amazon;
using Amazon.Runtime;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using Azure;
using Azure.Communication.Email;
using IPRO.Email;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SendGrid;
using SendGrid.Helpers.Mail;
using Xunit;
using EmailMessage = Azure.Communication.Email.EmailMessage;
using EmailRecipient = IPRO.Email.EmailRecipient;
using EmailSendResult = IPRO.Email.EmailSendResult;
using EventId = Microsoft.Extensions.Logging.EventId;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26), batch 31, writer A: the email provider classes.
//
//   X03-01  a subject reaches the provider on one line, with no control characters
//   X04-02  a Warning or Error line never carries a recipient's address
//   X04-03  EmailSendResult.Message is a plain sentence an adviser can read; the provider's own answer is in Detail
//   X06-13  the default provider is Azure, and Production does not start on a provider name iPro does not know
//
// Every test here drives the real provider class through its ClientFactory seam, with the provider's own client
// class answering in memory; nothing is sent anywhere.
public class Batch31ATests
{
    private const string Address = "ann.client@example.test";
    private const string BrokenSubject = "New lead: Ann\r\nBcc: someone@example.test";
    private const string CleanedSubject = "New lead: Ann  Bcc: someone@example.test";

    // ---- X03-01 --------------------------------------------------------------------------------------

    [Fact]
    public void A_subject_loses_line_breaks_and_every_other_control_character()
    {
        Assert.Equal(CleanedSubject, EmailSendText.CleanSubject(BrokenSubject));
        Assert.Equal("a b c d", EmailSendText.CleanSubject("a\tb" + (char)0x00 + "c" + (char)0x1B + "d"));
        // The C1 "next line" character, and Unicode's own line and paragraph separators.
        Assert.Equal("a b c d", EmailSendText.CleanSubject("a" + (char)0x85 + "b" + (char)0x2028 + "c" + (char)0x2029 + "d"));
        Assert.Equal("Invoice INV-1", EmailSendText.CleanSubject("\r\n Invoice INV-1 \n"));
        Assert.Equal(string.Empty, EmailSendText.CleanSubject(null));
        // An ordinary subject is not touched: accents, punctuation and inner spaces stay.
        var ordinary = "Caf" + (char)0xE9 + " Planning: your review, 2026 - \"Q4\"";
        Assert.Equal(ordinary, EmailSendText.CleanSubject(ordinary));
    }

    [Fact]
    public async Task Azure_is_given_the_subject_on_one_line()
    {
        var sent = new List<EmailMessage>();
        var azure = NewAzure(new ListLogger<AzureEmailService>(), message => { sent.Add(message); return Task.FromResult("op-1"); });

        var result = await azure.SendDetailedAsync(Address, "Ann Client", BrokenSubject, "<p>Hi</p>");
        Assert.True(result.Success, result.DetailOrMessage);
        Assert.Equal(CleanedSubject, Assert.Single(sent).Content.Subject);

        // The notice to several advisers at once is built by the same code.
        sent.Clear();
        Assert.True(await azure.SendBulkAsync(new[] { new EmailRecipient(Address, "Ann Client") }, BrokenSubject, "<p>Hi</p>"));
        Assert.Equal(CleanedSubject, Assert.Single(sent).Content.Subject);
    }

    [Fact]
    public void Amazon_is_given_the_subject_on_one_line()
    {
        var request = SesEmailService.BuildRequest(new SesSettings(), "notify", Address, "Ann Client", BrokenSubject, "<p>Hi</p>",
            null, null, null, null, null, null, null);
        Assert.Equal(CleanedSubject, request.Content.Simple.Subject.Data);
    }

    [Fact]
    public async Task SendGrid_is_given_the_subject_on_one_line()
    {
        var client = new StubSendGridClient();
        var sendGrid = NewSendGrid(new ListLogger<SendGridEmailService>(), client);

        var result = await sendGrid.SendDetailedAsync(Address, "Ann Client", BrokenSubject, "<p>Hi</p>", "Hi");
        Assert.True(result.Success, result.DetailOrMessage);
        var json = Assert.Single(client.Sent).Serialize();
        Assert.Contains(CleanedSubject, json);
        Assert.DoesNotContain("Ann\\r\\nBcc", json);
    }

    // ---- X04-02 --------------------------------------------------------------------------------------

    [Fact]
    public void A_log_line_names_a_send_by_its_masked_address_and_its_ids()
    {
        var tags = new Dictionary<string, string>
        {
            ["ipro_stream"] = "notify",
            ["agent_user_id"] = "42",
            ["client_id"] = "40",
            ["note"] = "AnnClient",                 // a word under a name that is not iPro's own: left out
            ["reply"] = "ann.client@example.test"   // never an address
        };
        Assert.Equal("a***@example.test [agent_user_id=42, client_id=40, ipro_stream=notify]", EmailSendText.Recipient(Address, tags));
        Assert.Equal("a***@example.test", EmailSendText.Recipient(" " + Address + " "));
        Assert.Equal("(no address)", EmailSendText.Recipient(null));
        Assert.Equal("(no address)", EmailSendText.Recipient("not-an-address"));
        Assert.Equal("(no address) [client_id=40]", EmailSendText.Recipient("", new Dictionary<string, string> { ["client_id"] = "40" }));
    }

    [Fact]
    public async Task Azure_never_writes_a_recipients_address_to_the_log()
    {
        var tags = new Dictionary<string, string> { ["agent_user_id"] = "42", ["client_id"] = "40" };

        // Refused by Azure, then the conversation itself failing, then no connection string at all.
        var log = new ListLogger<AzureEmailService>();
        await NewAzure(log, _ => throw new RequestFailedException(429, "Too many requests")).SendDetailedAsync(Address, "Ann Client", "S", "<p>x</p>", customArgs: tags);
        await NewAzure(log, _ => throw new RequestFailedException(400, "Invalid recipient")).SendDetailedAsync(Address, "Ann Client", "S", "<p>x</p>", customArgs: tags);
        await NewAzure(log, _ => throw new HttpRequestException("socket closed")).SendDetailedAsync(Address, "Ann Client", "S", "<p>x</p>", customArgs: tags);
        await NewAzure(log, null, connectionString: "").SendDetailedAsync(Address, "Ann Client", "S", "<p>x</p>", customArgs: tags);
        // The notice to several advisers, one of them refused.
        Assert.False(await NewAzure(log, _ => throw new RequestFailedException(400, "Invalid recipient"))
            .SendBulkAsync(new[] { new EmailRecipient(Address, "Ann Client") }, "S", "<p>x</p>"));
        await NewAzure(log, null).SendTemplateAsync(Address, "Ann Client", "t-1", new { });

        Assert.Equal(6, log.Lines.Count);
        Assert.All(log.Lines, line => Assert.DoesNotContain("ann.client", line, StringComparison.OrdinalIgnoreCase));
        // What an operator traces a failure by is still there.
        Assert.Equal(4, log.Lines.Count(line => line.Contains("a***@example.test [agent_user_id=42, client_id=40]")));
        Assert.Equal(2, log.Lines.Count(line => line.Contains("a***@example.test") && !line.Contains("client_id")));
    }

    [Fact]
    public async Task Amazon_never_writes_a_recipients_address_to_the_log_and_logs_its_own_answer()
    {
        var tags = new Dictionary<string, string> { ["ipro_stream"] = "notify", ["agent_user_id"] = "42", ["client_id"] = "40" };
        var log = new ListLogger<SesEmailService>();

        var refused = await NewSes(log, new MessageRejectedException("Email address is not verified.")).SendAsync("notify", Address, "Ann Client", "S", "<p>x</p>", null, tags, null, null, null);
        var paused = await NewSes(log, new SendingPausedException("Sending is paused for this account.")).SendAsync("notify", Address, "Ann Client", "S", "<p>x</p>", null, tags, null, null, null);

        Assert.False(refused.Success);
        Assert.False(paused.Success);
        Assert.Equal(2, log.Lines.Count);
        Assert.All(log.Lines, line => Assert.DoesNotContain("ann.client", line, StringComparison.OrdinalIgnoreCase));
        Assert.All(log.Lines, line => Assert.Contains("a***@example.test [agent_user_id=42, client_id=40, ipro_stream=notify]", line));
        // X04-03: the log line, not the adviser's sentence, carries what Amazon said.
        Assert.Contains("Email address is not verified.", log.Lines[0]);
    }

    [Fact]
    public async Task SendGrid_never_writes_a_recipients_address_to_the_log()
    {
        var log = new ListLogger<SendGridEmailService>();
        await NewSendGrid(log, new StubSendGridClient { Status = HttpStatusCode.Unauthorized, Body = "{\"errors\":[{\"message\":\"The provided authorization grant is invalid\"}]}" })
            .SendDetailedAsync(Address, "Ann Client", "S", "<p>x</p>", "x");
        await NewSendGrid(log, new StubSendGridClient { Throw = new HttpRequestException("socket closed") })
            .SendDetailedAsync(Address, "Ann Client", "S", "<p>x</p>", "x");
        await NewSendGrid(log, new StubSendGridClient(), apiKey: "").SendDetailedAsync(Address, "Ann Client", "S", "<p>x</p>", "x");

        Assert.Equal(3, log.Lines.Count);
        Assert.All(log.Lines, line => Assert.DoesNotContain("ann.client", line, StringComparison.OrdinalIgnoreCase));
        Assert.All(log.Lines, line => Assert.Contains("a***@example.test", line));
    }

    // ---- X04-03 --------------------------------------------------------------------------------------

    private static readonly string[] AdviserSentences =
    {
        EmailSendText.NotAvailable, EmailSendText.Busy, EmailSendText.NoAnswer, EmailSendText.Refused, EmailSendText.NoRecipient
    };

    // Nothing of iPro's set-up or of a provider's answer belongs in a sentence an adviser reads.
    private static void AssertAdviserSafe(EmailSendResult result)
    {
        Assert.False(result.Success);
        Assert.Contains(result.Message, AdviserSentences);
        foreach (var inside in new[] { "Email__", "Azure", "Amazon", "SES", "SendGrid", "Status", "arn:", "subscriptions", "AKIA", "authoriz" })
        {
            Assert.DoesNotContain(inside, result.Message, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void The_sentences_an_adviser_reads_are_whole_sentences()
    {
        // The screens put their own words before and after: "... could not be sent to <address>: <sentence> Check the address ...".
        Assert.All(AdviserSentences, sentence =>
        {
            Assert.True(char.IsUpper(sentence[0]), sentence);
            Assert.EndsWith(".", sentence);
            Assert.True(sentence.Length <= 120, sentence);
        });
        Assert.Equal(AdviserSentences.Length, AdviserSentences.Distinct().Count());
    }

    [Fact]
    public async Task An_Azure_failure_reads_as_a_plain_sentence_and_keeps_Azures_answer_in_the_detail()
    {
        const string azureSays = "The client does not have authorization to perform action over scope /subscriptions/11111111-2222-3333-4444-555555555555.";
        var quiet = NullLogger<AzureEmailService>.Instance;

        var denied = await NewAzure(quiet, _ => throw new RequestFailedException(403, azureSays)).SendDetailedAsync(Address, "Ann", "S", "<p>x</p>");
        AssertAdviserSafe(denied);
        Assert.Equal(EmailSendText.NotAvailable, denied.Message);
        Assert.True(denied.IsTransient);
        Assert.Contains("Status: 403", denied.Detail);
        Assert.Contains(azureSays, denied.Detail);
        Assert.Equal(denied.Detail, denied.DetailOrMessage);

        var throttled = await NewAzure(quiet, _ => throw new RequestFailedException(429, "Too many requests")).SendDetailedAsync(Address, "Ann", "S", "<p>x</p>");
        AssertAdviserSafe(throttled);
        Assert.Equal(EmailSendText.Busy, throttled.Message);
        Assert.True(throttled.IsTransient);

        var down = await NewAzure(quiet, _ => throw new RequestFailedException(503, "Service unavailable")).SendDetailedAsync(Address, "Ann", "S", "<p>x</p>");
        AssertAdviserSafe(down);
        Assert.Equal(EmailSendText.NoAnswer, down.Message);
        Assert.True(down.IsTransient);

        var notLinked = await NewAzure(quiet, _ => throw new RequestFailedException(404, "The sender domain is not linked.", "DomainNotLinked", null)).SendDetailedAsync(Address, "Ann", "S", "<p>x</p>");
        AssertAdviserSafe(notLinked);
        Assert.Equal(EmailSendText.NotAvailable, notLinked.Message);
        Assert.True(notLinked.IsTransient);

        var refused = await NewAzure(quiet, _ => throw new RequestFailedException(400, "Invalid recipient address")).SendDetailedAsync(Address, "Ann", "S", "<p>x</p>");
        AssertAdviserSafe(refused);
        Assert.Equal(EmailSendText.Refused, refused.Message);
        Assert.False(refused.IsTransient);                     // sending the same thing again would be refused again
        Assert.Contains("Invalid recipient address", refused.Detail);

        var socket = await NewAzure(quiet, _ => throw new HttpRequestException("No such host is known. (acs-internal.example.test:443)")).SendDetailedAsync(Address, "Ann", "S", "<p>x</p>");
        AssertAdviserSafe(socket);
        Assert.Equal(EmailSendText.NoAnswer, socket.Message);
        Assert.True(socket.IsTransient);
        Assert.Contains("acs-internal.example.test", socket.Detail);

        var notSetUp = await NewAzure(quiet, null, connectionString: "").SendDetailedAsync(Address, "Ann", "S", "<p>x</p>");
        AssertAdviserSafe(notSetUp);
        Assert.Equal(EmailSendText.NotAvailable, notSetUp.Message);
        Assert.True(notSetUp.IsTransient);
        Assert.Contains("Email__AzureCommunicationConnectionString", notSetUp.Detail);   // the operator still learns which setting

        var noSender = await NewAzure(quiet, null, fromEmail: "").SendDetailedAsync(Address, "Ann", "S", "<p>x</p>");
        AssertAdviserSafe(noSender);
        Assert.True(noSender.IsTransient);
        Assert.Contains("Email__FromEmail", noSender.Detail);

        var noAddress = await NewAzure(quiet, null).SendDetailedAsync(" ", "Ann", "S", "<p>x</p>");
        Assert.Equal(EmailSendText.NoRecipient, noAddress.Message);
        Assert.False(noAddress.IsTransient);
    }

    [Fact]
    public void An_Amazon_failure_reads_as_a_plain_sentence_and_keeps_Amazons_answer_in_the_detail()
    {
        const string amazonSays = "User arn:aws:iam::111122223333:user/ipro-sender is not authorized to perform ses:SendEmail on resource arn:aws:ses:ca-central-1:111122223333:identity/notify.example.test";

        var denied = SesEmailService.Classify(new AmazonSimpleEmailServiceV2Exception(amazonSays) { StatusCode = HttpStatusCode.Forbidden });
        AssertAdviserSafe(denied);
        Assert.Equal(EmailSendText.NotAvailable, denied.Message);
        Assert.True(denied.IsTransient);
        Assert.Contains(amazonSays, denied.Detail);

        var cases = new (Exception Thrown, string Sentence, bool Transient)[]
        {
            (new MessageRejectedException("Email address is not verified."), EmailSendText.Refused, false),
            (new BadRequestException("bad"), EmailSendText.Refused, false),
            (new AmazonSimpleEmailServiceV2Exception("gone") { StatusCode = HttpStatusCode.Gone }, EmailSendText.Refused, false),
            (new TooManyRequestsException("slow down"), EmailSendText.Busy, true),
            (new LimitExceededException("quota"), EmailSendText.Busy, true),
            (new AccountSuspendedException("suspended"), EmailSendText.NotAvailable, true),
            (new SendingPausedException("paused"), EmailSendText.NotAvailable, true),
            (new MailFromDomainNotVerifiedException("mail from"), EmailSendText.NotAvailable, true),
            (new NotFoundException("no configuration set"), EmailSendText.NotAvailable, true),
            (new InternalServiceErrorException("oops"), EmailSendText.NoAnswer, true),
            (new AmazonSimpleEmailServiceV2Exception("bad gateway") { StatusCode = HttpStatusCode.BadGateway }, EmailSendText.NoAnswer, true),
            (new HttpRequestException("socket"), EmailSendText.NoAnswer, true),
        };
        foreach (var (thrown, sentence, transient) in cases)
        {
            var result = SesEmailService.Classify(thrown);
            AssertAdviserSafe(result);
            Assert.Equal(sentence, result.Message);
            Assert.Equal(transient, result.IsTransient);
            Assert.Contains(thrown.Message, result.Detail);     // nothing an operator needs is lost
        }
    }

    [Fact]
    public async Task Amazon_without_its_keys_says_nothing_about_settings_to_an_adviser()
    {
        var options = Options.Create(new EmailSettings { Ses = new SesSettings() });   // no keys
        var ses = new SesEmailService(options, new SesTenants(options, NullLogger<SesTenants>.Instance), new SesPacer(options), NullLogger<SesEmailService>.Instance);

        var result = await ses.SendAsync("notify", Address, "Ann", "S", "<p>x</p>", null, null, null, null, null);
        AssertAdviserSafe(result);
        Assert.Equal(EmailSendText.NotAvailable, result.Message);
        Assert.True(result.IsTransient);
        Assert.Contains("Email__Ses__AccessKeyId", result.Detail);
    }

    [Fact]
    public async Task A_SendGrid_failure_reads_as_a_plain_sentence_and_keeps_SendGrids_answer_in_the_detail()
    {
        var quiet = NullLogger<SendGridEmailService>.Instance;
        const string sendGridSays = "{\"errors\":[{\"message\":\"The provided authorization grant is invalid, expired, or revoked\"}]}";

        var denied = await NewSendGrid(quiet, new StubSendGridClient { Status = HttpStatusCode.Unauthorized, Body = sendGridSays }).SendDetailedAsync(Address, "Ann", "S", "<p>x</p>", "x");
        AssertAdviserSafe(denied);
        Assert.Equal(EmailSendText.NotAvailable, denied.Message);
        Assert.True(denied.IsTransient);
        Assert.Contains("authorization grant is invalid", denied.Detail);

        var throttled = await NewSendGrid(quiet, new StubSendGridClient { Status = HttpStatusCode.TooManyRequests }).SendDetailedAsync(Address, "Ann", "S", "<p>x</p>", "x");
        Assert.Equal(EmailSendText.Busy, throttled.Message);
        Assert.True(throttled.IsTransient);

        var down = await NewSendGrid(quiet, new StubSendGridClient { Status = HttpStatusCode.BadGateway }).SendDetailedAsync(Address, "Ann", "S", "<p>x</p>", "x");
        Assert.Equal(EmailSendText.NoAnswer, down.Message);
        Assert.True(down.IsTransient);

        var refused = await NewSendGrid(quiet, new StubSendGridClient { Status = HttpStatusCode.BadRequest, Body = "{\"errors\":[{\"message\":\"Does not contain a valid address.\"}]}" }).SendDetailedAsync(Address, "Ann", "S", "<p>x</p>", "x");
        AssertAdviserSafe(refused);
        Assert.Equal(EmailSendText.Refused, refused.Message);
        Assert.False(refused.IsTransient);

        var notSetUp = await NewSendGrid(quiet, new StubSendGridClient(), apiKey: "").SendDetailedAsync(Address, "Ann", "S", "<p>x</p>", "x");
        AssertAdviserSafe(notSetUp);
        Assert.Equal(EmailSendText.NotAvailable, notSetUp.Message);
        Assert.True(notSetUp.IsTransient);
        Assert.Contains("Email__SendGridApiKey", notSetUp.Detail);
    }

    [Fact]
    public void A_result_made_with_one_text_still_reads_as_before()
    {
        // The jobs and the test doubles make results with one text; nothing about them changes.
        var permanent = EmailSendResult.Failed("Mailbox does not exist");
        Assert.Equal("Mailbox does not exist", permanent.Message);
        Assert.Null(permanent.Detail);
        Assert.Equal("Mailbox does not exist", permanent.DetailOrMessage);
        Assert.False(permanent.IsTransient);

        var later = EmailSendResult.FailedTransient("Timed out");
        Assert.True(later.IsTransient);
        Assert.Null(later.Detail);

        var both = EmailSendResult.FailedTransient(EmailSendText.Busy, "Status: 429");
        Assert.Equal(EmailSendText.Busy, both.Message);
        Assert.Equal("Status: 429", both.DetailOrMessage);
        Assert.Null(EmailSendResult.Sent("id-1").Detail);
    }

    // ---- X06-13 --------------------------------------------------------------------------------------

    [Theory]
    [InlineData(null, "Azure")]
    [InlineData("", "Azure")]
    [InlineData("   ", "Azure")]
    [InlineData("Azure", "Azure")]
    [InlineData(" azure ", "Azure")]
    [InlineData("SendGrid", "SendGrid")]
    [InlineData("SENDGRID", "SendGrid")]
    public void Production_starts_on_a_provider_it_knows_and_no_value_means_Azure(string? configured, string expected)
    {
        Assert.Equal(expected, EmailProviderChoice.Resolve(configured, isProduction: true));
        Assert.Equal(expected, EmailProviderChoice.Resolve(configured, isProduction: false));
    }

    [Theory]
    [InlineData("Azur")]
    [InlineData("Azure;")]
    [InlineData("Send Grid")]
    [InlineData("Ses")]
    [InlineData("Folder")]      // the developer's-PC provider: never in Production
    [InlineData("None")]
    public void Production_does_not_start_on_a_provider_name_it_does_not_know(string configured)
    {
        var refused = Assert.Throws<InvalidOperationException>(() => EmailProviderChoice.Resolve(configured, isProduction: true));
        Assert.Contains("Email:Provider", refused.Message);
        Assert.Contains("Azure, SendGrid", refused.Message);      // it says which values it knows
        Assert.Contains("does not start", refused.Message);

        // A developer's PC and a test host still start: the default provider, which sends nothing without its connection string.
        Assert.Equal(EmailProviderChoice.Azure, EmailProviderChoice.Resolve(configured, isProduction: false));
    }

    [Fact]
    public void The_message_about_an_unknown_provider_shows_only_a_short_plain_part_of_what_was_typed()
    {
        var typed = "Azure<script>" + new string('x', 200);
        var refused = Assert.Throws<InvalidOperationException>(() => EmailProviderChoice.Resolve(typed, isProduction: true));
        Assert.DoesNotContain("<", refused.Message);
        Assert.DoesNotContain(new string('x', 41), refused.Message);
    }

    [Fact]
    public void The_default_provider_is_Azure_in_the_code_and_in_both_tracked_settings_files()
    {
        Assert.Equal("Azure", new EmailSettings().Provider);
        Assert.Equal(new[] { "Azure", "SendGrid" }, EmailProviderChoice.Known);

        foreach (var app in new[] { "IPRO.Web", "IPRO.Admin" })
        {
            using var settings = JsonDocument.Parse(File.ReadAllText(FindRepoFile($@"src\{app}\appsettings.json")));
            var provider = settings.RootElement.GetProperty("Email").GetProperty("Provider").GetString();
            Assert.Equal("Azure", provider);
            // What each app would register from its tracked settings alone, in Production.
            Assert.Equal(EmailProviderChoice.Azure, EmailProviderChoice.Resolve(provider, isProduction: true));
        }
    }

    [Fact]
    public void Both_apps_choose_their_provider_through_the_start_up_check()
    {
        // Nothing here can run: Program.cs is the start-up itself. Each app must ask EmailProviderChoice, with its
        // real environment, and neither may go back to "anything but Azure means SendGrid".
        foreach (var app in new[] { @"src\IPRO.Web\Program.cs", @"src\IPRO.Admin\Program.cs" })
        {
            var program = File.ReadAllText(FindRepoFile(app));
            Assert.Contains("EmailProviderChoice.Resolve(builder.Configuration[\"Email:Provider\"], builder.Environment.IsProduction()) == EmailProviderChoice.Azure", program);
            Assert.DoesNotContain("string.Equals(builder.Configuration[\"Email:Provider\"], \"Azure\"", program);
        }
    }

    // ---- the providers, answered in memory ---------------------------------------------------------------

    private static AzureEmailService NewAzure(ILogger<AzureEmailService> logger, Func<EmailMessage, Task<string>>? sendCore,
        string connectionString = "endpoint=https://b31.canada.communication.azure.com/;accesskey=NOT-A-REAL-KEY-b31", string fromEmail = "no-reply@example.test")
    {
        var settings = Options.Create(new EmailSettings
        {
            AzureCommunicationConnectionString = connectionString,
            FromEmail = fromEmail,
            SendsPerMinute = 500,
            SendsPerHour = 10000
        });
        var service = new AzureEmailService(settings, logger, new EmailSendGate(settings));
        if (sendCore != null) service.ClientFactory = _ => new StubAzureClient(sendCore);
        return service;
    }

    private sealed class StubAzureClient : EmailClient
    {
        private readonly Func<EmailMessage, Task<string>> _sendCore;
        public StubAzureClient(Func<EmailMessage, Task<string>> sendCore) => _sendCore = sendCore;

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

    private static SesEmailService NewSes(ILogger<SesEmailService> logger, Exception answer)
    {
        var options = Options.Create(new EmailSettings
        {
            Ses = new SesSettings { AccessKeyId = "test", SecretAccessKey = "test", UseTenants = false }
        });
        return new SesEmailService(options, new SesTenants(options, NullLogger<SesTenants>.Instance), new SesPacer(options), logger)
        {
            ClientFactory = () => new RefusingSes(answer)
        };
    }

    private sealed class RefusingSes : AmazonSimpleEmailServiceV2Client
    {
        private readonly Exception _answer;
        public RefusingSes(Exception answer) : base(new BasicAWSCredentials("test", "test"), RegionEndpoint.CACentral1) => _answer = answer;

        public override Task<SendEmailResponse> SendEmailAsync(SendEmailRequest request, CancellationToken cancellationToken = default) =>
            Task.FromException<SendEmailResponse>(_answer);
    }

    private static SendGridEmailService NewSendGrid(ILogger<SendGridEmailService> logger, StubSendGridClient client, string apiKey = "SG.test-key-b31")
    {
        var settings = Options.Create(new EmailSettings
        {
            Provider = "SendGrid",
            SendGridApiKey = apiKey,
            FromEmail = "no-reply@example.test",
            FromName = "iPro"
        });
        return new SendGridEmailService(settings, logger) { ClientFactory = _ => client };
    }

    private sealed class StubSendGridClient : ISendGridClient
    {
        public HttpStatusCode Status { get; init; } = HttpStatusCode.Accepted;
        public string Body { get; init; } = string.Empty;
        public Exception? Throw { get; init; }
        public List<SendGridMessage> Sent { get; } = new();

        public string UrlPath { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string MediaType { get; set; } = string.Empty;

        public System.Net.Http.Headers.AuthenticationHeaderValue AddAuthorization(KeyValuePair<string, string> header) =>
            new("Bearer", "test");

        public Task<SendGrid.Response> MakeRequest(HttpRequestMessage request, CancellationToken cancellationToken = default) =>
            Task.FromResult(Answer());

        public Task<SendGrid.Response> RequestAsync(BaseClient.Method method, string? requestBody = null,
            string? queryParams = null, string? urlPath = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Answer());

        public Task<SendGrid.Response> SendEmailAsync(SendGridMessage msg, CancellationToken cancellationToken = default)
        {
            if (Throw != null) return Task.FromException<SendGrid.Response>(Throw);
            Sent.Add(msg);
            return Task.FromResult(Answer());
        }

        private SendGrid.Response Answer()
        {
            // Real headers: the success path reads X-Message-Id.
            var carrier = new HttpResponseMessage(Status);
            carrier.Headers.TryAddWithoutValidation("X-Message-Id", "stub-message-id");
            return new SendGrid.Response(Status, new StringContent(Body), carrier.Headers);
        }
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Add(formatter(state, exception));
    }

    private static string FindRepoFile(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(dir!, relative);
    }
}
