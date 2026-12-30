using System.Security.Cryptography;
using System.Text;
using IPRO.Business.Interfaces;
using IPRO.Business.SiteImport;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Utility;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

// 585: the doors iPro opens to the builder's SERVER, never to a browser (CONTRACT.md section 11). Each
// call carries the secret the two servers share (X-Ipro-Service-Key, Builder:ServiceKey): without it
// these addresses do not exist. Then, as a bearer token, the one-time pass the adviser's browser brought
// to the builder, or the session the builder got for it; nothing here reads a cookie or answers a
// signed-in adviser. A session stands while the Beta is on, the account is open, and the adviser's
// package still includes their website and their billing is in order.
//
//   POST builder-api/session    the pass, traded for a session (once; ten minutes)
//   GET  builder-api/session    whether the session still stands
//   GET  builder-api/handover   a new hand-over of the adviser's site as it is now: the package
//   POST builder-api/preview    "See it on my site": a look at the draft through the site's own design
//   POST builder-api/return     "Send to iPro": the draft, waiting for review; nothing on the site changes
//
// Only the builder's server calls here, from one address, so iPro's limit per address does not count
// these (IpRateLimiting's EndpointWhitelist); the builder limits each customer's calls itself.
[AllowAnonymous]
[IgnoreAntiforgeryToken]
[Route("builder-api")]
public class BuilderApiController : Controller
{
    public const string ServiceKeyHeader = "X-Ipro-Service-Key";
    // iPro TODO 753: where the browser posted the pass to the builder from (its Origin, else its Referer), as the
    // builder saw it. A builder older than 753 sends none (it took a pass only from iPro's own address).
    public const string PostedFromHeader = "X-Ipro-Pass-Posted-From";
    // The contract's 40 MB and a little room.
    private const long BodyLimit = BuilderContract.MaxZipBytes + 1024 * 1024;
    private const string Ended = "Your session has ended. Open the builder again from My Website.";

    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IConfiguration _configuration;
    private readonly IServiceProvider _services;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<BuilderApiController> _logger;

    public BuilderApiController(IPRODbContext db, IPackageEntitlementService entitlements, IConfiguration configuration,
        IServiceProvider services, IWebHostEnvironment environment, ILogger<BuilderApiController> logger)
    {
        _db = db;
        _entitlements = entitlements;
        _configuration = configuration;
        _services = services;
        _environment = environment;
        _logger = logger;
    }

    private string PortalBase => WebAppUrlHelper.GetWebAppBaseUrl(_configuration);

    // iPro TODO 753: the portal address a session's adviser signed in on (WebsiteBuilderSession.PortalOrigin), for the
    // links that need their sign-in; iPro's own for a session from before.
    private string PortalOf(WebsiteBuilderSession session) => BuilderPortalOrigin.Of(session.PortalOrigin) ?? PortalBase;

