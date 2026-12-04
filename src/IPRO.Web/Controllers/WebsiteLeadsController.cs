using System.Security.Claims;
using System.Text;
using IPRO.DataAccess;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class WebsiteLeadsController : Controller
{
    private const int PageSize = 20;

    private readonly IPRODbContext _db;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public WebsiteLeadsController(IPRODbContext db) => _db = db;

    public async Task<IActionResult> Index(string status = "all", string? search = null, DateTime? fromDate = null, DateTime? toDate = null, string sort = "newest", int page = 1)
    {
        page = Math.Max(1, page);
        status = NormalizeStatusFilter(status);
        sort = NormalizeSort(sort);
        search = search?.Trim();

        var agentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        var query = BuildFilteredQuery(status, search, fromDate, toDate, agentTimeZone);

        var totalCount = await query.CountAsync();
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)PageSize));
        page = Math.Min(page, totalPages);

        ViewBag.Status = status;
        ViewBag.Search = search;
        ViewBag.FromDate = fromDate?.ToString("yyyy-MM-dd");
        ViewBag.ToDate = toDate?.ToString("yyyy-MM-dd");
        ViewBag.Sort = sort;
        ViewBag.Page = page;
        ViewBag.TotalPages = totalPages;
        ViewBag.TotalCount = totalCount;
        ViewBag.UnreadCount = await _db.WebsiteLeads.CountAsync(x => x.AgentUserId == AgentId && !x.IsRead);
        ViewBag.NewCount = await _db.WebsiteLeads.CountAsync(x => x.AgentUserId == AgentId && x.Status == WebsiteLeadStatuses.New);
        ViewBag.AgentTimeZone = agentTimeZone;

        var leads = await ApplySort(query, sort)
            .Skip((page - 1) * PageSize)
            .Take(PageSize)
            .ToListAsync();

        return View(leads);
    }

    public async Task<IActionResult> Export(string status = "all", string? search = null, DateTime? fromDate = null, DateTime? toDate = null, string sort = "newest")
    {
        status = NormalizeStatusFilter(status);
        sort = NormalizeSort(sort);
        search = search?.Trim();

        var agentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        var leads = await ApplySort(BuildFilteredQuery(status, search, fromDate, toDate, agentTimeZone), sort).ToListAsync();

        var csv = new StringBuilder();
        csv.AppendLine("Date,First Name,Last Name,Email,Phone,Status,Type,Source Domain,Page,Message");
        foreach (var lead in leads)
        {
            csv.AppendLine(string.Join(",",
                CsvEscape(AgentTimeZoneHelper.FromUtc(lead.CreatedAt, agentTimeZone).ToString("yyyy-MM-dd HH:mm")),
                CsvEscape(lead.FirstName),
                CsvEscape(lead.LastName),
                CsvEscape(lead.Email),
                CsvEscape(lead.Phone),
                CsvEscape(lead.Status),
                CsvEscape(WebsiteLeadText.KindLabel(lead.SubmissionType, lead.SourcePage, lead.WebsitePage?.Title)),
                CsvEscape(lead.SourceDomain),
                CsvEscape(lead.WebsitePage?.Title ?? string.Empty),
                CsvEscape(lead.Message)));
        }

        // 683 (audit 2026-11-26, W08-23): with no byte order mark, Excel on Windows opens a double-clicked CSV in the
        // old Windows code page and garbles accented names and messages; the mark tells it the file is UTF-8.
        var bytes = Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(csv.ToString())).ToArray();
        return File(bytes, "text/csv", $"website-leads-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv");
    }

    public async Task<IActionResult> Details(int id)
    {
        var lead = await _db.WebsiteLeads
            .Include(x => x.Client)
            .Include(x => x.WebsitePage)
            .FirstOrDefaultAsync(x => x.Id == id && x.AgentUserId == AgentId);
        if (lead == null) return NotFound();

        ViewBag.Answers = await _db.WebsiteFormSubmissionAnswers
            .Where(a => a.WebsiteLeadId == id)
            .OrderBy(a => a.SortOrder)
            .ToListAsync();
        ViewBag.AgentTimeZone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        return View(lead);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> SetStatus(int id, string status, string? returnUrl = null)
    {
        var lead = await _db.WebsiteLeads.FirstOrDefaultAsync(x => x.Id == id && x.AgentUserId == AgentId);
        if (lead == null) return NotFound();

        status = status?.Trim() ?? "";
        if (status is not (WebsiteLeadStatuses.New or WebsiteLeadStatuses.Contacted or WebsiteLeadStatuses.Dismissed))
        {
            return BadRequest();
        }

        lead.Status = status;
        lead.IsRead = true;
        lead.ReadAt ??= DateTime.UtcNow;
        lead.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = status == WebsiteLeadStatuses.Contacted
            ? "Lead marked as contacted."
            : status == WebsiteLeadStatuses.Dismissed
                ? "Lead dismissed."
                : "Lead returned to the new queue.";

        return LocalRedirect(SafeReturnUrl(returnUrl));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> BulkSetStatus(int[] ids, string status, string? returnUrl = null)
    {
        status = status?.Trim() ?? "";
        if (status is not (WebsiteLeadStatuses.Contacted or WebsiteLeadStatuses.Dismissed))
        {
            return BadRequest();
        }

        if (ids == null || ids.Length == 0)
        {
            TempData["Error"] = "Select at least one lead first.";
            return LocalRedirect(SafeReturnUrl(returnUrl));
        }

        var now = DateTime.UtcNow;
        var count = await _db.WebsiteLeads
            .Where(x => x.AgentUserId == AgentId && ids.Contains(x.Id))
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.Status, status)
                .SetProperty(x => x.IsRead, true)
                .SetProperty(x => x.ReadAt, x => x.ReadAt ?? now)
                .SetProperty(x => x.UpdatedAt, now));

        TempData["Success"] = status == WebsiteLeadStatuses.Contacted
            ? $"{count} lead(s) marked as contacted."
            : $"{count} lead(s) dismissed.";

        return LocalRedirect(SafeReturnUrl(returnUrl));
    }

    // 434: a lead can be removed for good -- junk, a test, or a person who asked. Dismiss only hid it,
    // which left a stranger's name, email and message in the account for ever. The lead and the answers
    // it carried go; a CRM contact made from it is the adviser's own record and stays.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Delete(int id, string? returnUrl = null)
    {
        var removed = await DeleteLeadsAsync(new[] { id });
        if (removed == 0) return NotFound();
        TempData["Success"] = "Lead deleted.";
        return LocalRedirect(SafeReturnUrl(returnUrl));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> BulkDelete(int[] ids, string? returnUrl = null)
    {
        if (ids == null || ids.Length == 0)
        {
            TempData["Error"] = "Select at least one lead first.";
            return LocalRedirect(SafeReturnUrl(returnUrl));
        }

        var removed = await DeleteLeadsAsync(ids);
        TempData["Success"] = $"{removed} lead(s) deleted.";
        return LocalRedirect(SafeReturnUrl(returnUrl));
    }

    // Only this adviser's leads: the ids are narrowed to theirs before anything is removed.
    private async Task<int> DeleteLeadsAsync(int[] ids)
    {
        var own = await _db.WebsiteLeads
            .Where(x => x.AgentUserId == AgentId && ids.Contains(x.Id))
            .Select(x => x.Id)
            .ToListAsync();
        if (own.Count == 0) return 0;

        await using var transaction = await _db.Database.BeginTransactionAsync();
        await _db.WebsiteFormSubmissionAnswers.Where(a => own.Contains(a.WebsiteLeadId)).ExecuteDeleteAsync();
        var removed = await _db.WebsiteLeads.Where(x => x.AgentUserId == AgentId && own.Contains(x.Id)).ExecuteDeleteAsync();
        await transaction.CommitAsync();
        return removed;
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkAllRead(string? returnUrl = null)
    {
        var now = DateTime.UtcNow;
        await _db.WebsiteLeads
            .Where(x => x.AgentUserId == AgentId && !x.IsRead)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.IsRead, true)
                .SetProperty(x => x.ReadAt, now)
                .SetProperty(x => x.UpdatedAt, now));

        TempData["Success"] = "All website leads marked as read.";
        return LocalRedirect(SafeReturnUrl(returnUrl));
    }

    private IQueryable<WebsiteLead> BuildFilteredQuery(string status, string? search, DateTime? fromDate, DateTime? toDate, string agentTimeZone)
    {
        var query = _db.WebsiteLeads
            .AsNoTracking()
            .Include(x => x.Client)
            .Include(x => x.WebsitePage)
            .Where(x => x.AgentUserId == AgentId);

        query = status switch
        {
            "new" => query.Where(x => x.Status == WebsiteLeadStatuses.New),
            "contacted" => query.Where(x => x.Status == WebsiteLeadStatuses.Contacted),
            "dismissed" => query.Where(x => x.Status == WebsiteLeadStatuses.Dismissed),
            "unread" => query.Where(x => !x.IsRead),
            // 434: "All" used to list dismissed leads too, so dismissing one looked like a delete that failed.
            _ => query.Where(x => x.Status != WebsiteLeadStatuses.Dismissed)
        };

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(x =>
                x.FirstName.Contains(search) ||
                x.LastName.Contains(search) ||
                x.Email.Contains(search) ||
                x.Phone.Contains(search) ||
                x.Message.Contains(search) ||
                x.SourceDomain.Contains(search));
        }

        // 683 (audit 2026-11-26, W08-17): From and To are the adviser's days, as the list and the export show them;
        // compared as UTC days, a lead at 8 p.m. Toronto time on the 5th (1 a.m. UTC on the 6th) fell outside To = the 5th.
        if (fromDate.HasValue)
        {
            var fromUtc = AgentTimeZoneHelper.ToUtc(fromDate.Value.Date, agentTimeZone);
            query = query.Where(x => x.CreatedAt >= fromUtc);
        }

        if (toDate.HasValue)
        {
            var toUtc = AgentTimeZoneHelper.ToUtc(toDate.Value.Date.AddDays(1), agentTimeZone);
            query = query.Where(x => x.CreatedAt < toUtc);
        }

        return query;
    }

    private static IOrderedQueryable<WebsiteLead> ApplySort(IQueryable<WebsiteLead> query, string sort) => sort switch
    {
        "oldest" => query.OrderBy(x => x.CreatedAt),
        "status" => query.OrderBy(x => x.Status).ThenByDescending(x => x.CreatedAt),
        _ => query.OrderByDescending(x => x.CreatedAt)
    };

    private static string NormalizeStatusFilter(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "new" => "new",
        "contacted" => "contacted",
        "dismissed" => "dismissed",
        "unread" => "unread",
        _ => "all"
    };

    private static string NormalizeSort(string? sort) => sort?.Trim().ToLowerInvariant() switch
    {
        "oldest" => "oldest",
        "status" => "status",
        _ => "newest"
    };

    // 678 (audit E-3): formula cells neutralized too (CsvCell).
    private static string CsvEscape(string? value) => IPRO.Utility.CsvCell.Escape(value);

    private static string SafeReturnUrl(string? returnUrl) =>
        IPRO.Entities.SitePaths.IsOwnPage(returnUrl)   // 665: "/\host" too, not only "//host"
            ? IPRO.Utility.PortalPaths.To(returnUrl)
            : IPRO.Utility.PortalPaths.To("/WebsiteLeads");
}
