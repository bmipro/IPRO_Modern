using System.Security.Cryptography;
using System.Text;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Business.SiteImport;

// 585: the new website builder for iPro's customers, as a Beta (TODO 585; the owner's decisions of
// 2026-10-17: 2 yes, 3 C, 4 yes, 5 A, 6 yes). Everything here is about who may open the builder and
// with what; the package that goes to the builder and the one that comes back are the hand-over (572)
// and the importer (571) as they are.
//
// How an adviser gets in without a second password (CONTRACT.md section 11): My Website gives their
// browser a one-time pass, which works once and for ten minutes, to carry to the builder; the builder's
// server trades it here for a session of at most twelve hours. iPro keeps only the SHA-256 of each, and
// a session stops working the moment the Beta is switched off, the account is closed, or it is over.
//
// Whether the adviser's draft is continued is the builder's to decide (it alone knows what it holds):
// iPro tells it where the site's newest hand-over stands (CurrentAsync), and the builder continues a
// draft of that hand-over while nothing of it has gone onto the website. Otherwise it opens the site
// afresh and keeps the draft as a version. A pass says only whether the adviser chose to start again.
public static class BuilderBeta
{
    public static readonly TimeSpan PassLifetime = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan SessionLifetime = TimeSpan.FromHours(12);
    // A draft the adviser has not opened for this long is deleted by the builder, which counts from
    // the last visit, as AgentBuilderBeta.LastOpenedAt does here.
    public const int KeepDays = 90;
    // What the hand-over record says made it, when the adviser opened the builder themselves.
    public const string CustomerIssuer = "the customer, in the builder (Beta)";
    public const string CustomerSender = "the customer, from the builder (Beta)";

    public static Task<AgentBuilderBeta?> FindAsync(IPRODbContext db, int agentId) =>
        db.AgentBuilderBetas.AsNoTracking().FirstOrDefaultAsync(b => b.AgentUserId == agentId);

    public static async Task<bool> IsOnAsync(IPRODbContext db, int agentId) =>
        await db.AgentBuilderBetas.AsNoTracking().AnyAsync(b => b.AgentUserId == agentId && b.Enabled);

    // 811 (decision 86, the owner 2026-12-29: "work out the bugs ... on staging and then enable it for everyone").
    // One setting, Builder:ForEveryone. While it is "true", every adviser who has no row of their own is given one
    // (on, and they publish what they send themselves: with everyone in, a staff review of every send is not
    // workable, and the 90-day put-back stays). So everything that reads the row stays as it was. A row a SuperAdmin
    // made is never touched: Off for one customer stays off. Off (the default, and production until the owner says
    // so), nothing is given and the builder stays a per-adviser switch.
    public const string ForEveryoneSetting = "Builder:ForEveryone";
    public const string ForEveryoneBy = "the builder is on for everyone (setting)";