    [HttpPost("session")]
    public async Task<IActionResult> Open()
    {
        if (!FromTheBuilder()) return NotFound();
        var now = DateTime.UtcNow;
        var postedFrom = Request.Headers[PostedFromHeader].ToString().Trim();
        var (granted, refusal) = await BuilderBeta.RedeemPassAsync(_db, Bearer(), now, postedFrom.Length > 0 ? postedFrom : null);
        if (granted == null) return Problem401(refusal);
        var agent = granted.Agent;
        if (await NotIncludedAsync(agent.Id) is { } notIncluded)
        {
            granted.Session.EndedAt = now;
            await _db.SaveChangesAsync();
            return Problem401(notIncluded);
        }
        var adviser = !string.IsNullOrWhiteSpace(agent.CompanyName) ? agent.CompanyName.Trim()
            : !string.IsNullOrWhiteSpace(granted.Site.SiteTitle) ? granted.Site.SiteTitle.Trim()
            : $"{agent.FirstName} {agent.LastName}".Trim();
        // 613: the builder's iPro bar names the site and the address its clients are shown (AgentSiteAddress),
        // in the adviser's own portal colour, with Help into iPro's guide.
        var siteName = (granted.Site.SiteTitle ?? string.Empty).Trim();
        var address = await AgentSiteAddress.HostAsync(_db, agent.Id, agent.DomainName);
        var accent = (agent.PortalAccentColor ?? string.Empty).Trim().ToLowerInvariant();
        _logger.LogInformation("Builder session opened for agent {AgentId} ({Kind})", agent.Id, granted.Session.StartFresh ? "start again" : "open");
        // 808 (contract v0.6, section 11 steps 2 and 2a): the designs this adviser may choose, and where the site's
        // look stands among them. Builder:DesignsOff leaves both out: the builder then shows no design controls and
        // returns as before.
        var designs = _configuration.GetValue<bool>("Builder:DesignsOff") ? null : await SiteDesigns.CatalogAsync(_db, agent, SiteDesigns.MaxItems);
        var look = BuilderBeta.Look(granted.Site, agent);
        if (designs != null) SiteDesigns.WithChoice(look, SiteDesigns.Current(granted.Site, designs));
        // 812: the announcement bar, when the site shows one (switched on, with words, in the package): the same
        // three conditions as the live site's (PublicWebsiteController.AnnouncementBarForAsync).
        var announcement = BuilderBeta.Announcement(granted.Site);
        if (announcement != null && await _entitlements.HasAccessAsync(agent.Id, PackageFeatureCodes.AnnouncementBar)) look["announcement"] = announcement;
        return Json(new
        {
            tenant = granted.Beta.Tenant,
            sessionToken = granted.Token,
            sessionExpiresAt = DateTime.SpecifyKind(granted.Session.ExpiresAt, DateTimeKind.Utc),
            // Where the site's newest hand-over stands: the builder continues a draft of it only while
            // it is "open" (CONTRACT.md section 11, step 2).
            current = new
            {
                handoverId = granted.Current.HandoverId,
                state = granted.Current.State,
                at = granted.Current.At.HasValue ? DateTime.SpecifyKind(granted.Current.At.Value, DateTimeKind.Utc) : (DateTime?)null
            },
            startFresh = granted.Session.StartFresh,
            adviser = adviser.Length <= 120 ? adviser : adviser[..120],
            publishing = granted.Beta.AdviserPublishes ? "adviser" : "staff",
            returnTo = PortalOf(granted.Session) + "/portal/Website",
            // iPro TODO 753: the address the adviser signed in on; the builder sends them back only there.
            portal = PortalOf(granted.Session),
            look,
            designs = designs == null ? null : SiteDesigns.Designs(designs),
            notInMenu = await BuilderBeta.NotInMenuAsync(_db, granted.Site.Id),
            site = siteName.Length <= 120 ? siteName : siteName[..120],
            address = address.Length <= 253 ? address : string.Empty,
            accent = PortalAccents.Contains(accent) ? accent : PortalAccents[0],
            help = PortalBase + HelpLinks.For("WebsiteBuilder", null).Url
        });
    }

    // 613: the portal's six colours (the portal's layout and AccountController); the first is its default.
    internal static readonly string[] PortalAccents = ["#1457d9", "#d9541f", "#1f7a4d", "#4b5563", "#7a1f3d", "#5b2f9e"];

    [HttpGet("session")]
    public async Task<IActionResult> Check()
    {
        if (!FromTheBuilder()) return NotFound();
        var (session, site, _) = await FindStandingSessionAsync();
        if (session == null || site == null) return Problem401(Ended);
        if (await NotIncludedAsync(site.AgentUserId) is { } notIncluded) return Problem401(notIncluded);
        return Json(new { sessionExpiresAt = DateTime.SpecifyKind(session.ExpiresAt, DateTimeKind.Utc) });
    }

