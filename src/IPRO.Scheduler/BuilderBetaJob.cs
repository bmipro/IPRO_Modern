using System.Net.Http.Json;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Utility;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// 585: the housekeeping of the new builder (Beta), every ten minutes.
//   1. Erasures: an adviser deleted from iPro may have a draft in the builder (AgentDataEraser queued
//      it). The builder is asked to erase it, with the key the two share, until it says it has.
//   2. Looks: a "See it on my site" whose hour is over is dropped, pictures and all.
//   3. Passes and sessions over for a day are deleted (only their hashes were ever kept).
// One run at a time: a run still erasing (30 seconds a call while the builder is down) is never joined
// by the next one asking again for the same erasures.
// 683 (audit 2026-11-26, X05-05): by a gate in the process (OneRunAtATime, in DomainAutomationJob.cs), so a copy
// that finds a run under way is skipped at once instead of holding a background worker for ten minutes, as it did
// under Hangfire's DisableConcurrentExecution; the next run is ten minutes away and there are no retries.
[Hangfire.AutomaticRetry(Attempts = 0)]
public class BuilderBetaJob
{
    private readonly IPRODbContext _db;
    private readonly IBlobStorageService _blob;
    private readonly IHttpClientFactory _http;
    private readonly IConfiguration _configuration;
    private readonly ILogger<BuilderBetaJob> _logger;

    // The gate this run uses when a test gives one; otherwise the app's own for its database.
    internal SemaphoreSlim? RunGate { get; init; }

    // 683 (audit 2026-11-26, X04-01): the client the erase call is sent on. Program.cs sets it up to follow no
    // redirect (AllowAutoRedirect = false, as the builder's own client to iPro): followed, a redirect would carry
    // the shared key to whatever host it names (.NET drops only the Authorization header on the way).
    public const string BuilderClientName = "builder-erase";
    // The builder's answer is one short line of JSON; a page of anything else is not read past this.
    internal const int MaxAnswerBytes = 64 * 1024;

    public BuilderBetaJob(IPRODbContext db, IBlobStorageService blob, IHttpClientFactory http, IConfiguration configuration, ILogger<BuilderBetaJob> logger)
    {
        _db = db; _blob = blob; _http = http; _configuration = configuration; _logger = logger;
    }

    public async Task RunAsync()
    {
        var gate = RunGate ?? OneRunAtATime.For("builder-beta", _db);
        if (!await gate.WaitAsync(0))
        {
            _logger.LogWarning("The builder housekeeping run was skipped: the run before it is still going. The next one is in ten minutes.");
            return;
        }
        try
        {
            await RunOnceAsync();
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RunOnceAsync()
    {
        var now = DateTime.UtcNow;
        await EraseAsync(now);

        // 811 (decision 86): with Builder:ForEveryone on, an adviser who has no switch of their own is given the
        // builder (a new account gets its row at sign-up; this catches everyone who was here before the setting).
        if (BuilderBeta.ForEveryone(_configuration[BuilderBeta.ForEveryoneSetting]))
        {
            var given = await BuilderBeta.GiveToEveryoneAsync(_db);
            if (given > 0) _logger.LogInformation("The builder is on for everyone: {Count} adviser(s) were given it", given);
        }

        var dropped = await BuilderImportService.DropStalePreviewsAsync(_db, _blob, now);
        if (dropped > 0) _logger.LogInformation("Dropped {Count} builder look(s) whose hour was over", dropped);

        await _db.WebsiteBuilderSessions.Where(s => s.ExpiresAt < now.AddDays(-1)).ExecuteDeleteAsync();
    }

    // 683 (audit 2026-11-26, W09-14): https anywhere; plain http only to this computer (a developer's own builder).
    public static bool SendsKeySafely(Uri builderAddress) =>
        builderAddress.Scheme == Uri.UriSchemeHttps || (builderAddress.Scheme == Uri.UriSchemeHttp && builderAddress.IsLoopback);

    // 683 (X04-01): the builder's answer to an erasure it carried out: { "erased": true }.
    internal static bool SaysErased(string body)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(body);
            return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && json.RootElement.TryGetProperty("erased", out var erased)
                && erased.ValueKind == System.Text.Json.JsonValueKind.True;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private async Task EraseAsync(DateTime now)
    {
        var owed = await _db.BuilderTenantErasures.OrderBy(e => e.Id).Take(50).ToListAsync();
        if (owed.Count == 0) return;
        var baseUrl = _configuration["Builder:BaseUrl"]?.Trim().TrimEnd('/');
        var key = _configuration["Builder:ServiceKey"] ?? string.Empty;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var builderAddress) || key.Length < 32)
        {
            _logger.LogWarning("{Count} builder erasure(s) are waiting: Builder:BaseUrl or Builder:ServiceKey is not set", owed.Count);
            return;
        }
        // 683 (audit 2026-11-26, W09-14): the shared key goes over https, or to this computer only, the rule
        // WebsiteBuilderController.BuilderBaseUrl holds the portal to. The job read the setting itself and took any address.
        if (!SendsKeySafely(builderAddress))
        {
            _logger.LogWarning("{Count} builder erasure(s) are waiting: Builder:BaseUrl must begin https:// (http:// only for a builder on this computer)", owed.Count);
            return;
        }

        using var client = _http.CreateClient(BuilderClientName);
        client.Timeout = TimeSpan.FromSeconds(30);
        client.MaxResponseContentBufferSize = MaxAnswerBytes;
        var eraseAddress = new Uri($"{baseUrl}/internal/erase");
        foreach (var erasure in owed)
        {
            string? error = null;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, eraseAddress) { Content = JsonContent.Create(new { tenant = erasure.Tenant }) };
                request.Headers.Add("X-Ipro-Service-Key", key);
                using var response = await client.SendAsync(request);
                // 683 (X04-01): done only on the builder's own word: 200 from the address asked, saying erased = true
                // (what it answers also for an adviser it holds nothing of). Any 2xx used to count, so a sign-in or
                // parking page reached through a redirect recorded an erasure that never happened.
                if (response.RequestMessage?.RequestUri is { } answeredBy && answeredBy != eraseAddress) error = "The builder's address answered with a redirect to another address; the erasure was not taken as done.";
                else if (response.StatusCode != System.Net.HttpStatusCode.OK) error = $"The builder answered {(int)response.StatusCode}.";
                else if (!SaysErased(await response.Content.ReadAsStringAsync())) error = "The builder answered 200 without saying the draft was erased.";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                error = "The builder could not be reached: " + ex.Message;
            }

            if (error == null)
            {
                _db.BuilderTenantErasures.Remove(erasure);
                _logger.LogInformation("The builder erased a deleted adviser's draft");
            }
            else
            {
                erasure.Attempts++;
                erasure.LastAttemptAt = now;
                erasure.LastError = error.Length <= 300 ? error : error[..300];
                _logger.LogWarning("A builder erasure is still owed (attempt {Attempts}): {Error}", erasure.Attempts, erasure.LastError);
            }
            await _db.SaveChangesAsync();
        }
    }
}