    public static bool ForEveryone(string? setting) => string.Equals(setting?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    // One adviser's row, when they have none. True when it was made here. Call it on a context with nothing else
    // waiting to be saved.
    public static async Task<bool> GiveAsync(IPRODbContext db, int agentId)
    {
        if (await db.AgentBuilderBetas.AsNoTracking().AnyAsync(b => b.AgentUserId == agentId)) return false;
        var row = new AgentBuilderBeta
        {
            AgentUserId = agentId,
            Tenant = "t_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant(),
            Enabled = true,
            AdviserPublishes = true,
            ChangedAt = DateTime.UtcNow,
            ChangedBy = ForEveryoneBy
        };
        db.AgentBuilderBetas.Add(row);
        try
        {
            await db.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException)
        {
            db.Entry(row).State = EntityState.Detached;   // made at the same moment elsewhere: that one stands
            return false;
        }
    }

    // Every active adviser with a website and no row, a batch at a time (the housekeeping job, every ten minutes).
    public static async Task<int> GiveToEveryoneAsync(IPRODbContext db, int most = 200)
    {
        var ids = await db.AgentUsers.AsNoTracking()
            .Where(a => a.IsActive && db.AgentWebsites.Any(w => w.AgentUserId == a.Id) && !db.AgentBuilderBetas.Any(b => b.AgentUserId == a.Id))
            .OrderBy(a => a.Id).Select(a => a.Id).Take(most).ToListAsync();
        var given = 0;
        foreach (var id in ids)
        {
            if (await GiveAsync(db, id)) given++;
        }
        return given;
    }

    // A SuperAdmin's switch. The adviser's name for the builder is made the first time and kept. Turning
    // the Beta off ends every session the adviser has: the builder stops at its next check with iPro,
    // within five minutes. Their draft stays with the builder (it is erased after KeepDays unopened, or
    // with the account).
    public static async Task<AgentBuilderBeta> SetAsync(IPRODbContext db, int agentId, bool enabled, bool adviserPublishes, string changedBy)
    {
        for (var attempt = 1; ; attempt++)
        {
            var row = await db.AgentBuilderBetas.FirstOrDefaultAsync(b => b.AgentUserId == agentId);
            var created = row == null;
            if (row == null)
            {
                row = new AgentBuilderBeta { AgentUserId = agentId, Tenant = "t_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant() };
                db.AgentBuilderBetas.Add(row);
            }
            row.Enabled = enabled;
            row.AdviserPublishes = adviserPublishes;
            row.ChangedAt = DateTime.UtcNow;
            row.ChangedBy = changedBy.Length <= 100 ? changedBy : changedBy[..100];
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException) when (created && attempt == 1)
            {
                // Two SuperAdmins switching the same adviser on at the same moment: the other made the
                // row. It is read again and changed instead.
                db.Entry(row).State = EntityState.Detached;
                continue;
            }
            if (!enabled) await EndSessionsAsync(db, agentId, DateTime.UtcNow);
            return row;
        }
    }

    // iPro TODO 680 (audit G-1): the builder sessions one sign-in opened (the adviser's, or one team member's), ended when
    // that person signs out of iPro.
    public static Task<int> EndSessionsOfAsync(IPRODbContext db, int agentId, int teamMemberId, DateTime now) =>
        db.WebsiteBuilderSessions
            .Where(s => s.AgentUserId == agentId && s.TeamMemberId == teamMemberId && s.EndedAt == null && s.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.EndedAt, now));