    // 808 (contract v0.6, section 11 step 2a): how the site would look with a choice. The builder draws with the
    // answer and never works a look out itself, so the canvas shows what iPro's own pages would. Nothing is stored.
    [HttpPost("look")]
    public async Task<IActionResult> LookOf()
    {
        if (!FromTheBuilder()) return NotFound();
        var (session, site, _) = await FindStandingSessionAsync();
        if (session == null || site == null) return Problem401(Ended);
        if (await NotIncludedAsync(site.AgentUserId) is { } notIncluded) return Problem401(notIncluded);
        if (_configuration.GetValue<bool>("Builder:DesignsOff")) return NotFound();
        if (!BuilderSessionSignIn.TryTakeDesignLook($"{_db.Database.GetDbConnection().Database}:{site.Id}", DateTime.UtcNow))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "That is a lot of design changes in a minute. Wait a moment, then try again." });

        string body;
        using (var reader = new StreamReader(Request.Body, System.Text.Encoding.UTF8))
        {
            var buffer = new char[SiteDesigns.MaxChoiceJsonLength + 1];
            var read = await reader.ReadBlockAsync(buffer, 0, buffer.Length);
            body = new string(buffer, 0, read);
        }
        var choice = SiteDesigns.ReadChoice(body, out var unreadable);
        if (choice == null) return UnprocessableEntity(new { message = unreadable });
        var catalog = await SiteDesigns.CatalogAsync(_db, null);
        var problems = SiteDesigns.Problems(choice, catalog, SiteDesigns.PresentFont(site));
        if (problems.Count > 0) return UnprocessableEntity(new { message = problems[0] });
        return Json(new { look = SiteDesigns.LookFor(site, catalog.Find(choice.Template)!, choice) });
    }

    // A fresh hand-over (572) of the site as it is now. From then on the session works on it: only a
    // package of THIS hand-over is taken back (it is also the site's newest, so no older one can be).
    // 818 (decision 93): hostWords=true is how a builder says it shows and changes the words of a locked box; the
    // catalogue then gives them. A builder from before 818 does not ask, and gets the catalogue it has always had
    // (it refuses an entry with a key it does not know), so the two products can be released in either order.
    // businessKinds=true the same way: such a builder has wording for more kinds of business than the three financial
    // ones and is told which this is (SiteHandoverBuilder.KindFor); any other builder is told one of the three.
    [HttpGet("handover")]
    public async Task<IActionResult> Handover([FromQuery] bool hostWords = false, [FromQuery] bool businessKinds = false)
    {
        if (!FromTheBuilder()) return NotFound();
        var (session, site, _) = await FindStandingSessionAsync();
        if (session == null || site == null) return Problem401(Ended);
        var agentId = site.AgentUserId;
        if (await NotIncludedAsync(agentId) is { } notIncluded) return Problem401(notIncluded);
        var allowed = SiteHandoverService.AllowedBlockTypes(
            articles: (await _entitlements.GetAccessAsync(agentId, PackageFeatureCodes.Newsletters)).IsIncluded,
            blog: (await _entitlements.GetAccessAsync(agentId, PackageFeatureCodes.ManagedBlog)).IsIncluded,
            customForms: (await _entitlements.GetAccessAsync(agentId, PackageFeatureCodes.CustomForms)).IsIncluded);
        var capacity = await _entitlements.GetAccessAsync(agentId, PackageFeatureCodes.FileUploadCapacity);
        var blob = Storage();
        if (blob == null) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "iPro's file storage did not answer. Try again in a minute." });

        var full = await _db.AgentWebsites.AsNoTracking().Include(w => w.AgentUser).Include(w => w.Template).FirstAsync(w => w.Id == site.Id);
        var handover = await SiteHandoverService.BuildAsync(_db, blob, full, allowed, AgentStorage.LimitBytes(capacity.LimitValue), ReadStarterBannerAsync, ReadPortalImageAsync, hostWords, businessKinds);
        // 683 (audit 2026-11-26, W09-17): storage not answering is "try again in a minute" (503, as when there is no
        // storage at all), not a 422 that reads as something to change in the page editor first.
        if (handover.StorageDidNotAnswer) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "iPro's file storage did not answer. Try again in a minute." });
        if (!handover.CanHandOver)
        {
            _logger.LogInformation("Builder hand-over refused for agent {AgentId}: {Count} reason(s)", agentId, handover.Blockers.Count);
            return UnprocessableEntity(new
            {
                // 664: the old ending "In the page editor:" read as a sentence cut off.
                message = "Your website cannot be opened in the new builder yet. Nothing on it changed. What to change in the page editor first:",
                reasons = handover.Blockers
            });
        }

        var record = await SiteHandoverService.RecordAsync(_db, full, handover, BuilderBeta.CustomerIssuer);
        session.HandoverId = record.HandoverId;
        session.StartFresh = false;
        await _db.SaveChangesAsync();
        // What the adviser sent or looked at of an earlier hand-over can no longer be brought in (only the
        // newest hand-over can come back): it is withdrawn now rather than left waiting for nothing. My
        // Website's "Start again" says so before it is pressed.
        foreach (var older in await _db.WebsiteBuilderImports
                     .Where(i => i.AgentWebsiteId == site.Id && i.Source == WebsiteBuilderImportSources.Customer && i.HandoverId != record.HandoverId
                                 && (i.Status == WebsiteBuilderImportStatus.Pending || i.Status == WebsiteBuilderImportStatus.Preview))
                     .ToListAsync())
        {
            if (older.Status == WebsiteBuilderImportStatus.Preview) await BuilderImportService.DropPreviewAsync(_db, blob, older);
            else if (await BuilderImportService.DiscardAsync(_db, blob, older))
                _logger.LogInformation("Agent {AgentId}'s waiting package {ImportId} was withdrawn by a new hand-over", agentId, older.Id);
        }
        _logger.LogInformation("Builder hand-over {HandoverId} made for agent {AgentId}", record.HandoverId, agentId);
        return File(handover.Zip, "application/zip", handover.FileName);
    }

    [HttpPost("preview")]
    [RequestSizeLimit(BodyLimit)]
    public Task<IActionResult> Preview([FromQuery] string? page) => TakeAsync(preview: true, page);

    [HttpPost("return")]
    [RequestSizeLimit(BodyLimit)]
    public Task<IActionResult> Return() => TakeAsync(preview: false, null);

    private async Task<IActionResult> TakeAsync(bool preview, string? page)
    {
        if (!FromTheBuilder()) return NotFound();
        var (session, site, beta) = await FindStandingSessionAsync();
        if (session == null || site == null || beta == null) return Problem401(Ended);
        if (await NotIncludedAsync(site.AgentUserId) is { } notIncluded) return Problem401(notIncluded);

        // 683 (audit 2026-11-26, X05-03): a few packages at a time in the whole app, as gallery pictures are read one
        // at a time (GalleryImages.ProcessOneAtATimeAsync). One package is up to 40 MB as sent, again as the array
        // it is read from, and again as its pictures are taken out of it; the allowances below are per site, so
        // ten advisers pressing "See it on my site" in the same minute could together use more memory than the app
        // has, and the app that stops is every adviser's portal and every public website. A package that finds every
        // place taken waits IntakeWait, then is told to try again (503 with a sentence: the builder shows it to the
        // adviser as it shows iPro's other "try again in a minute" answers). Asked before the site's allowance, so
        // a busy answer does not use up one of its looks or sends.
        if (!await IntakeGate.WaitAsync(IntakeWait, HttpContext.RequestAborted))
        {
            _logger.LogWarning("A builder package for agent {AgentId} was turned away: {Slots} others were being taken in for {Seconds} seconds", site.AgentUserId, IntakeSlots, IntakeWait.TotalSeconds);
            Response.Headers.RetryAfter = "30";
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = Busy });
        }
        // The review of batch 31: the place is for the memory-heavy part only (reading the package and storing
        // it). TakeOneAsync gives it back itself once the package is stored; this gives it back when the request
        // ends before that (a refusal, an error). IntakePlace gives a place back once, whoever asks first.
        var place = new IntakePlace(IntakeGate);
        try
        {
            return await TakeOneAsync(preview, page, session, site, beta, place);
        }
        finally
        {
            place.GiveBack();
        }
    }

    // One place at the gate, given back exactly once however many times it is asked.
    private sealed class IntakePlace(SemaphoreSlim gate)
    {
        private int _givenBack;

        public void GiveBack()
        {
            if (Interlocked.Exchange(ref _givenBack, 1) == 0) gate.Release();
        }
    }

    // X05-03: how many packages are read and stored at once, and how long another waits for a place.
    public const int IntakeSlots = 3;
    public const string Busy = "iPro is busy taking in other advisers' sites just now. Nothing on your website changed. Try again in a minute.";
    private static readonly SemaphoreSlim SharedIntake = new(IntakeSlots, IntakeSlots);
    // The app's one gate and its wait; a test gives its own controller another, so it never holds up the real one.
    internal SemaphoreSlim IntakeGate { get; set; } = SharedIntake;
    internal TimeSpan IntakeWait { get; set; } = TimeSpan.FromSeconds(15);

    // One package. From reading it to storing it, it holds a place at the gate; what follows does not.
    private async Task<IActionResult> TakeOneAsync(bool preview, string? page, WebsiteBuilderSession session, AgentWebsite site, AgentBuilderBeta beta, IntakePlace place)
    {
        // iPro TODO 680 (audit G-4): a few looks a site a minute; each is up to 40 MB to read and store.
        if (preview && !BuilderSessionSignIn.TryTakeLook($"{_db.Database.GetDbConnection().Database}:{site.Id}", DateTime.UtcNow))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "That is a lot of looks in a minute. Wait a moment before the next look at your site." });
        // 683 (audit 2026-11-26, W09-04): and a few sends a site in ten minutes.
        if (!preview && !BuilderSessionSignIn.TryTakeSend($"{_db.Database.GetDbConnection().Database}:{site.Id}", DateTime.UtcNow))
            return StatusCode(StatusCodes.Status429TooManyRequests, new { message = "That is a lot of sends in a few minutes. Wait a few minutes, then send your site again. Nothing on your website changed." });

        var bytes = await ReadBodyAsync();
        if (bytes == null)
            return UnprocessableEntity(new { message = "Your site is larger than iPro takes in one go (40 MB of pictures). Remove some pictures and try again." });
        // A session works on one hand-over: a package of any other is not this session's to send.
        if (session.HandoverId.Length == 0 || BuilderPackageReader.PeekHandoverId(bytes) != session.HandoverId)
            return UnprocessableEntity(new { message = "This draft belongs to an earlier visit. Open the builder again from My Website." });
        // Its changes already went onto the website (and are there, or were put back): a second package of
        // it could not be told apart from what the first wrote. Opened again, the builder opens the site
        // as it is now and keeps this draft among its versions.
        if (await BuilderBeta.IsSpentAsync(_db, site.Id, session.HandoverId))
            return UnprocessableEntity(new { message = "The changes from this draft already went onto your website. To change it again, open the builder again from My Website: it opens your website as it is now and keeps this draft under History." });

        var capacity = await _entitlements.GetAccessAsync(site.AgentUserId, PackageFeatureCodes.FileUploadCapacity);
        var context = await BuilderImportService.ContextAsync(_db, site, AgentStorage.LimitBytes(capacity.LimitValue), session.HandoverId);
        // 808: with designs switched off, a session opened before the switch still shows them; its choice is refused
        // here with a sentence that says what to do. A package that left the look alone ("not changed") passes.
        if (_configuration.GetValue<bool>("Builder:DesignsOff")) context = context with { DesignsOff = true };
        var read = BuilderPackageReader.Read(bytes, context);
        if (!read.IsValid)
        {
            return UnprocessableEntity(new
            {
                message = preview ? "iPro cannot show this yet:" : "iPro cannot take this yet. Nothing on your website changed:",
                errors = read.Problems.Take(50).Select(p => new { page = p.Where, message = p.Message })
            });
        }

        var blob = Storage();
        if (blob == null) return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "iPro's file storage did not answer. Try again in a minute." });

        WebsiteBuilderImport import;
        try
        {
            // Stored as the adviser's, and a look as a look with its key, in one write.
            import = await BuilderImportService.StoreAsync(_db, blob, site, read, preview ? WebsiteBuilderImportSources.LookFileName : WebsiteBuilderImportSources.SentFileName, BuilderBeta.CustomerSender,
                preview ? WebsiteBuilderImportStatus.Preview : WebsiteBuilderImportStatus.Pending, WebsiteBuilderImportSources.Customer);
        }
        catch (Exception ex) when (ex is Azure.RequestFailedException or IOException or InvalidOperationException or DbUpdateException)
        {
            _logger.LogError(ex, "A package the builder sent for agent {AgentId} could not be stored", site.AgentUserId);
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "iPro could not store your pictures just now. Nothing on your website changed. Try again in a minute." });
        }

        // 683 (X05-03, the review of batch 31): the package is stored, so its place at the gate is given back here
        // and its bytes are let go. What follows (older looks dropped, the plan, the notice to iPro's staff) uses
        // little memory but can be slow: the staff notice is an email call, and three slow ones held all three
        // places and turned every other adviser's package away.
        bytes = null;
        read = null!;
        place.GiveBack();

        // What the adviser looked at or sent before is replaced by this: one look, one waiting package.
        // Only what came BEFORE this one goes (two arriving at once never drop each other), and only now,
        // so a send that fails keeps the one before; a picture the new one shares with them becomes the
        // new one's (BuilderImportService.ReleaseImagesAsync).
        // 683 (audit 2026-11-26, W09-04): a package of theirs was already waiting for iPro's staff, who were told then.
        var replacesAWaitingOne = false;
        foreach (var older in await _db.WebsiteBuilderImports
                     .Where(i => i.AgentWebsiteId == site.Id && i.Id < import.Id && i.Source == WebsiteBuilderImportSources.Customer
                                 && (i.Status == WebsiteBuilderImportStatus.Preview || (!preview && i.Status == WebsiteBuilderImportStatus.Pending)))
                     .ToListAsync())
        {
            replacesAWaitingOne |= older.Status == WebsiteBuilderImportStatus.Pending;
            if (older.Status == WebsiteBuilderImportStatus.Preview) await BuilderImportService.DropPreviewAsync(_db, blob, older);
            else await BuilderImportService.DiscardAsync(_db, blob, older);
        }

        if (preview)
        {
            // The look keeps what publishing keeps: every section the adviser did not remove in the
            // builder (one added in the page editor meanwhile), as their review and SuperAdmin's do.
            var planned = await BuilderImportService.PlanAsync(_db, import);
            var keep = planned?.Plan == null ? new HashSet<int>() : WebsiteBuilderController.KeptSections(planned.Plan);
            var slug = (page ?? string.Empty).Trim();
            var address = $"{PortalBase}/PublicWebsite/PreviewBuilderImport?id={import.Id}&key={import.PreviewKey}"
                + (keep.Count > 0 ? "&sections=" + string.Join(",", keep.OrderBy(x => x)) : string.Empty)
                + (BuilderContract.Slug.IsMatch(slug) && slug.Length <= BuilderContract.MaxSlug ? "&page=" + Uri.EscapeDataString(slug) : string.Empty);
            return Json(new { previewUrl = address, expiresAt = DateTime.SpecifyKind(import.PreviewKeyExpiresAt!.Value, DateTimeKind.Utc) });
        }

        _logger.LogInformation("Agent {AgentId} sent their site from the builder (import {ImportId})", site.AgentUserId, import.Id);
        if (beta.AdviserPublishes)
        {
            return StatusCode(StatusCodes.Status202Accepted, new
            {
                publishing = "adviser",
                reviewUrl = $"{PortalOf(session)}/portal/WebsiteBuilder/Review/{import.Id}",
                message = "Sent. Review it in iPro and publish it when you are ready."
            });
        }

        // One email for a waiting package, not one for every send that replaces it: the review always opens the newest.
        if (!replacesAWaitingOne) await NotifyStaffAsync(site, import);
        return StatusCode(StatusCodes.Status202Accepted, new
        {
            publishing = "staff",
            message = "Sent for review. iPro's team checks your changes and publishes them, and you will get an email. Your website does not change until then."
        });
    }

    // Whether the adviser's account still carries their website: billing in order, and a package that
    // includes it (what the portal's own My Website asks). A sentence when not: the builder ends the session.
    private async Task<string?> NotIncludedAsync(int agentId)
    {
        if (await _entitlements.IsAccessGatedAsync(agentId))
            return "Your iPro account needs attention under Billing, so the builder is closed for now. Your website has not changed.";
        if (!(await _entitlements.GetAccessAsync(agentId, PackageFeatureCodes.InstantWebsite)).IsIncluded)
            return "Your iPro package does not include a website any more, so the builder is closed. Your website has not changed.";
        return null;
    }

    // iPro's own mailbox hears of a site waiting for staff (the owner's decision 3 C). Never fails the send.
    private async Task NotifyStaffAsync(AgentWebsite site, WebsiteBuilderImport import)
    {
        try
        {
            var to = SignupNotice.Recipient(_configuration);
            if (to == null) return;
            // TODO 748 (X02-03): the account's hour of these (BuilderStaffNoticesAnHour), kept with the other
            // allowances so a restart does not forget it. Past it the package still waits for review, where staff
            // already have this hour's emails about the same site; only one more email to iPro's mailbox is not sent.
            if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, site.AgentUserId, AdviserSendAllowances.BuilderStaffNotice,
                    AdviserSendAllowances.BuilderStaffNoticesAnHour, DateTime.UtcNow))
            {
                _logger.LogWarning("The notice of a site sent from the builder (import {ImportId}) was not sent: agent {AgentId} has had {Most} of them in the last hour",
                    import.Id, site.AgentUserId, AdviserSendAllowances.BuilderStaffNoticesAnHour);
                return;
            }
            var agent = await _db.AgentUsers.AsNoTracking().FirstAsync(a => a.Id == site.AgentUserId);
            var notice = BuilderBetaNotice.SentForReview(agent, import, _configuration);
            await _services.GetRequiredService<IEmailService>().SendAsync(to, "iPro", notice.Subject, notice.Html, notice.Text);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The notice of a site sent from the builder (import {ImportId}) was not sent", import.Id);
        }
    }

    // The builder's server, by the secret the two share. Unset or short, no caller is.
    private bool FromTheBuilder()
    {
        var key = _configuration["Builder:ServiceKey"] ?? string.Empty;
        if (key.Length < 32) return false;
        var given = Request.Headers[ServiceKeyHeader].ToString();
        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(key));
    }

    private string? Bearer()
    {
        var header = Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.Ordinal) ? header["Bearer ".Length..].Trim() : null;
    }

    private async Task<byte[]?> ReadBodyAsync()
    {
        if (Request.ContentLength > BuilderContract.MaxZipBytes) return null;
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > BuilderContract.MaxZipBytes) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    private UnauthorizedObjectResult Problem401(string message) => Unauthorized(new { message });

    // iPro TODO 680 (audit 2026-11-24 G-1): the session, while the iPro sign-in that opened it still stands
    // (BuilderSessionSignIn); one whose sign-in no longer would is ended here, and the builder ends its own with it.
    private async Task<(WebsiteBuilderSession? Session, AgentWebsite? Site, AgentBuilderBeta? Beta)> FindStandingSessionAsync()
    {
        var found = await BuilderBeta.FindSessionAsync(_db, Bearer(), DateTime.UtcNow);
        if (found.Session == null || await BuilderSessionSignIn.StandsAsync(_db, found.Session)) return found;
        found.Session.EndedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        _logger.LogInformation("Builder session {SessionId} of agent {AgentId} ended: the sign-in that opened it no longer stands", found.Session.Id, found.Session.AgentUserId);
        return (null, null, null);
    }

    private IBlobStorageService? Storage()
    {
        try { return _services.GetRequiredService<IBlobStorageService>(); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Blob storage unavailable for the builder's doors");
            return null;
        }
    }

    // One of the page editor's starter banners, read from this app's own files (the name has already
    // been matched against the list the editor offers: SiteHandoverService.StarterBannerFile).
    private async Task<byte[]?> ReadStarterBannerAsync(string fileName)
    {
        var path = Path.Combine(_environment.WebRootPath, "images", "starter-banners", Path.GetFileName(fileName));
        if (!System.IO.File.Exists(path) || new FileInfo(path).Length > BuilderContract.MaxAssetBytes) return null;
        return await System.IO.File.ReadAllBytesAsync(path);
    }

    // 810: a stock picture that ships with the portal, by its place under the images folder ("stock/<file>", already
    // checked by SiteHandoverService.StockPictureFile). The path must stay inside that folder.
    private async Task<byte[]?> ReadPortalImageAsync(string relative)
    {
        var root = Path.GetFullPath(Path.Combine(_environment.WebRootPath, "images", "stock"));
        var path = Path.GetFullPath(Path.Combine(_environment.WebRootPath, "images", relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return null;
        if (!System.IO.File.Exists(path) || new FileInfo(path).Length > BuilderContract.MaxAssetBytes) return null;
        return await System.IO.File.ReadAllBytesAsync(path);
    }
}
