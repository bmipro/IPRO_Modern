using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Azure.Storage.Blobs;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IPRO.IntegrationTests;

// 683 (audit 2026-11-26) batch 20, group D: file storage, contact import, domain error wording, Google Calendar.
//   U01-12  the orphan report's addresses were the raw blob names, not the addresses uploads returned
//   U01-13  every upload re-created its container and re-set its privacy from the caller's flag
//   U01-14  a revoke Google refused (429, 5xx) counted as done, so the closed-account queue dropped it
//   U01-16  the domain error words were found in the host name Azure quotes
//   U01-21  ImportVCardAsync counted cards as imported and returned none
//   U01-22  unreadable cells skipped rows without a reason; dates read month first; an empty file was an error page
//   W09-08  the Google connect page showed raw exception text, and a timeout was the error page
//   W09-09  a Google account whose email could not be read was taken as the same account
public class Batch20StorageCalendarTests
{
    private static readonly string Connection =
        "DefaultEndpointsProtocol=https;AccountName=iprotest20;AccountKey=" + Convert.ToBase64String(new byte[32]) + ";EndpointSuffix=core.windows.net";

    // ---- U01-12 ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_listed_file_is_spelled_as_its_upload_returned_it()
    {
        var container = new BlobServiceClient(Connection).GetBlobContainerClient("portal-documents");
        var storage = Storage();
        foreach (var name in new[] { "0001aaaa_Invoice #12.pdf", "0001aaaa_100% done.pdf", "0001aaaa_what?.pdf", "0001aaaa_logo-mobile copy.png", "0001aaaa_plain.pdf" })
        {
            var uploaded = container.GetBlobClient(name).Uri.ToString();
            var listed = AzureBlobStorageService.ListedAddress(container, name);
            Assert.Equal(uploaded, listed);
            Assert.True(storage.IsOwnAddress(listed), listed);
        }
        // The raw name is not the stored spelling for a '#': the report compared them as text.
        Assert.NotEqual($"{container.Uri}/0001aaaa_Invoice #12.pdf", AzureBlobStorageService.ListedAddress(container, "0001aaaa_Invoice #12.pdf"));
    }

    // ---- U01-13 ---------------------------------------------------------------------------------------------

    [Fact]
    public void Every_container_the_app_uploads_to_has_one_privacy_and_others_are_refused()
    {
        Assert.False(AzureBlobStorageService.CheckedAccess("agent-photos", isPrivate: false));
        Assert.False(AzureBlobStorageService.CheckedAccess("website-gallery", isPrivate: false));
        Assert.True(AzureBlobStorageService.CheckedAccess("portal-documents", isPrivate: true));
        Assert.True(AzureBlobStorageService.CheckedAccess("agent-documents", isPrivate: true));
        Assert.True(AzureBlobStorageService.CheckedAccess("db-backups", isPrivate: true));

        // A wrong flag never changes a container's privacy: a private one asked for as public is refused.
        Assert.Throws<InvalidOperationException>(() => AzureBlobStorageService.CheckedAccess("portal-documents", isPrivate: false));
        Assert.Throws<InvalidOperationException>(() => AzureBlobStorageService.CheckedAccess("agent-photos", isPrivate: true));
        // A container not in the table is refused.
        Assert.Throws<InvalidOperationException>(() => AzureBlobStorageService.CheckedAccess("client-secrets", isPrivate: false));
    }

    [Fact]
    public void The_table_holds_every_container_the_report_scans_and_the_backups()
    {
        foreach (var (container, _) in BlobReferences.Containers)
        {
            Assert.True(AzureBlobStorageService.ContainerIsPrivate.ContainsKey(container), container);
        }
        Assert.True(AzureBlobStorageService.ContainerIsPrivate[IPRO.Scheduler.DatabaseDumpJob.ContainerName]);
    }

