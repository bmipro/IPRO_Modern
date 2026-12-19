using System.Net;
using IPRO.Business.Services;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Infrastructure;

// 767 (decision 70): collects the virus scanner's answers for the files still waiting. An infected file is blocked for
// everybody, the document request it answered asks for it again, and the adviser is told, and the client when it was
// theirs. iPro never deletes the file: the adviser or the client can, and a wrong answer can be put right.
public class FileScanJob
{
    internal const int BatchSize = 200;
    internal const int NoticesAnHour = 10;
    private const string Notice = "infected-file";

    private readonly IPRODbContext _db;
    private readonly IBlobStorageService _blob;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<FileScanJob> _logger;

    public FileScanJob(IPRODbContext db, IBlobStorageService blob, IEmailService email, IConfiguration configuration, ILogger<FileScanJob> logger)
    {
        _db = db;
        _blob = blob;
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    [Hangfire.DisableConcurrentExecution(timeoutInSeconds: 10 * 60)]
    public Task RunAsync() => RunAsync(DateTime.UtcNow);

    internal async Task RunAsync(DateTime nowUtc)
    {
        if (!_blob.ScansFiles) return;

        foreach (var file in await InfectedAsync(_db.PortalDocuments, nowUtc))
        {
            try { await ClientFileAsync(file, nowUtc); }
            catch (Exception ex) { _logger.LogError(ex, "Infected portal document {DocumentId} is blocked, but telling people failed", file.Id); }
        }
        foreach (var file in await InfectedAsync(_db.AgentDocuments, nowUtc))
        {
            try { await AdviserFileAsync(file, nowUtc); }
            catch (Exception ex) { _logger.LogError(ex, "Infected adviser document {DocumentId} is blocked, but telling the adviser failed", file.Id); }
        }
    }

    // Saves the answers of the waiting files, oldest first, and gives back those just found infected.
    private async Task<List<T>> InfectedAsync<T>(DbSet<T> files, DateTime nowUtc) where T : class, IScannedFile
    {
        var infected = new List<T>();
        var waiting = await files.AsNoTracking().Where(f => f.ScanStatus == FileScanStatus.Pending).OrderBy(f => f.Id).Take(BatchSize).ToListAsync();
        foreach (var file in waiting)
        {
            if (await FileScans.NowAsync(_db, _blob, file, nowUtc) != FileScanStatus.Infected) continue;
            var id = file.Id;
            var claimed = await files.Where(f => f.Id == id && f.ScanStatus == FileScanStatus.Pending)
                .ExecuteUpdateAsync(f => f.SetProperty(x => x.ScanStatus, FileScanStatus.Infected).SetProperty(x => x.ScannedAt, nowUtc));
            if (claimed == 1) infected.Add(file);
        }
        return infected;
    }

    private async Task ClientFileAsync(PortalDocument file, DateTime nowUtc)
    {
        _db.ChangeTracker.Clear();
        var client = await _db.Clients.Include(c => c.AgentUser).FirstOrDefaultAsync(c => c.Id == file.ClientId);
        if (client?.AgentUser == null) return;
        _logger.LogWarning("A virus was found in portal document {DocumentId} of client {ClientId}", file.Id, client.Id);

        var askedAgain = await AskAgainAsync(file, nowUtc);
        var name = $"{client.FirstName} {client.LastName}".Trim();
        // 779-09: the adviser's hour of notices holds back the adviser's email only. It used to end the whole step,
        // so the client who uploaded the file was not told either.
        if (await AdviserSendAllowances.TryTakeHourlyAsync(_db, client.AgentUserId, Notice, NoticesAnHour, nowUtc))
        {
            var who = file.UploadedByClient ? $"that <strong>{Encode(name)}</strong> uploaded" : $"that you shared with <strong>{Encode(name)}</strong>";
            await TellAdviserAsync(client.AgentUser, $"A virus was found in the file \"{Encode(file.FileName)}\" {who} in your client portal.",
                askedAgain ? "Your document request asks the client for it again." : null,
                $"/Clients/Details/{client.Id}", "Open the client record");
        }

        if (!file.UploadedByClient || client.PortalActivatedAt == null || DocumentRequestEmails.WhyNot(client) != null) return;
        var adviser = client.AgentUser;
        var business = AdviserSender.BusinessName(adviser);
        var link = ClientPortalUrls.LoginUrl(await ClientPortalUrls.GetBaseUrlAsync(_db, client.AgentUserId, _configuration), client.AgentUserId, _configuration);
        var html = ClientLetter.Html(adviser, client.FirstName, new[]
            {
                $"A virus was found in the file \"{Encode(file.FileName)}\" you uploaded to your client portal, so nobody can open it.",
                "Please check your computer or phone with your antivirus program, then upload a clean copy."
            },
            "Open my client portal", link, ClientLetter.QuestionsLine(adviser), heading: business, accent: ClientLetter.Green);
        var sent = await _email.SendDetailedAsync(client.Email, name, "A file you uploaded could not be accepted", html,
            customArgs: AdviserSender.Tags(adviser, EmailStreams.Notify, AdviserSender.ForClient(client.Id)),
            replyToEmail: AdviserSender.ReplyToEmail(adviser), replyToName: AdviserSender.ReplyToName(adviser));
        if (!sent.Success) _logger.LogWarning("The infected-file email to client {ClientId} was not sent: {Message}", client.Id, sent.DetailOrMessage);
    }

    // The item the file answered waits again, unless another file that is not infected answers it too.
    private async Task<bool> AskAgainAsync(PortalDocument file, DateTime nowUtc)
    {
        if (file.DocumentRequestItemId is not { } itemId) return false;
        var item = await _db.ClientDocumentRequestItems.Include(i => i.ClientDocumentRequest).ThenInclude(r => r.Items).FirstOrDefaultAsync(i => i.Id == itemId);
        if (item == null || item.Status == DocumentRequestItemStatus.Waiting || item.ClientDocumentRequest.Status == DocumentRequestStatus.Closed) return false;
        if (await _db.PortalDocuments.AsNoTracking().AnyAsync(d => d.DocumentRequestItemId == itemId && d.ScanStatus != FileScanStatus.Infected)) return false;
        DocumentRequests.AskAgain(item.ClientDocumentRequest, item, "a virus was found in the file, please send a clean copy", nowUtc);
        await _db.SaveChangesAsync();
        return true;
    }

    private async Task AdviserFileAsync(AgentDocument file, DateTime nowUtc)
    {
        _logger.LogWarning("A virus was found in document {DocumentId} of adviser {AdviserId}", file.Id, file.AgentUserId);
        var adviser = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == file.AgentUserId);
        if (adviser == null || !await AdviserSendAllowances.TryTakeHourlyAsync(_db, adviser.Id, Notice, NoticesAnHour, nowUtc)) return;
        await TellAdviserAsync(adviser, $"A virus was found in the file \"{Encode(file.FileName)}\" in your Documents.",
            "Please check your computer with your antivirus program, delete the file in iPro and upload a clean copy.", "/Documents", "Open Documents");
    }