    public static Task<int> EndSessionsAsync(IPRODbContext db, int agentId, DateTime now) =>
        db.WebsiteBuilderSessions
            .Where(s => s.AgentUserId == agentId && s.EndedAt == null && s.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.EndedAt, now));

    // ---- where the site's newest hand-over stands ----

    public static class HandoverStates
    {
        // A package of it can still come back.
        public const string Open = "open";
        // A package of it is on the website.
        public const string Published = "published";
        // A package of it went onto the website and was taken back off.
        public const string PutBack = "putBack";
    }

    // The site's newest hand-over ("" when there is none yet), whether a package of it can still be
    // sent, and when it went onto (or came off) the website.
    public sealed record CurrentHandover(string HandoverId, string State, DateTime? At);

    public static async Task<CurrentHandover> CurrentAsync(IPRODbContext db, int websiteId)
    {
        var latest = await SiteHandoverService.LatestAsync(db, websiteId);
        if (latest == null) return new CurrentHandover(string.Empty, HandoverStates.Open, null);
        var went = await db.WebsiteBuilderImports.AsNoTracking()
            .Where(i => i.AgentWebsiteId == websiteId && i.HandoverId == latest.HandoverId
                && (i.Status == WebsiteBuilderImportStatus.Applied || i.Status == WebsiteBuilderImportStatus.Restored))
            .OrderByDescending(i => i.AppliedAt).ThenByDescending(i => i.Id)
            .Select(i => new { i.Status, i.AppliedAt, i.ClosedAt })
            .ToListAsync();
        var on = went.FirstOrDefault(i => i.Status == WebsiteBuilderImportStatus.Applied);
        if (on != null) return new CurrentHandover(latest.HandoverId, HandoverStates.Published, on.AppliedAt);
        if (went.Count > 0) return new CurrentHandover(latest.HandoverId, HandoverStates.PutBack, went[0].ClosedAt ?? went[0].AppliedAt);
        return new CurrentHandover(latest.HandoverId, HandoverStates.Open, null);
    }

    // Whether a package of this hand-over already went onto the website (and is there, or was put
    // back): what a second one would replace can no longer be told apart from what the first wrote, so
    // the builder's doors refuse it and the builder opens the site afresh next time.
    public static Task<bool> IsSpentAsync(IPRODbContext db, int websiteId, string handoverId) =>
        db.WebsiteBuilderImports.AsNoTracking().AnyAsync(i => i.AgentWebsiteId == websiteId && i.HandoverId == handoverId
            && (i.Status == WebsiteBuilderImportStatus.Applied || i.Status == WebsiteBuilderImportStatus.Restored));

    // ---- the pass and the session ----

    // iPro TODO 680 (audit 2026-11-24 G-1): who opened the builder (TeamMemberId, 0 = the adviser) and the fingerprints
    // their portal sign-in carried, kept on the pass and then the session.
    public sealed record SignedIn(int TeamMemberId, string? PasswordStamp, string? TwoStepStamp);

    // A pass for this adviser's site. startFresh: they chose "Start again from my live site".
    // portalOrigin (TODO 753): the address the pass was issued on, iPro's own or one checked to be the adviser's
    // (BuilderPortalOrigin.ForRequestAsync).
    public static async Task<string> IssuePassAsync(IPRODbContext db, AgentWebsite site, bool startFresh, DateTime now, SignedIn? by = null,
        string? portalOrigin = null)
    {
        var token = NewToken();
        db.WebsiteBuilderSessions.Add(new WebsiteBuilderSession
        {
            AgentUserId = site.AgentUserId,
            AgentWebsiteId = site.Id,
            Kind = WebsiteBuilderSessionKinds.Pass,
            TokenSha256 = Hash(token),
            StartFresh = startFresh,
            HandoverId = string.Empty,
            CreatedAt = now,
            ExpiresAt = now.Add(PassLifetime),
            TeamMemberId = by?.TeamMemberId ?? 0,
            PasswordStamp = by?.PasswordStamp,
            TwoStepStamp = by?.TwoStepStamp,
            PortalOrigin = portalOrigin
        });
        await db.SaveChangesAsync();
        return token;
    }

    public sealed record Granted(WebsiteBuilderSession Session, string Token, AgentBuilderBeta Beta, AgentWebsite Site, AgentUser Agent, CurrentHandover Current);

    // The pass traded for a session, or the sentence the builder shows instead. A pass works once: it
    // is claimed in the database, so two requests carrying it cannot both get a session. A pass whose
    // sessions were ended (the Beta switched off after it was issued) is spent too.
    //
    // The session starts bound to the site's newest hand-over while a package of it can still come back
    // (the draft the builder continues is of that one), and to none otherwise, until the builder fetches
    // a fresh hand-over.
    //
    // postedFrom (TODO 753): the address the browser posted the pass to the builder from, as the builder saw it (its
    // Origin, else its Referer), or null from a builder older than 753, which itself took a pass only from iPro's own
    // address (and so never one issued on an adviser's own address). A pass is honoured only from the address it was
    // issued on; one posted from anywhere else is refused before it is claimed, so it is not spent either.
    public static async Task<(Granted? Granted, string Refusal)> RedeemPassAsync(IPRODbContext db, string? pass, DateTime now,
        string? postedFrom = null)
    {
        const string spent = "This link to the builder was already used or has expired. Open the builder again from My Website.";
        if (!LooksLikeToken(pass)) return (null, spent);
        var hash = Hash(pass!);
        var row = await db.WebsiteBuilderSessions.AsNoTracking()
            .FirstOrDefaultAsync(s => s.TokenSha256 == hash && s.Kind == WebsiteBuilderSessionKinds.Pass);
        if (row == null || row.UsedAt != null || row.EndedAt != null || row.ExpiresAt <= now) return (null, spent);
        if (postedFrom != null && !BuilderPortalOrigin.SameAs(postedFrom, row.PortalOrigin))
            return (null, "Open the builder from My Website in iPro, on the address you signed in on.");
        var claimed = await db.WebsiteBuilderSessions
            .Where(s => s.Id == row.Id && s.UsedAt == null && s.EndedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.UsedAt, now));
        if (claimed != 1) return (null, spent);

        var (agent, beta, site, refusal) = await StandingAsync(db, row.AgentUserId, row.AgentWebsiteId);
        if (refusal != null) return (null, refusal);

        var current = await CurrentAsync(db, row.AgentWebsiteId);
        var token = NewToken();
        var session = new WebsiteBuilderSession
        {
            AgentUserId = row.AgentUserId,
            AgentWebsiteId = row.AgentWebsiteId,
            Kind = WebsiteBuilderSessionKinds.Session,
            TokenSha256 = Hash(token),
            StartFresh = row.StartFresh,
            HandoverId = !row.StartFresh && current.State == HandoverStates.Open ? current.HandoverId : string.Empty,
            CreatedAt = now,
            ExpiresAt = now.Add(SessionLifetime),
            TeamMemberId = row.TeamMemberId,
            PasswordStamp = row.PasswordStamp,
            TwoStepStamp = row.TwoStepStamp,
            PortalOrigin = row.PortalOrigin
        };
        db.WebsiteBuilderSessions.Add(session);
        await db.SaveChangesAsync();
        // The visit the builder's 90 days count from (and My Website's "Continue my draft").
        await db.AgentBuilderBetas.Where(b => b.AgentUserId == row.AgentUserId)
            .ExecuteUpdateAsync(b => b.SetProperty(x => x.LastOpenedAt, now));
        return (new Granted(session, token, beta!, site!, agent!, current), string.Empty);
    }

    // The session a bearer token names, while it still stands: not over, not ended, the Beta still on,
    // the account still open, and the site still the adviser's. Tracked, so the caller can bind it to
    // the hand-over it fetches. (Whether the adviser's package still includes their website, and their
    // billing, is asked by the caller, which has the entitlements: BuilderApiController.)
    public static async Task<(WebsiteBuilderSession? Session, AgentWebsite? Site, AgentBuilderBeta? Beta)> FindSessionAsync(IPRODbContext db, string? token, DateTime now)
    {
        if (!LooksLikeToken(token)) return (null, null, null);
        var hash = Hash(token!);
        var session = await db.WebsiteBuilderSessions
            .FirstOrDefaultAsync(s => s.TokenSha256 == hash && s.Kind == WebsiteBuilderSessionKinds.Session);
        if (session == null || session.EndedAt != null || session.ExpiresAt <= now) return (null, null, null);
        var (_, beta, site, refusal) = await StandingAsync(db, session.AgentUserId, session.AgentWebsiteId);
        return refusal == null ? (session, site, beta) : (null, null, null);
    }

    private static async Task<(AgentUser? Agent, AgentBuilderBeta? Beta, AgentWebsite? Site, string? Refusal)> StandingAsync(IPRODbContext db, int agentId, int websiteId)
    {
        var agent = await db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId);
        if (agent == null || !agent.IsActive) return (null, null, null, "This account is not active. Sign in to iPro for more.");
        var beta = await FindAsync(db, agentId);
        if (beta is not { Enabled: true }) return (null, null, null, "The new builder is not switched on for this account any more. Your website has not changed.");
        var site = await db.AgentWebsites.AsNoTracking().Include(w => w.Template)
            .FirstOrDefaultAsync(w => w.Id == websiteId && w.AgentUserId == agentId);
        if (site == null) return (null, null, null, "This website no longer exists.");
        return (agent, beta, site, null);
    }

    // ---- what My Website shows ----

    // HasDraft: the builder holds a draft of this adviser's (they opened it within KeepDays), so the
    // card offers "Continue my draft" and "Start again from my live site". OpenDraft: the newest
    // hand-over of the site, when it was made for the adviser in the builder and nothing has gone onto
    // the website from it (the page editor's list then says changes made there meanwhile are kept).
    // Waiting: what the adviser sent and nobody has brought in. PutBack: the package on the site, when it
    // is the adviser's own and can still be taken back out (only the newest one can).
    // PutBackSinceDraft (612): the open draft was made while a package was on the website, and that
    // package has since been put back (when). The draft still has its changes, so the card says so.
    public sealed record State(AgentBuilderBeta? Beta, WebsiteBuilderHandover? OpenDraft, WebsiteBuilderImport? Waiting, WebsiteBuilderImport? PutBack)
    {
        public bool HasDraft { get; init; }
        public DateTime? PutBackSinceDraft { get; init; }
        // 811: whether putting the previous site back also sets the DESIGN back (the kept copy says the publish
        // changed it, or is from before 811 and does not say). The card promises the design only then.
        public bool PutBackDesign { get; init; }
    }

    public static async Task<State> StateAsync(IPRODbContext db, AgentWebsite site, DateTime now)
    {
        var beta = await FindAsync(db, site.AgentUserId);
        // 683 (audit 2026-11-26, W09-16): and the builder was really given the site at least once. LastOpenedAt is
        // set when the pass is traded for a session, before any hand-over is made, so an opening that was refused
        // ("cannot be opened in the new builder yet") left the card offering "Continue my draft" and "Start again"
        // for a draft that does not exist.
        var hasDraft = beta?.LastOpenedAt is { } opened && opened > now.AddDays(-KeepDays)
            && await db.WebsiteBuilderHandovers.AsNoTracking().AnyAsync(h => h.AgentWebsiteId == site.Id && h.IssuedBy == CustomerIssuer);
        var latest = await SiteHandoverService.LatestAsync(db, site.Id);
        WebsiteBuilderHandover? open = null;
        if (hasDraft && latest != null && latest.IssuedBy == CustomerIssuer && !await IsSpentAsync(db, site.Id, latest.HandoverId))
        {
            open = latest;
        }
        var waiting = await db.WebsiteBuilderImports.AsNoTracking()
            .Where(i => i.AgentWebsiteId == site.Id && i.Status == WebsiteBuilderImportStatus.Pending && i.Source == WebsiteBuilderImportSources.Customer)
            .OrderByDescending(i => i.Id)
            .Select(i => new WebsiteBuilderImport { Id = i.Id, AgentUserId = i.AgentUserId, AgentWebsiteId = i.AgentWebsiteId, Status = i.Status, HandoverId = i.HandoverId, CreatedAt = i.CreatedAt, Source = i.Source })
            .FirstOrDefaultAsync();
        // Decision 68: only while the kept copy of the previous site is still there (90 days).
        var appliedId = await BuilderImportService.PutBackableIdAsync(db, site.Id);
        var putBack = appliedId == null ? null : await db.WebsiteBuilderImports.AsNoTracking()
            .Where(i => i.Id == appliedId && i.Source == WebsiteBuilderImportSources.Customer)
            .Select(i => new WebsiteBuilderImport { Id = i.Id, AgentUserId = i.AgentUserId, AgentWebsiteId = i.AgentWebsiteId, Status = i.Status, AppliedAt = i.AppliedAt, AppliedBy = i.AppliedBy, Source = i.Source })
            .FirstOrDefaultAsync();
        // 612 (the owner's staging try, 2026-10-28): a package went in, the builder opened the site afresh
        // with it on, then the package was put back. "Continue my draft" carries on with those changes.
        var putBackSinceDraft = open == null ? null : await db.WebsiteBuilderImports.AsNoTracking()
            .Where(i => i.AgentWebsiteId == site.Id && i.Status == WebsiteBuilderImportStatus.Restored
                && i.AppliedAt < open.IssuedAt && i.ClosedAt > open.IssuedAt)
            .OrderByDescending(i => i.ClosedAt)
            .Select(i => i.ClosedAt)
            .FirstOrDefaultAsync();
        var putBackDesign = false;
        if (putBack != null)
        {
            var kept = await db.WebsiteBuilderImports.AsNoTracking().Where(i => i.Id == putBack.Id).Select(i => i.SnapshotJson).FirstOrDefaultAsync();
            var copy = string.IsNullOrWhiteSpace(kept) ? null : SiteSnapshot.FromJson(kept);
            putBackDesign = copy is { StartedAgain: null } && copy.DesignChanged != false;
        }
        return new State(beta, open, waiting, putBack) { HasDraft = hasDraft, PutBackSinceDraft = putBackSinceDraft, PutBackDesign = putBackDesign };
    }

    // The pages changed on the site since a package went in: what "Put my previous site back" would
    // lose. Read from the kept copy of the site against the site as it is now. (A section deleted or
    // moved in the page editor stamps nothing, so the card also says the whole site goes back.)
    public static async Task<IReadOnlyList<string>> ChangedSinceAsync(IPRODbContext db, WebsiteBuilderImport applied)
    {
        if (applied.AppliedAt == null) return Array.Empty<string>();
        return await db.WebsitePages.AsNoTracking()
            .Where(p => p.AgentWebsiteId == applied.AgentWebsiteId
                && (p.UpdatedAt > applied.AppliedAt || p.CreatedAt > applied.AppliedAt || p.Blocks.Any(b => b.UpdatedAt > applied.AppliedAt)))
            .OrderBy(p => p.SortOrder)
            .Select(p => p.Title)
            .ToListAsync();
    }

    // 810 (the owner's local test, 2026-12-28: "when i went to continue my draft the logo is not showing anymore"): what
    // was changed on the website AFTER the draft in the builder was started. The draft is a copy taken at the
    // hand-over, so it has none of it (a logo added since, wording used since). The card says so and offers the
    // website as it is now first; the draft is kept under History either way.
    //
    // 811 (the review of the door, 2026-12-29): read by what each page SAYS (SiteFingerprint, as the import does),
    // not by time stamps. The page editor stamps nothing when a page or a section is deleted or moved, so a page
    // deleted in the portal left the builder opening its older copy, and a publish from it brought the page back.
    // The fingerprint also leaves out what a package never carries (search title and description, the published and
    // in-menu switches), so hiding a page from the menu no longer sends unfinished builder work to Versions.
    // A hand-over made before fingerprints were kept falls back on the times.
    public static async Task<IReadOnlyList<string>> ChangedSinceDraftAsync(IPRODbContext db, AgentWebsite site, WebsiteBuilderHandover draft)
    {
        var changed = new List<string>();
        if (!string.Equals((site.LogoUrl ?? string.Empty).Trim(), (draft.LogoUrl ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
            changed.Add("your logo");
        var pages = await db.WebsitePages.AsNoTracking()
            .Where(p => p.AgentWebsiteId == site.Id)
            .Include(p => p.Blocks)
            .OrderBy(p => p.SortOrder).ThenBy(p => p.Title)
            .ToListAsync();
        var recorded = SiteHandoverService.List<HandoverPage>(draft.PagesJson);
        if (recorded.Count == 0 || recorded.Any(r => string.IsNullOrEmpty(r.Fingerprint)))
        {
            changed.AddRange(pages
                .Where(p => p.UpdatedAt > draft.IssuedAt || p.CreatedAt > draft.IssuedAt || p.Blocks.Any(b => b.UpdatedAt > draft.IssuedAt))
                .Select(p => p.Title));
            return changed;
        }

        var today = SiteFingerprint.OfPages(pages);
        var byId = pages.ToDictionary(p => p.Id);
        var bySlug = pages.GroupBy(p => p.Slug ?? string.Empty, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var there = new HashSet<int>();
        var differs = new HashSet<int>();
        var gone = 0;
        foreach (var was in recorded)
        {
            // Its own row; or, after a put-back wrote the pages again under new rows, the page at its address.
            var row = byId.TryGetValue(was.Id, out var same) ? same : bySlug.GetValueOrDefault(was.Slug ?? string.Empty);
            if (row == null || !there.Add(row.Id))
            {
                gone++;
                continue;
            }
            if (!string.Equals(today[row.Id], was.Fingerprint, StringComparison.Ordinal)) differs.Add(row.Id);
        }
        // In the site's own order: a page that reads differently, and a page made since.
        changed.AddRange(pages.Where(p => differs.Contains(p.Id) || (!there.Contains(p.Id) && p.CreatedAt > draft.IssuedAt)).Select(p => p.Title));
        if (gone > 0) changed.Add(gone == 1 ? "a page you deleted" : gone + " pages you deleted");
        return changed;
    }

    // ---- the site's look, for the builder's canvas (decision 5 A) ----

    // The colours, font and sizes the public site really uses: the template's own, with the adviser's
    // own choices from My Website over them (the same resolution the public site's shells make).
    // 614: and what the builder needs to draw the page as the site's own design does: which of the three
    // designs, the custom properties its shell sets, the classes on its body and header, and the words
    // the design writes itself (the business name over the hero, its first letter where the hero has
    // no picture, the contact's name and phone, the footer's name). Every one optional to the builder.
    // 621: the pages the site's own menu leaves out (_PublicNavigation: only pages shown in the menu, of those
    // published). The hand-over sends every page and "show in menu" stays on iPro's side (CONTRACT.md section 12),
    // so the builder is told when a session opens, and draws the same menu.
    public static Task<List<string>> NotInMenuAsync(IPRODbContext db, int siteId) =>
        db.WebsitePages.AsNoTracking()
            .Where(p => p.AgentWebsiteId == siteId && (!p.ShowInNavigation || !p.IsPublished))
            .OrderBy(p => p.Slug)
            .Select(p => p.Slug)
            .ToListAsync();

    // 812 (the owner, 2026-12-29): the announcement bar above the header, so the builder draws the top of the page
    // as the site has it. Sent with a session's look only (BuilderApiController, which also asks the package);
    // nothing of it comes back: the bar is changed under My Website, and an import leaves it alone. Null when the
    // bar is off or has nothing to say. No address travels: the builder draws the link's words, not a link.
    public static Dictionary<string, object>? Announcement(AgentWebsite site)
    {
        var bar = WebsiteHeaderSettings.FromJson(site.HeaderSettingsJson).Announcement;
        if (!bar.IsShown) return null;
        return new Dictionary<string, object>
        {
            ["text"] = Clip(bar.Message, WebsiteAnnouncementBar.MaxMessageLength),
            ["linkText"] = bar.HasLink ? Clip(bar.LinkText, WebsiteAnnouncementBar.MaxLinkTextLength) : string.Empty,
            ["style"] = bar.Style,
            ["canClose"] = bar.Dismissible
        };
    }

    public static Dictionary<string, object> Look(AgentWebsite site, AgentUser? agent = null)
    {
        var design = WebsiteTemplateDesign.FromTemplate(site.Template, new AgentDesignOverrides
        {
            ThemeColor = site.ThemeColor,
            FontFamily = site.FontFamilyOverride,
            HeadingFontSize = site.HeadingFontSizeOverride,
            BodyFontSize = site.BodyFontSizeOverride,
            BackgroundColor = site.BackgroundColorOverride,
            ButtonStyle = site.ButtonStyleOverride,
            SectionSpacing = site.SectionSpacingOverride,
            HeroStyle = site.HeroStyleOverride
        });
        var look = new Dictionary<string, object>
        {
            ["accent"] = design.AccentColor ?? string.Empty,
            ["background"] = design.BackgroundColor ?? string.Empty,
            ["font"] = design.FontFamily ?? string.Empty,
            ["headingSize"] = design.HeadingFontSize,
            ["bodySize"] = design.BodyFontSize,
            ["buttons"] = design.ButtonStyle switch { "square" => "square", "pill" => "pill", _ => "rounded" }
        };

        var shell = ShellFor(design.Renderer);
        var accent = AccentContrast.For(design.AccentColor ?? string.Empty, shell.Tint, design.BackgroundColor);
        var vars = new Dictionary<string, string>
        {
            ["--site-theme"] = accent.Fill,
            ["--site-theme-on"] = accent.OnFill,
            ["--site-theme-band"] = accent.Band,
            ["--site-theme-ink"] = accent.Ink,
            ["--site-theme-deep"] = shell.Deep,
            ["--site-theme-soft"] = shell.Tint,
            ["--section-space"] = design.SectionSpacing == "compact" ? "44px" : design.SectionSpacing == "comfortable" ? "62px" : "82px",
            ["--button-radius"] = design.ButtonStyle == "square" ? "2px" : design.ButtonStyle == "pill" ? "999px" : "7px",
            ["--heading-font-size"] = design.HeadingFontSize + "px",
            ["--body-font-size"] = design.BodyFontSize + "px"
        };
        foreach (var (name, value) in shell.Extra) vars[name] = value;
        var header = WebsiteHeaderSettings.FromJson(site.HeaderSettingsJson);
        look["design"] = shell.Name;
        // The font the live site really draws with. Until 618 the shells' Razor encoded the quote marks and
        // the browser dropped the declaration (this said "" then, the browser's default); since 618 they
        // write CssFontList.Safe's list as it is, and the builder is given the same list.
        look["siteFont"] = CssFontList.Safe(design.FontFamily);
        // 808: the font the headings take when the adviser chose a font of their own (WebsiteTemplateDesign.HeadingVars);
        // "" when the site keeps its design's font, whose banner heading then keeps the design's own heading font.
        // 811: and with no font of their own, a design other than the three originals draws its headings in its own
        // font (WebsiteTemplateDesign.HeadingFallbackFont), so the canvas is told that font too; "" for the originals,
        // whose layouts keep their own heading font.
        look["headingFont"] = string.IsNullOrWhiteSpace(site.FontFamilyOverride)
            ? WebsiteTemplateDesign.HeadingFallbackFont(site.Template?.TemplateKey, design.FontFamily, string.Empty)
            : CssFontList.Safe(site.FontFamilyOverride);
        look["vars"] = vars;
        look["bodyClass"] = $"header-{design.HeaderStyle} hero-{design.HeroLayout} hero-style-{design.HeroStyle} buttons-{design.ButtonStyle}";
        look["headerClass"] = $"style-{header.Style} logo-{header.LogoPosition} logo-size-{header.LogoSize}" + (header.Sticky ? " is-sticky" : string.Empty);
        if (agent != null)
        {
            var company = (agent.CompanyName ?? string.Empty).Trim();
            var person = $"{agent.FirstName} {agent.LastName}".Trim();
            var footer = WebsiteFooterSettings.FromJson(site.FooterSettingsJson);
            var siteName = string.IsNullOrWhiteSpace(site.SiteTitle) ? (company.Length == 0 ? person : company) : site.SiteTitle.Trim();
            look["company"] = Clip(company, 120);
            look["monogram"] = Monogram(agent);
            look["contact"] = new Dictionary<string, string> { ["name"] = Clip(person, 120), ["phone"] = Clip((agent.Phone ?? string.Empty).Trim(), 40) };
            look["copyright"] = Clip(string.IsNullOrWhiteSpace(footer.CopyrightText) ? siteName : footer.CopyrightText.Trim(), 120);
            // What the header shows after the menu (_PublicNavigation): the phone, an "Email" link, a button.
            look["headerActions"] = new Dictionary<string, object>
            {
                ["phone"] = header.ShowPhone ? Clip((agent.Phone ?? string.Empty).Trim(), 40) : string.Empty,
                ["email"] = header.ShowEmail && !string.IsNullOrWhiteSpace(agent.Email),
                ["button"] = Clip((header.ButtonText ?? string.Empty).Trim(), 60)
            };
        }
        return look;
    }

    // 614: what each of the three shells (_ModernProfessional, _ClassicSidebar, _EditorialVisual) sets in
    // its :root besides the colour roles: its palest tint, its deep colour, and its own text colours.
    // BuilderSiteLook614Tests holds these to the shells' own lines.
    public sealed record Shell(string Name, string Tint, string Deep, IReadOnlyList<(string Name, string Value)> Extra);

    public static Shell ShellFor(string? renderer) => renderer switch
    {
        "classic-sidebar" => new("classic-sidebar", "#f2f6fc", "#111827", [("--ink", "#162033"), ("--muted", "#607089"), ("--line", "#d8e1ee")]),
        "editorial-visual" => new("editorial-visual", "#f1ece3", "#241f1a", [("--ink", "#211e1a"), ("--muted", "#6f685f")]),
        _ => new("modern-professional", "#eef4ff", "#07142f", [])
    };

    // The letter a hero without a picture shows (each managed page's HeroMonogram).
    public static string Monogram(AgentUser agent)
    {
        if (!string.IsNullOrWhiteSpace(agent.FirstName)) return agent.FirstName.Substring(0, 1).ToUpperInvariant();
        if (!string.IsNullOrWhiteSpace(agent.CompanyName)) return agent.CompanyName.Substring(0, 1).ToUpperInvariant();
        return ((char)0x2022).ToString();
    }

    private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

    // ---- tokens ----

    // 32 random bytes, base64url without padding: 43 characters.
    public static string NewToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static bool LooksLikeToken(string? token) =>
        token is { Length: 43 } && token.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_');

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
}