    [Fact]
    public async Task An_upload_to_an_unknown_container_is_refused_before_storage_is_called()
    {
        var storage = Storage();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            storage.UploadAsync(new MemoryStream(new byte[] { 1, 2, 3 }), "a.pdf", "client-secrets", "application/pdf", isPrivate: false));
    }

    [Fact]
    public void An_upload_sets_its_container_up_once_per_process()
    {
        var source = Read("src/IPRO.Utility/BlobStorageService.cs");
        Assert.Contains("if (!_ensured.ContainsKey(containerName))", source);
        Assert.Contains("_ensured[containerName] = true;", source);
    }

    // ---- U01-14 ---------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]          // invalid_token: already revoked or expired
    [InlineData(HttpStatusCode.OK, false)]
    public async Task A_revoke_google_could_not_do_yet_is_an_error_and_a_final_answer_is_not(HttpStatusCode status, bool throws)
    {
        var google = new GoogleAnswers { Revoke = status };
        var service = GoogleService(google);
        if (throws)
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => service.RevokeTokenAsync("refresh-token"));
        }
        else
        {
            await service.RevokeTokenAsync("refresh-token");
        }
        Assert.Equal(1, google.RevokeCalls);
    }

    [Fact]
    public async Task A_closed_accounts_revocation_is_kept_when_google_is_busy()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        db.GoogleRevocations.Add(new GoogleRevocation { EncryptedRefreshToken = provider.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1").Protect("refresh-token") });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var google = new GoogleAnswers { Revoke = HttpStatusCode.ServiceUnavailable };
        await new IPRO.Scheduler.GoogleCalendarSyncJob(db, GoogleService(google), provider, new GrantAll(), NullLogger<IPRO.Scheduler.GoogleCalendarSyncJob>.Instance).RunAsync();
        db.ChangeTracker.Clear();

        var owed = await db.GoogleRevocations.SingleAsync();
        Assert.Equal(1, owed.Attempts);
        Assert.Equal(1, google.RevokeCalls);
    }

    // ---- U01-16 ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_word_in_the_domain_name_does_not_choose_the_message()
    {
        var conflict = DomainErrorTranslator.ToAgentMessage("Azure automation failed: 400 Bad Request: A CNAME record pointing from www.example.com to example-app.azurewebsites.net was not found.");
        Assert.DoesNotContain("already bound", conflict);

        var notFound = DomainErrorTranslator.ToAgentMessage("Azure automation failed: 400 Bad Request: A CNAME record pointing from www.notfoundplanning.ca to example-app.azurewebsites.net was not found.");
        Assert.DoesNotContain("could not be found", notFound);

        var disabled = DomainErrorTranslator.ToAgentMessage("Azure automation failed: 400 Bad Request: A CNAME record pointing from www.disabledadvice.ca to example-app.azurewebsites.net was not found.");
        Assert.DoesNotContain("being finalized", disabled);

        // Azure's own words still choose it.
        Assert.Contains("already bound", DomainErrorTranslator.ToAgentMessage("Azure automation failed: 409 Conflict: Hostname 'www.example.com' already exists."));
        Assert.Contains("being finalized", DomainErrorTranslator.ToAgentMessage("Azure domain automation is disabled. Set AzureDomainAutomation__Enabled=true."));
    }

    [Fact]
    public void A_message_returned_as_it_is_keeps_its_host_names()
    {
        var waiting = "Waiting for DNS propagation. Confirm the CNAME points to example-app.azurewebsites.net; IPRO will check again automatically within 5 minutes.";
        Assert.Equal(waiting, DomainErrorTranslator.ToAgentMessage(waiting));
        Assert.Equal("CNAME for (host) is missing", DomainErrorTranslator.WithoutHostNames("CNAME for www.example.com is missing"));
    }

    // ---- U01-21 ---------------------------------------------------------------------------------------------

    [Fact]
    public void The_vcard_import_that_saved_nothing_is_gone()
    {
        Assert.Null(typeof(IContactImporter).GetMethod("ImportVCardAsync"));
        Assert.Null(typeof(ContactImporter).GetMethod("ImportVCardAsync"));
    }

    // ---- U01-22 ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_row_with_an_unreadable_cell_is_named_by_its_row_not_skipped_in_silence()
    {
        var text = "First Name,Last Name,Email\r\n" +
                   "Pat,Lee,pat@example.test\r\n" +
                   "Ann,Roe,ann\"x@example.test\r\n" +
                   "Bo,Ng,bo@example.test\r\n";
        var result = await Importer().ImportCsvAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), 7);

        Assert.Equal((2, 0, 1), (result.Imported, result.Skipped, result.Errors));
        Assert.Equal(new[] { "Pat", "Bo" }, result.Clients.Select(c => c.FirstName));
        var message = Assert.Single(result.Messages);
        Assert.StartsWith("Row 3:", message);          // the file's own row: the heading is row 1
        Assert.Contains("quote mark", message);
    }

    [Theory]
    [InlineData("1970-04-03", 1970, 4, 3, false)]
    [InlineData("1970/04/03", 1970, 4, 3, false)]
    [InlineData("1970-04-03 00:00:00", 1970, 4, 3, false)]
    [InlineData("23/04/1970", 1970, 4, 23, false)]       // day first: 23 is no month
    [InlineData("04/23/1970", 1970, 4, 23, false)]       // month first: 23 is no month
    [InlineData("05/05/1970", 1970, 5, 5, false)]        // the same either way
    [InlineData("3 April 1970", 1970, 4, 3, false)]      // the month in words
    [InlineData("03/04/1970", 0, 0, 0, true)]            // 3 April or 4 March: not guessed
    [InlineData("3/4/70", 0, 0, 0, true)]
    [InlineData("13/14/1970", 0, 0, 0, false)]           // no such date
    [InlineData("1970-02-30", 0, 0, 0, false)]
    [InlineData("0/0/00", 0, 0, 0, false)]               // Outlook's empty birthday
    [InlineData("", 0, 0, 0, false)]
    public void A_date_of_birth_is_read_only_when_its_order_is_plain(string value, int year, int month, int day, bool ambiguous)
    {
        var parsed = ContactImporter.ParseBirthDate(value, out var unclear);
        Assert.Equal(year == 0 ? (DateTime?)null : new DateTime(year, month, day), parsed);
        Assert.Equal(ambiguous, unclear);
    }

    [Fact]
    public async Task A_date_that_could_be_either_order_is_left_blank_and_named()
    {
        var text = "First Name,Last Name,Email,Date of Birth\r\n" +
                   "Pat,Lee,pat@example.test,03/04/1970\r\n" +
                   "Bo,Ng,bo@example.test,23/04/1970\r\n";
        var result = await Importer().ImportCsvAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), 7);

        Assert.Equal((2, 0, 0), (result.Imported, result.Skipped, result.Errors));
        Assert.Null(result.Clients.Single(c => c.FirstName == "Pat").DateOfBirth);   // was 4 March
        Assert.Equal(new DateTime(1970, 4, 23), result.Clients.Single(c => c.FirstName == "Bo").DateOfBirth);
        var message = Assert.Single(result.Messages);
        Assert.StartsWith("Row 2:", message);
        Assert.Contains("03/04/1970", message);
    }

    [Fact]
    public async Task An_empty_file_is_answered_with_a_message()
    {
        var result = await Importer().ImportCsvAsync(new MemoryStream(Array.Empty<byte>()), 7);
        Assert.Equal((0, 0, 0), (result.Imported, result.Skipped, result.Errors));
        Assert.Equal(new[] { ContactImporter.EmptyFileMessage }, result.Messages);
        Assert.Empty(result.Clients);
    }

    // ---- W09-08 ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_timeout_at_google_during_connect_says_try_again_instead_of_the_error_page()
    {
        var controller = Calendar(null!, new ThrowingExchange(new HttpRequestException("The request timed out")), new EphemeralDataProtectionProvider(), 41, out var state);
        Assert.IsType<RedirectToActionResult>(await controller.Callback("code", state, null));
        Assert.Equal(IPRO.Web.Controllers.GoogleCalendarController.ConnectFailedMessage, controller.TempData["Error"]);
    }

    [Fact]
    public async Task Text_not_written_for_the_adviser_is_not_shown_to_the_adviser()
    {
        var controller = Calendar(null!, new ThrowingExchange(new InvalidOperationException("The instance of entity type 'GoogleCalendarConnection' cannot be tracked")), new EphemeralDataProtectionProvider(), 42, out var state);
        Assert.IsType<RedirectToActionResult>(await controller.Callback("code", state, null));
        Assert.Equal(IPRO.Web.Controllers.GoogleCalendarController.ConnectFailedMessage, controller.TempData["Error"]);
    }

    [Fact]
    public async Task A_sentence_written_for_the_adviser_is_still_shown()
    {
        var service = GoogleService(new GoogleAnswers { Token = HttpStatusCode.BadRequest });
        var controller = Calendar(null!, service, new EphemeralDataProtectionProvider(), 43, out var state);
        Assert.IsType<RedirectToActionResult>(await controller.Callback("code", state, null));
        Assert.Equal("Google rejected the authorization code. Please try connecting again.", controller.TempData["Error"]);
        Assert.True(GoogleCalendarService.IsForAdviser(GoogleCalendarService.ForAdviser("x")));
        Assert.False(GoogleCalendarService.IsForAdviser(new InvalidOperationException("x")));
    }

    // ---- W09-09 ---------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_google_account_whose_email_could_not_be_read_is_refused_and_nothing_changes()
    {
        await using var testDb = await TestDatabase.CreateAsync(applyLedgerGuard: false);
        await using var db = testDb.CreateContext();
        var provider = new EphemeralDataProtectionProvider();
        var agent = new AgentUser
        {
            UserName = $"b20d-{Guid.NewGuid():N}"[..20],
            Email = $"b20d-{Guid.NewGuid():N}"[..12] + "@example.test",
            FirstName = "Casey", LastName = "Calendar",
            DomainName = $"b20d-{Guid.NewGuid():N}"[..24],
            Country = "Canada", Province = "Ontario"
        };
        db.Add(agent);
        await db.SaveChangesAsync();
        var client = new Client { AgentUserId = agent.Id, FirstName = "Cal", LastName = "Client", Email = $"cal-{Guid.NewGuid():N}"[..12] + "@example.test" };
        db.Add(client);
        await db.SaveChangesAsync();
        var followUp = new ClientFollowUp { ClientId = client.Id, Title = "Open review", DueAt = DateTime.Today.AddDays(3), GoogleEventId = "g-open" };
        db.Add(followUp);
        var tokens = provider.CreateProtector("IPRO.Web.GoogleCalendar.Tokens.v1");
        db.Add(new GoogleCalendarConnection
        {
            AgentUserId = agent.Id,
            GoogleAccountEmail = "old@example.test",
            EncryptedAccessToken = tokens.Protect("access-old"),
            EncryptedRefreshToken = tokens.Protect("refresh-old"),
            AccessTokenExpiresAt = DateTime.UtcNow.AddHours(1)
        });
        db.Add(new ExternalCalendarEvent { AgentUserId = agent.Id, GoogleEventId = "g-copy", Title = "Dentist", StartAt = DateTime.Today });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = Calendar(db, new EmailUnread(), provider, agent.Id, out var state);
        Assert.IsType<RedirectToActionResult>(await controller.Callback("code", state, null));
        Assert.Equal(IPRO.Web.Controllers.GoogleCalendarController.AccountUnreadMessage, controller.TempData["Error"]);

        db.ChangeTracker.Clear();
        var connection = await db.GoogleCalendarConnections.AsNoTracking().SingleAsync(c => c.AgentUserId == agent.Id);
        Assert.Equal("old@example.test", connection.GoogleAccountEmail);
        Assert.Equal("refresh-old", tokens.Unprotect(connection.EncryptedRefreshToken));
        Assert.Equal("g-open", (await db.ClientFollowUps.AsNoTracking().SingleAsync(f => f.Id == followUp.Id)).GoogleEventId);
        Assert.Equal(1, await db.ExternalCalendarEvents.CountAsync(e => e.AgentUserId == agent.Id));
    }

    // ---- harness --------------------------------------------------------------------------------------------

    private static AzureBlobStorageService Storage()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Azure:StorageConnectionString"] = Connection,
            ["Azure:StorageAccountName"] = "iprotest20",
        }).Build();
        return new AzureBlobStorageService(configuration, NullLogger<AzureBlobStorageService>.Instance);
    }

    private static ContactImporter Importer() => new(NullLogger<ContactImporter>.Instance);

    private static GoogleCalendarService GoogleService(GoogleAnswers google) =>
        new(new Factory(google), Options.Create(new GoogleCalendarSettings { ClientId = "client-id", ClientSecret = "secret" }), NullLogger<GoogleCalendarService>.Instance);

    private static IPRO.Web.Controllers.GoogleCalendarController Calendar(IPRODbContext db, IGoogleCalendarService google, IDataProtectionProvider provider, int agentId, out string state)
    {
        var controller = new IPRO.Web.Controllers.GoogleCalendarController(db, google, new GrantAll(), new ConfigurationBuilder().Build(), provider);
        var ctx = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, agentId.ToString()) }, "test"))
        };
        controller.ControllerContext = new ControllerContext { HttpContext = ctx };
        controller.TempData = new Microsoft.AspNetCore.Mvc.ViewFeatures.TempDataDictionary(ctx, new NoTempData());
        state = provider.CreateProtector("IPRO.Web.GoogleCalendar.State.v1").Protect($"{agentId}|{DateTime.UtcNow.Ticks}");
        return controller;
    }

    [Fact]
    public void A_lapsed_adviser_can_still_disconnect_google_calendar()
    {
        Assert.True(IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataWithdrawal("/GoogleCalendar/Disconnect"));
        Assert.True(IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataWithdrawal("/googlecalendar/disconnect"));
        Assert.False(IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataWithdrawal("/GoogleCalendar/Connect"));
        Assert.True(IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataWithdrawal("/CalendarLink/Remove"));   // 774
        Assert.False(IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataWithdrawal("/CalendarLink/Replace"));
        Assert.False(IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataWithdrawal("/CalendarLink/Create"));
        Assert.False(IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataWithdrawal("/GoogleCalendar/Callback"));
        Assert.Contains("|| IPRO.Web.Infrastructure.BillingGatePaths.IsOwnDataWithdrawal(path);", Read("src/IPRO.Web/Infrastructure/PortalAccessGate.cs"));
    }

    [Fact]
    public void The_client_import_names_unreadable_rows_and_an_empty_file()
    {
        var source = Read("src/IPRO.Web/Controllers/ClientsController.cs");
        Assert.Contains("if (result.Messages.Contains(ContactImporter.EmptyFileMessage))", source);
        Assert.Contains("{tooLongNote}{rowNotes}\";", source);
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }

    // Google's token, userinfo and revoke endpoints, each answering with the status the test sets.
    private sealed class GoogleAnswers : HttpMessageHandler
    {
        public HttpStatusCode Revoke { get; init; } = HttpStatusCode.OK;
        public HttpStatusCode Token { get; init; } = HttpStatusCode.OK;
        public int RevokeCalls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/revoke", StringComparison.Ordinal))
            {
                RevokeCalls++;
                var body = Revoke == HttpStatusCode.BadRequest ? "{\"error\":\"invalid_token\"}" : "{}";
                return Task.FromResult(new HttpResponseMessage(Revoke) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }
            if (path.EndsWith("/token", StringComparison.Ordinal))
            {
                var body = Token == HttpStatusCode.OK
                    ? "{\"access_token\":\"access-1\",\"refresh_token\":\"refresh-1\",\"expires_in\":3600,\"scope\":\"https://www.googleapis.com/auth/calendar.events https://www.googleapis.com/auth/userinfo.email\"}"
                    : "{\"error\":\"invalid_grant\"}";
                return Task.FromResult(new HttpResponseMessage(Token) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class Factory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public Factory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }

    private abstract class StubGoogle : IGoogleCalendarService
    {
        public string BuildAuthorizationUrl(string redirectUri, string state) => throw new NotSupportedException();
        public abstract Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri);
        public Task<(string AccessToken, DateTime ExpiresAt)> RefreshAccessTokenAsync(string refreshToken) => throw new NotSupportedException();
        public Task<GoogleEventListResult> ListEventsAsync(string accessToken, string calendarId, string? syncToken) => throw new NotSupportedException();
        public Task<string> CreateEventAsync(string accessToken, string calendarId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => throw new NotSupportedException();
        public Task UpdateEventAsync(string accessToken, string calendarId, string googleEventId, string title, DateTime localStart, DateTime? localEnd, TimeZoneInfo zone) => throw new NotSupportedException();
        public Task DeleteEventAsync(string accessToken, string calendarId, string googleEventId) => throw new NotSupportedException();
        public Task RevokeTokenAsync(string token) => Task.CompletedTask;
    }

    private sealed class ThrowingExchange : StubGoogle
    {
        private readonly Exception _error;
        public ThrowingExchange(Exception error) => _error = error;
        public override Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri) => Task.FromException<GoogleTokenResult>(_error);
    }

    // Google's userinfo call failed: the exchange worked, but the account's email is empty.
    private sealed class EmailUnread : StubGoogle
    {
        public override Task<GoogleTokenResult> ExchangeCodeAsync(string code, string redirectUri) =>
            Task.FromResult(new GoogleTokenResult("access-new", "refresh-new", DateTime.UtcNow.AddHours(1), string.Empty));
    }

    private sealed class GrantAll : IPRO.Business.Interfaces.IPackageEntitlementService
    {
        public Task<IPRO.Business.Interfaces.PackageFeatureAccess> GetAccessAsync(int agentId, string featureCode) =>
            Task.FromResult(new IPRO.Business.Interfaces.PackageFeatureAccess { FeatureCode = featureCode, IsIncluded = true });
        public Task<bool> HasAccessAsync(int agentId, string featureCode) => Task.FromResult(true);
        public Task<Dictionary<int, bool>> HasAccessBulkAsync(IEnumerable<int> agentIds, string featureCode) =>
            Task.FromResult(agentIds.Distinct().ToDictionary(a => a, _ => true));
        public Task<bool> IsAccessGatedAsync(int agentId) => Task.FromResult(false);
    }

    private sealed class NoTempData : Microsoft.AspNetCore.Mvc.ViewFeatures.ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
        public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
    }
}