    private async Task TellAdviserAsync(AgentUser adviser, string what, string? next, string path, string button)
    {
        if (string.IsNullOrWhiteSpace(adviser.Email)) return;
        var link = PortalUrlHelper.GetAgentPortalBaseUrl(_configuration) + "/portal" + path;
        var html = $"""
            <div style="font-family:Arial,sans-serif;max-width:640px;margin:auto;color:#17223a">
              <div style="padding:22px;background:#b42318;color:white"><h1 style="margin:0;font-size:22px">A file was blocked</h1></div>
              <div style="padding:24px;border:1px solid #dce4ef;border-top:0">
                <p>{what}</p>
                <p>iPro has blocked it: nobody can open it.{(next == null ? "" : " " + next)}</p>
                <p><a href="{link}" style="display:inline-block;padding:11px 18px;background:#1457d9;color:white;text-decoration:none;border-radius:6px">{button}</a></p>
              </div>
            </div>
            """;
        var sent = await _email.SendDetailedAsync(adviser.Email, $"{adviser.FirstName} {adviser.LastName}".Trim(), "A file was blocked: a virus was found in it", html);
        if (!sent.Success) _logger.LogWarning("The infected-file email to adviser {AdviserId} was not sent: {Message}", adviser.Id, sent.DetailOrMessage);
    }

    private static string Encode(string? text) => WebUtility.HtmlEncode(text ?? string.Empty);
}
