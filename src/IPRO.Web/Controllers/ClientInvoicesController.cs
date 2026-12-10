using IPRO.Business.Services;
using System.Security.Claims;
using System.Text;
using IPRO.Business.Interfaces;
using IPRO.DataAccess;
using IPRO.Email;
using IPRO.Entities;
using IPRO.Web.Infrastructure;
using IPRO.Web.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace IPRO.Web.Controllers;

[Authorize]
public class ClientInvoicesController : Controller
{
    private const int PageSize = 20;

    private readonly IPRODbContext _db;
    private readonly IPackageEntitlementService _entitlements;
    private readonly IClientInvoiceService _invoiceService;
    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private int AgentId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    public ClientInvoicesController(IPRODbContext db, IPackageEntitlementService entitlements, IClientInvoiceService invoiceService, IEmailService email, IConfiguration configuration)
    {
        _db = db;
        _entitlements = entitlements;
        _invoiceService = invoiceService;
        _email = email;
        _configuration = configuration;
    }

    private string BuildPublicDocumentUrl(string token) => $"{PortalUrlHelper.GetAgentPortalBaseUrl(_configuration)}/invoice/{token}";

    // 523: the adviser's own zone and day (INVARIANTS rule 10), for the glance, the aging page and
    // the "overdue" filter alike.
    private async Task<(string? Zone, DateTime Today)> AgentDayAsync()
    {
        var zone = await AgentTimeZoneHelper.ResolveForAgentAsync(_db, AgentId);
        return (zone, AgentTimeZoneHelper.FromUtc(DateTime.UtcNow, zone).Date);
    }

    // 523 (slice 2): who owes what and for how long -- the unpaid invoices by client, bucketed by
    // days past due in the adviser's day.
    public async Task<IActionResult> Aging()
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var (zone, today) = await AgentDayAsync();
        var unpaid = await _db.ClientInvoices.AsNoTracking()
            .Include(i => i.Client)
            .Where(i => i.AgentUserId == AgentId
                        && i.DocumentType == ClientInvoiceDocumentType.Invoice
                        && (i.Status == ClientInvoiceStatus.Sent || i.Status == ClientInvoiceStatus.Approved))
            .ToListAsync();
        ViewBag.Today = today;
        ViewBag.Zone = zone;
        return View(ClientInvoiceAging.From(unpaid, today));
    }

    // 523 (slice 2): the aging page's one-click reminder -- the nightly job's email, sent now, with
    // the same record on the invoice and the same marker, and never twice in a day.
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Remind(int id, string? returnTo = null)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var invoice = await _db.ClientInvoices.Include(i => i.Client).Include(i => i.AgentUser).FirstOrDefaultAsync(i => i.Id == id && i.AgentUserId == AgentId);
        if (invoice == null) return NotFound();
        IActionResult Back() => returnTo == "aging" ? RedirectToAction(nameof(Aging)) : RedirectToAction(nameof(Details), new { id });

        var (zone, today) = await AgentDayAsync();
        var overdue = invoice.DocumentType == ClientInvoiceDocumentType.Invoice
                      && invoice.Status is ClientInvoiceStatus.Sent or ClientInvoiceStatus.Approved
                      && invoice.DueDate.HasValue && invoice.DueDate.Value.Date < today;
        if (!overdue)
        {
            TempData["Error"] = $"Invoice {invoice.DocumentNumber} is not overdue, so there is nothing to remind about.";
            return Back();
        }
        if (string.IsNullOrWhiteSpace(invoice.Client?.Email))
        {
            TempData["Error"] = "This client has no email address on file.";
            return Back();
        }
        if (invoice.LastReminderSentAt.HasValue && invoice.LastReminderSentAt.Value > DateTime.UtcNow.AddHours(-24))
        {
            var when = AgentTimeZoneHelper.FromUtc(invoice.LastReminderSentAt.Value, zone);
            TempData["Error"] = $"A reminder for {invoice.DocumentNumber} already went to {invoice.Client.Email} at {when:h:mm tt} on {when:MMM d}. Give it a day.";
            return Back();
        }

        // 683 (audit 2026-11-26, W04-21): the day is claimed BEFORE the email goes, by one statement that only succeeds
        // while no reminder has been recorded in the last 24 hours. The check above read the time saved after the
        // send, so a double click (or two team members at once) mailed the client twice. Of two presses, the database
        // lets one through; a send that fails hands the claim back.
        var heldReminderAt = invoice.LastReminderSentAt;
        var claimedAt = DateTime.UtcNow;
        claimedAt = claimedAt.AddTicks(-(claimedAt.Ticks % 10));   // whole microseconds, as the column keeps it, so the hand-back matches
        var dayAgo = claimedAt.AddHours(-24);
        var claimed = await _db.ClientInvoices
            .Where(i => i.Id == invoice.Id && i.AgentUserId == AgentId && (i.LastReminderSentAt == null || i.LastReminderSentAt <= dayAgo))
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.LastReminderSentAt, (DateTime?)claimedAt).SetProperty(i => i.UpdatedAt, claimedAt));
        if (claimed == 0)
        {
            TempData["Error"] = $"A reminder for {invoice.DocumentNumber} has just been sent to {invoice.Client.Email}. Nothing more was sent.";
            return Back();
        }
        // The row was written around the change tracker: the tracked copy is brought in line, so a later save does not
        // write the old value back.
        _db.Entry(invoice).Property(i => i.LastReminderSentAt).OriginalValue = claimedAt;
        _db.Entry(invoice).Property(i => i.LastReminderSentAt).CurrentValue = claimedAt;
        _db.Entry(invoice).Property(i => i.UpdatedAt).OriginalValue = claimedAt;
        _db.Entry(invoice).Property(i => i.UpdatedAt).CurrentValue = claimedAt;

        // 683 (X02-03): the hour's reminders for the account, InvoiceRemindersAnHour (each invoice already has its one a day). Asked
        // once this press holds the invoice's day, so a double click costs one; a refusal gives the day back.
        if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, AgentId, AdviserSendAllowances.InvoiceReminder,
                AdviserSendAllowances.InvoiceRemindersAnHour, DateTime.UtcNow))
        {
            await ReleaseReminderClaimAsync(invoice.Id, claimedAt, heldReminderAt);
            TempData["Error"] = AdviserSendAllowances.HourlyRefusal(AdviserSendAllowances.InvoiceRemindersAnHour, "invoice reminders");
            return Back();
        }

        EmailSendResult result;
        string subject;
        try
        {
            // 523 (slice 3): the adviser's own overdue wording, the same the daily job sends.
            var reminderSettings = await ClientInvoiceReminderSchedule.LoadAsync(_db, AgentId);
            (subject, var html) = IPRO.Scheduler.ClientInvoiceReminderEmail.Build(invoice, BuildPublicDocumentUrl(invoice.ViewToken), reminderSettings, today);
            result = await _email.SendDetailedAsync(invoice.Client.Email, $"{invoice.Client.FirstName} {invoice.Client.LastName}".Trim(), subject, html, customArgs: AdviserSender.Tags(invoice.AgentUser, EmailStreams.Notify), replyToEmail: AdviserSender.ReplyToEmail(invoice.AgentUser), replyToName: AdviserSender.ReplyToName(invoice.AgentUser));
        }
        catch
        {
            await ReleaseReminderClaimAsync(invoice.Id, claimedAt, heldReminderAt);
            throw;
        }
        await ClientInvoiceEmailLog.RecordAsync(_db, invoice, ClientInvoiceEmailKind.Reminder, invoice.Client.Email, subject, result.Success, result.ProviderMessageId, result.Message);
        if (!result.Success)
        {
            await ReleaseReminderClaimAsync(invoice.Id, claimedAt, heldReminderAt);
            TempData["Error"] = $"The reminder for {invoice.DocumentNumber} could not be sent to {invoice.Client.Email}: {result.Message}";
            return Back();
        }

        TempData["Success"] = $"Reminder for {invoice.DocumentNumber} sent to {invoice.Client.Email}.";
        return Back();
    }

    // 683 (audit 2026-11-26, W04-21): a reminder that did not go gives its day back, only while the claim is still the
    // one this press made.
    private Task<int> ReleaseReminderClaimAsync(int invoiceId, DateTime claimedAt, DateTime? heldReminderAt) =>
        _db.ClientInvoices
            .Where(i => i.Id == invoiceId && i.AgentUserId == AgentId && i.LastReminderSentAt == claimedAt)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.LastReminderSentAt, heldReminderAt));

    // 523 (slice 3): the reminder schedule the adviser controls -- which stages are on and what each
    // says -- with a preview of every wording as a sample invoice would read it.
    public async Task<IActionResult> Reminders()
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var saved = await ClientInvoiceReminderSchedule.LoadAsync(_db, AgentId);
        await FillReminderPreviewAsync(saved);
        return View(IPRO.Web.Models.ClientInvoiceReminderForm.From(saved));
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Reminders(IPRO.Web.Models.ClientInvoiceReminderForm form)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        if (!ModelState.IsValid)
        {
            await FillReminderPreviewAsync(await ClientInvoiceReminderSchedule.LoadAsync(_db, AgentId));
            return View(form);
        }

        await ClientInvoiceReminderSchedule.SaveAsync(_db, form.ToSettings(AgentId));
        TempData["Success"] = "Reminder schedule saved.";
        return RedirectToAction(nameof(Reminders));
    }

    private async Task FillReminderPreviewAsync(ClientInvoiceReminderSettings saved)
    {
        var (_, today) = await AgentDayAsync();
        ViewBag.Saved = saved;
        ViewBag.Today = today;
        ViewBag.Company = await _db.AgentUsers.AsNoTracking().Where(a => a.Id == AgentId).Select(a => a.CompanyName).FirstOrDefaultAsync() ?? string.Empty;
    }

    // 523 (slice 4): the statement for the adviser's accountant -- a month or a quarter, in the
    // adviser's own day: invoiced (by issue date), tax by rate, received (by the day the payment
    // was recorded), and what was still owed at the period's end.
    public async Task<IActionResult> Statement(int? year = null, int? month = null, int? quarter = null)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var (zone, today) = await AgentDayAsync();
        var period = StatementPeriod(year, month, quarter, today);
        ViewBag.Year = period.From.Year;
        ViewBag.Month = period.Quarter.HasValue ? null : (int?)period.From.Month;
        ViewBag.Quarter = period.Quarter;
        ViewBag.PeriodLabel = period.Label;
        ViewBag.Company = await _db.AgentUsers.AsNoTracking().Where(a => a.Id == AgentId).Select(a => a.CompanyName).FirstOrDefaultAsync() ?? string.Empty;
        return View(await StatementAsync(period.From, period.To, zone));
    }

    // The statement's rows as a file, one invoice per row.
    public async Task<IActionResult> ExportStatement(int? year = null, int? month = null, int? quarter = null)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var (zone, today) = await AgentDayAsync();
        var period = StatementPeriod(year, month, quarter, today);
        var statement = await StatementAsync(period.From, period.To, zone);

        var csv = new StringBuilder();
        csv.AppendLine("Document #,Client,Issue Date,Due Date,Status,Subtotal,Tax Region,Tax Rate,Tax,Total,Currency,Paid On,Paid Method");
        foreach (var row in statement.Invoiced)
        {
            csv.AppendLine(string.Join(",",
                CsvEscape(row.DocumentNumber),
                CsvEscape(row.ClientName),
                CsvEscape(row.IssueDate.ToString("yyyy-MM-dd")),
                CsvEscape(row.DueDate?.ToString("yyyy-MM-dd") ?? string.Empty),
                CsvEscape(row.Status.ToString()),
                CsvEscape(row.Subtotal.ToString("0.00")),
                CsvEscape(row.TaxRegion),
                CsvEscape($"{row.TaxRate * 100:0.000}%"),
                CsvEscape(row.Tax.ToString("0.00")),
                CsvEscape(row.Total.ToString("0.00")),
                CsvEscape(statement.Currency),
                CsvEscape(row.PaidOn?.ToString("yyyy-MM-dd") ?? string.Empty),
                CsvEscape(row.PaidMethod?.ToString() ?? string.Empty)));
        }
        return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv", $"statement-{period.FileStem}.csv");
    }

    // Xero's sales-invoice import layout (Business > Invoices > Import), one row per line item, for
    // the invoices issued in the period. The tax type and the account code are Xero's own names:
    // the wizard lets the adviser map them on the first import.
    public async Task<IActionResult> ExportXero(int? year = null, int? month = null, int? quarter = null)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var (_, today) = await AgentDayAsync();
        var period = StatementPeriod(year, month, quarter, today);
        var dayAfter = period.To.AddDays(1);
        var invoices = await _db.ClientInvoices.AsNoTracking()
            .Include(i => i.Client)
            .Include(i => i.LineItems)
            .Where(i => i.AgentUserId == AgentId
                        && i.DocumentType == ClientInvoiceDocumentType.Invoice
                        && (i.Status == ClientInvoiceStatus.Sent || i.Status == ClientInvoiceStatus.Approved || i.Status == ClientInvoiceStatus.Paid)
                        && i.IssueDate >= period.From && i.IssueDate < dayAfter)
            .OrderBy(i => i.IssueDate).ThenBy(i => i.DocumentNumber)
            .ToListAsync();

        var csv = new StringBuilder();
        csv.AppendLine("*ContactName,EmailAddress,POAddressLine1,POAddressLine2,POAddressLine3,POAddressLine4,POCity,PORegion,POPostalCode,POCountry,*InvoiceNumber,Reference,*InvoiceDate,*DueDate,Total,InventoryItemCode,*Description,*Quantity,*UnitAmount,Discount,*AccountCode,*TaxType,TaxAmount,TrackingName1,TrackingOption1,TrackingName2,TrackingOption2,Currency,BrandingTheme");
        foreach (var invoice in invoices)
        {
            var contact = $"{invoice.Client?.FirstName} {invoice.Client?.LastName}".Trim();
            var taxedType = invoice.TaxRate == 0 ? "Tax Exempt" : $"{invoice.TaxRegion} {invoice.TaxRate * 100:0.###}%".Trim();
            var lines = invoice.LineItems.OrderBy(l => l.SortOrder).ToList();
            if (lines.Count == 0)
            {
                lines.Add(new ClientInvoiceLineItem { Description = "Services", Quantity = 1, UnitPrice = invoice.SubTotal, Amount = invoice.SubTotal });
            }
            void XeroRow(string description, string quantity, string unitAmount, string discountPercent, string taxType, decimal lineTax) =>
                csv.AppendLine(string.Join(",",
                    CsvEscape(contact),
                    CsvEscape(invoice.Client?.Email ?? string.Empty),
                    string.Empty, string.Empty, string.Empty, string.Empty,
                    CsvEscape(invoice.Client?.City ?? string.Empty),
                    CsvEscape(invoice.Client?.Province ?? string.Empty),
                    CsvEscape(invoice.Client?.PostalCode ?? string.Empty),
                    CsvEscape(invoice.Client?.Country ?? string.Empty),
                    CsvEscape(invoice.DocumentNumber),
                    string.Empty,
                    CsvEscape(invoice.IssueDate.ToString("yyyy-MM-dd")),
                    CsvEscape((invoice.DueDate ?? invoice.IssueDate).ToString("yyyy-MM-dd")),
                    CsvEscape(invoice.Total.ToString("0.00")),
                    string.Empty,
                    // Decision 38 (2026-12-06): the adviser's own line text goes to Xero exactly as typed.
                    AdviserText(description),
                    CsvEscape(quantity),
                    CsvEscape(unitAmount),
                    CsvEscape(discountPercent),
                    "200",
                    CsvEscape(taxType),
                    CsvEscape(lineTax.ToString("0.00")),
                    string.Empty, string.Empty, string.Empty, string.Empty,
                    CsvEscape(invoice.Currency),
                    string.Empty));

            foreach (var line in lines)
            {
                // 563: a line that is not ticked carries no tax and says so.
                var taxType = line.IsTaxable ? taxedType : "Tax Exempt";
                var lineTax = line.IsTaxable ? Math.Round(line.Amount * invoice.TaxRate, 2) : 0m;
                // 566: a percent off an item goes in Xero's own Discount column. Dollars off an item have
                // no column there, so the unit amount is the price after them.
                var percentOff = line.DiscountAmount > 0 && line.DiscountType == InvoiceDiscountType.Percent;
                var unit = line.DiscountAmount > 0 && !percentOff && line.Quantity != 0 ? Math.Round(line.Amount / line.Quantity, 4) : line.UnitPrice;
                XeroRow(string.IsNullOrWhiteSpace(line.Description) ? "Services" : line.Description, line.Quantity.ToString("0.##"), unit.ToString("0.####"),
                    percentOff ? line.DiscountValue.ToString("0.##") : string.Empty, taxType, lineTax);
            }

            // 566: a discount on the whole invoice is a line of its own, split as the tax was: the taxed
            // lines' share carries the invoice's tax type (and takes its tax back), the rest is exempt.
            if (invoice.DiscountAmount > 0)
            {
                var label = ("Discount " + ClientInvoiceMath.Words(invoice.DiscountType, invoice.DiscountValue)).Trim();
                var itemsTotal = lines.Sum(l => l.Amount);
                var taxableItems = lines.Where(l => l.IsTaxable).Sum(l => l.Amount);
                var taxedShare = invoice.TaxRate == 0 ? 0m : taxableItems - ClientInvoiceMath.TaxableAfterDiscount(itemsTotal, taxableItems, invoice.DiscountAmount);
                var exemptShare = invoice.DiscountAmount - taxedShare;
                if (taxedShare > 0) XeroRow(label, "1", (0m - taxedShare).ToString("0.##"), string.Empty, taxedType, 0m - Math.Round(taxedShare * invoice.TaxRate, 2));
                if (exemptShare > 0) XeroRow(label, "1", (0m - exemptShare).ToString("0.##"), string.Empty, "Tax Exempt", 0m);
            }
        }
        return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv", $"xero-invoices-{period.FileStem}.csv");
    }

    // A month by default (this one, in the adviser's day); a quarter when one is asked for.
    private static (DateTime From, DateTime To, int? Quarter, string Label, string FileStem) StatementPeriod(int? year, int? month, int? quarter, DateTime today)
    {
        var y = Math.Clamp(year ?? today.Year, 2000, 2100);
        if (quarter is >= 1 and <= 4)
        {
            var (from, to) = ClientInvoiceStatement.Quarter(y, quarter.Value);
            return (from, to, quarter, $"Q{quarter} {y} ({from:MMMM d} to {to:MMMM d, yyyy})", $"{y}-q{quarter}");
        }
        var m = Math.Clamp(month ?? today.Month, 1, 12);
        var (monthFrom, monthTo) = ClientInvoiceStatement.Month(y, m);
        return (monthFrom, monthTo, null, monthFrom.ToString("MMMM yyyy"), $"{y}-{m:00}");
    }

    // 683 (audit 2026-11-26, W04-17): the statement and its file read every invoice the adviser ever made, with its
    // client, on each visit. They now read only what the period can show: issued in it, paid in it, or issued by its
    // end and not paid by then (still owed). Payment times are read a day either side, which covers every time zone;
    // ClientInvoiceStatement still decides each day in the adviser's own zone, so every figure is the same as before.
    private async Task<ClientInvoiceStatement> StatementAsync(DateTime from, DateTime to, string? zone)
    {
        var start = from.Date;
        var dayAfter = to.Date.AddDays(1);
        var paidFrom = start.AddDays(-1);
        var paidBefore = dayAfter.AddDays(1);
        var paidAfterEnd = dayAfter.AddDays(-1);
        var invoices = await _db.ClientInvoices.AsNoTracking()
            .Include(i => i.Client)
            .Where(i => i.AgentUserId == AgentId && i.DocumentType == ClientInvoiceDocumentType.Invoice
                        && (i.Status == ClientInvoiceStatus.Sent || i.Status == ClientInvoiceStatus.Approved || i.Status == ClientInvoiceStatus.Paid)
                        && ((i.IssueDate >= start && i.IssueDate < dayAfter)
                            || (i.Status == ClientInvoiceStatus.Paid && i.PaidAt != null && i.PaidAt >= paidFrom && i.PaidAt < paidBefore)
                            || (i.IssueDate < dayAfter && (i.Status != ClientInvoiceStatus.Paid || i.PaidAt == null || i.PaidAt >= paidAfterEnd))))
            .ToListAsync();
        var statement = ClientInvoiceStatement.From(invoices, from, to, zone);
        // The currency is still the one most of the adviser's invoices are in, counted in the database.
        var (currency, _) = await MainCurrencyAsync(_db.ClientInvoices.AsNoTracking()
            .Where(i => i.AgentUserId == AgentId && i.DocumentType == ClientInvoiceDocumentType.Invoice));
        return new ClientInvoiceStatement
        {
            Start = statement.Start,
            End = statement.End,
            Currency = currency,
            Invoiced = statement.Invoiced,
            InvoicedSubtotal = statement.InvoicedSubtotal,
            InvoicedTax = statement.InvoicedTax,
            InvoicedTotal = statement.InvoicedTotal,
            TaxByRate = statement.TaxByRate,
            Received = statement.Received,
            ReceivedTotal = statement.ReceivedTotal,
            OwedAtEnd = statement.OwedAtEnd,
            OwedAtEndCount = statement.OwedAtEndCount
        };
    }

    // 683 (audit 2026-11-26, W04-17): the glance read every invoice the adviser ever made on each visit to the list. It
    // now reads the ones it adds up (unpaid ones, and those paid within the last year, the furthest back the average
    // to pay looks, with a day to spare for time zones) and counts the rest in the database. The numbers are the same.
    private async Task<ClientInvoiceGlance> GlanceAsync(DateTime today, string? zone)
    {
        var money = _db.ClientInvoices.AsNoTracking()
            .Where(i => i.AgentUserId == AgentId && i.DocumentType == ClientInvoiceDocumentType.Invoice
                        && i.Status != ClientInvoiceStatus.Void && i.Status != ClientInvoiceStatus.Draft);
        var paidSince = today.Date.AddYears(-1).AddDays(-1);
        var counted = await money
            .Where(i => i.Status == ClientInvoiceStatus.Sent || i.Status == ClientInvoiceStatus.Approved
                        || (i.Status == ClientInvoiceStatus.Paid && i.PaidAt != null && i.PaidAt >= paidSince))
            .ToListAsync();
        var glance = ClientInvoiceGlance.From(counted, today, zone);
        var (currency, invoiceCount) = await MainCurrencyAsync(money);
        return new ClientInvoiceGlance
        {
            Currency = currency,
            Outstanding = glance.Outstanding,
            OutstandingCount = glance.OutstandingCount,
            Overdue = glance.Overdue,
            OverdueCount = glance.OverdueCount,
            PaidThisMonth = glance.PaidThisMonth,
            PaidThisMonthCount = glance.PaidThisMonthCount,
            PaidLastMonth = glance.PaidLastMonth,
            PaidLastMonthCount = glance.PaidLastMonthCount,
            AverageDaysToPay = glance.AverageDaysToPay,
            PaidInLastYearCount = glance.PaidInLastYearCount,
            InvoiceCount = invoiceCount
        };
    }

    // The currency most of these invoices are in (blank counts as CAD, as the glance and the statement read it), and
    // how many invoices there are: one grouped count in the database instead of every row.
    private static async Task<(string Currency, int Count)> MainCurrencyAsync(IQueryable<ClientInvoice> invoices)
    {
        var counts = await invoices.GroupBy(i => i.Currency).Select(g => new { g.Key, Count = g.Count() }).ToListAsync();
        var currency = counts
            .GroupBy(c => string.IsNullOrWhiteSpace(c.Key) ? "CAD" : c.Key.Trim())
            .Select(g => (Key: g.Key, Count: g.Sum(c => c.Count)))
            .OrderByDescending(g => g.Count).ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key)
            .FirstOrDefault() ?? "CAD";
        return (currency, counts.Sum(c => c.Count));
    }

    public async Task<IActionResult> Index(string documentType = "all", string status = "all", int? clientId = null, string? search = null, int page = 1)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        page = Math.Max(1, page);
        var (glanceZone, glanceToday) = await AgentDayAsync();
        var query = BuildFilteredQuery(documentType, status, clientId, search, glanceToday);

        var totalCount = await query.CountAsync();
        var totalPages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)PageSize));
        page = Math.Min(page, totalPages);

        ViewBag.DocumentType = documentType;
        ViewBag.Status = status;
        ViewBag.ClientId = clientId;
        ViewBag.Search = search;
        ViewBag.Page = page;
        ViewBag.TotalPages = totalPages;
        ViewBag.TotalCount = totalCount;

        // 523: the adviser's money at a glance -- every invoice of theirs, read in their own day
        // (INVARIANTS rule 10), whatever filter the list below is showing.
        ViewBag.Glance = await GlanceAsync(glanceToday, glanceZone);
        ViewBag.Clients = await _db.Clients.AsNoTracking().Where(c => c.AgentUserId == AgentId).OrderBy(c => c.LastName).ThenBy(c => c.FirstName).ToListAsync();

        var invoices = await query
            .OrderByDescending(i => i.IssueDate)
            .Skip((page - 1) * PageSize)
            .Take(PageSize)
            .ToListAsync();

        // 452: the latest email per invoice on this page drives the Delivery column.
        var pageIds = invoices.Select(i => i.Id).ToList();
        var latestEmails = await _db.ClientInvoiceEmails.AsNoTracking()
            .Where(e => pageIds.Contains(e.ClientInvoiceId))
            .OrderByDescending(e => e.CreatedAt)
            .ToListAsync();
        ViewBag.LatestEmail = latestEmails.GroupBy(e => e.ClientInvoiceId).ToDictionary(g => g.Key, g => g.First());

        return View(invoices);
    }

    public async Task<IActionResult> Export(string documentType = "all", string status = "all", int? clientId = null, string? search = null)
    {
        // 683 (audit 2026-11-26, W04-01): no plan check here. This is the export the Terms promise (626: "your
        // data stays yours") and the limited Billing page offers to an adviser whose subscription has lapsed, and
        // the plan check sent exactly that adviser back to Billing with an upgrade message and no file. It reads
        // the adviser's own records and changes nothing.

        var (zone, today) = await AgentDayAsync();
        var invoices = await BuildFilteredQuery(documentType, status, clientId, search, today)
            .OrderByDescending(i => i.IssueDate)
            .ToListAsync();

        var csv = new StringBuilder();
        csv.AppendLine("Document #,Type,Status,Client,Issue Date,Due Date,SubTotal,Tax,Total,Currency,Paid At,Paid Method");
        foreach (var invoice in invoices)
        {
            csv.AppendLine(string.Join(",",
                CsvEscape(invoice.DocumentNumber),
                CsvEscape(invoice.DocumentType.ToString()),
                CsvEscape(invoice.Status.ToString()),
                CsvEscape($"{invoice.Client?.FirstName} {invoice.Client?.LastName}".Trim()),
                CsvEscape(invoice.IssueDate.ToString("yyyy-MM-dd")),
                CsvEscape(invoice.DueDate?.ToString("yyyy-MM-dd") ?? string.Empty),
                CsvEscape(invoice.SubTotal.ToString("0.00")),
                CsvEscape(invoice.TaxAmount.ToString("0.00")),
                CsvEscape(invoice.Total.ToString("0.00")),
                CsvEscape(invoice.Currency),
                CsvEscape(PaidDay(invoice, zone)),
                CsvEscape(invoice.PaidMethod?.ToString() ?? string.Empty)));
        }

        var bytes = Encoding.UTF8.GetBytes(csv.ToString());
        return File(bytes, "text/csv", $"client-invoices-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv");
    }

    // 683 (audit 2026-11-26, W04-09): the day a payment was recorded, in the adviser's own zone as the statement shows it.
    // PaidAt is a UTC instant: printed as it was, a payment at 8 p.m. in Toronto on December 31 was January 1 in the file.
    internal static string PaidDay(ClientInvoice invoice, string? zone) =>
        invoice.PaidAt.HasValue ? AgentTimeZoneHelper.FromUtc(invoice.PaidAt.Value, zone).ToString("yyyy-MM-dd") : string.Empty;

    // Invoices only (not Estimates, a separate QuickBooks concept) - one row per line item, invoice
    // fields repeated per row, matching the flat-file shape QuickBooks Online's own "Import Invoices"
    // wizard expects (Settings -> Import Data). There's no product/service catalog anywhere in this
    // app, so "Product/Service" is a fixed "Services" value QBO will auto-create as an Item on first
    // import; the actual line-item text goes in Description. This can't make QBO mark anything paid -
    // a plain CSV import only creates/updates invoice records, not payment application - so PaidDate
    // is informational only.
    public async Task<IActionResult> ExportQuickBooks(string status = "all", int? clientId = null, string? search = null)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var (zone, today) = await AgentDayAsync();
        var invoices = await BuildFilteredQuery("invoice", status, clientId, search, today)
            .Include(i => i.LineItems)
            .OrderByDescending(i => i.IssueDate)
            .ToListAsync();

        var csv = new StringBuilder();
        // 683 (audit 2026-11-26, W04-04): two tax columns, under the names QuickBooks' import uses. The file had
        // none, so an invoice of $1,000 plus $130 HST was imported as $1,000: receivables and the tax collected
        // were short by the tax on every invoice.
        csv.AppendLine("InvoiceNo,Customer,InvoiceDate,DueDate,Terms,Product/Service,Description,Qty,Rate,Amount,ItemTaxCode,ItemTaxAmount,Currency,Status,PaidDate");
        foreach (var invoice in invoices)
        {
            var customer = $"{invoice.Client?.FirstName} {invoice.Client?.LastName}".Trim();
            var terms = invoice.DueDate.HasValue ? $"Net {Math.Max(0, (invoice.DueDate.Value.Date - invoice.IssueDate.Date).Days)}" : string.Empty;
            var lineItems = invoice.LineItems.OrderBy(l => l.SortOrder).ToList();
            if (lineItems.Count == 0)
            {
                // Still emit one row so the invoice itself isn't silently dropped from the export.
                lineItems.Add(new ClientInvoiceLineItem { Description = string.Empty, Quantity = 1, UnitPrice = invoice.Total, Amount = invoice.Total });
            }

            // The rows of one invoice, tax worked out per row as the Xero export does; written once they are all
            // known, so the cents lost to rounding go on the last taxed row and the rows add up to the invoice.
            var taxCode = invoice.TaxRate == 0 ? "Exempt" : $"{invoice.TaxRegion} {invoice.TaxRate * 100:0.###}%".Trim();
            var rows = new List<(string Description, string Quantity, string Rate, decimal Amount, bool Taxed, decimal Tax)>();
            var noItems = invoice.LineItems.Count == 0;

            foreach (var line in lineItems)
            {
                // 566: with a discount on the item, the rate is the price after it, so quantity x rate
                // is still the amount.
                var rate = line.DiscountAmount > 0 && line.Quantity != 0
                    ? Math.Round(line.Amount / line.Quantity, 4).ToString("0.00##")
                    : line.UnitPrice.ToString("0.00");
                // An invoice with no items is one row holding its total, tax included: no tax of its own.
                var taxed = !noItems && line.IsTaxable && invoice.TaxRate != 0;
                rows.Add((line.Description, line.Quantity.ToString("0.##"), rate, line.Amount, taxed, taxed ? Math.Round(line.Amount * invoice.TaxRate, 2) : 0m));
            }

            // 566: a discount on the whole invoice is a row of its own, so the rows add up to the invoice. Split as
            // the tax was (683): the taxed items' share takes its tax back, the rest carries none.
            if (invoice.DiscountAmount > 0)
            {
                var label = ("Discount " + ClientInvoiceMath.Words(invoice.DiscountType, invoice.DiscountValue)).Trim();
                var itemsTotal = lineItems.Sum(l => l.Amount);
                var taxableItems = lineItems.Where(l => l.IsTaxable).Sum(l => l.Amount);
                var taxedShare = invoice.TaxRate == 0 || noItems ? 0m : taxableItems - ClientInvoiceMath.TaxableAfterDiscount(itemsTotal, taxableItems, invoice.DiscountAmount);
                var exemptShare = invoice.DiscountAmount - taxedShare;
                if (taxedShare > 0) rows.Add((label, "1", (0m - taxedShare).ToString("0.00"), 0m - taxedShare, true, 0m - Math.Round(taxedShare * invoice.TaxRate, 2)));
                if (exemptShare > 0) rows.Add((label, "1", (0m - exemptShare).ToString("0.00"), 0m - exemptShare, false, 0m));
            }

            var lastTaxed = rows.FindLastIndex(r => r.Taxed);
            if (lastTaxed >= 0 && !noItems)
            {
                var row = rows[lastTaxed];
                rows[lastTaxed] = row with { Tax = row.Tax + (invoice.TaxAmount - rows.Sum(r => r.Tax)) };
            }

            foreach (var row in rows)
            {
                csv.AppendLine(string.Join(",",
                    CsvEscape(invoice.DocumentNumber),
                    CsvEscape(customer),
                    CsvEscape(invoice.IssueDate.ToString("yyyy-MM-dd")),
                    CsvEscape(invoice.DueDate?.ToString("yyyy-MM-dd") ?? string.Empty),
                    CsvEscape(terms),
                    CsvEscape("Services"),
                    // Decision 38 (2026-12-06): the adviser's own line text goes to QuickBooks exactly as typed.
                    AdviserText(row.Description),
                    CsvEscape(row.Quantity),
                    CsvEscape(row.Rate),
                    CsvEscape(row.Amount.ToString("0.00")),
                    CsvEscape(noItems ? string.Empty : row.Taxed ? taxCode : "Exempt"),
                    CsvEscape(noItems ? string.Empty : row.Tax.ToString("0.00")),
                    CsvEscape(invoice.Currency),
                    CsvEscape(invoice.Status.ToString()),
                    CsvEscape(PaidDay(invoice, zone))));
            }
        }

        var bytes = Encoding.UTF8.GetBytes(csv.ToString());
        return File(bytes, "text/csv", $"quickbooks-invoices-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv");
    }

    public async Task<IActionResult> Create(ClientInvoiceDocumentType documentType = ClientInvoiceDocumentType.Invoice)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        await LoadClientsAsync();
        // 564: a new document is dated the adviser's own today (it was the UTC date, which is tomorrow
        // from eight in the evening in Toronto).
        var (_, today) = await AgentDayAsync();
        return View("Edit", new ClientInvoiceEditViewModel { DocumentType = documentType, IssueDate = today, DueDate = today.AddDays(15) });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Create(ClientInvoiceEditViewModel model)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == model.ClientId && c.AgentUserId == AgentId);
        if (client == null)
        {
            ModelState.AddModelError(nameof(model.ClientId), "Choose a client.");
        }
        if (model.LineItems.Count == 0 || model.LineItems.All(l => string.IsNullOrWhiteSpace(l.Description)))
        {
            ModelState.AddModelError(string.Empty, "Add at least one line item.");
        }
        CheckFitsTheColumns(model);
        if (!ModelState.IsValid)
        {
            await LoadClientsAsync();
            return View("Edit", model);
        }

        var invoice = new ClientInvoice
        {
            AgentUserId = AgentId,
            ClientId = model.ClientId,
            DocumentType = model.DocumentType,
            Status = ClientInvoiceStatus.Draft,
            IssueDate = model.IssueDate,
            DueDate = model.DocumentType == ClientInvoiceDocumentType.Invoice ? model.DueDate : null,
            Notes = model.Notes?.Trim(),
            ViewToken = Guid.NewGuid().ToString("N"),
            DocumentNumber = await _invoiceService.GenerateDocumentNumberAsync(AgentId, model.DocumentType)
        };

        ApplyDiscount(invoice, model);
        ApplyLineItems(invoice, model.LineItems, model.DiscountMode);
        await ApplyTotalsAsync(invoice, client!);

        _db.ClientInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        TempData["Success"] = $"{(model.DocumentType == ClientInvoiceDocumentType.Estimate ? "Estimate" : "Invoice")} {invoice.DocumentNumber} created.";
        return RedirectToAction(nameof(Details), new { id = invoice.Id });
    }

    public async Task<IActionResult> Edit(int id)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var invoice = await _db.ClientInvoices.Include(i => i.LineItems).FirstOrDefaultAsync(i => i.Id == id && i.AgentUserId == AgentId);
        if (invoice == null) return NotFound();
        if (invoice.Status != ClientInvoiceStatus.Draft)
        {
            TempData["Error"] = "Only drafts can be edited.";
            return RedirectToAction(nameof(Details), new { id });
        }

        await LoadClientsAsync();
        return View(new ClientInvoiceEditViewModel
        {
            Id = invoice.Id,
            DocumentType = invoice.DocumentType,
            ClientId = invoice.ClientId,
            IssueDate = invoice.IssueDate,
            DueDate = invoice.DueDate,
            Notes = invoice.Notes,
            // 566: the discount as it was saved -- on the whole invoice, on the items, or none.
            DiscountMode = invoice.DiscountAmount > 0 ? ClientInvoiceMath.ModeInvoice
                : invoice.LineItems.Any(l => l.DiscountAmount > 0) ? ClientInvoiceMath.ModeLines : ClientInvoiceMath.ModeNone,
            DiscountType = invoice.DiscountAmount > 0 ? invoice.DiscountType : InvoiceDiscountType.Percent,
            DiscountValue = invoice.DiscountAmount > 0 ? invoice.DiscountValue : 0m,
            LineItems = invoice.LineItems.OrderBy(l => l.SortOrder).Select(l => new ClientInvoiceLineItemInputModel
            {
                Description = l.Description,
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice,
                IsTaxable = l.IsTaxable,
                DiscountType = l.DiscountAmount > 0 ? l.DiscountType : InvoiceDiscountType.Percent,
                DiscountValue = l.DiscountAmount > 0 ? l.DiscountValue : 0m
            }).ToList()
        });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Edit(int id, ClientInvoiceEditViewModel model)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var invoice = await _db.ClientInvoices.Include(i => i.LineItems).FirstOrDefaultAsync(i => i.Id == id && i.AgentUserId == AgentId);
        if (invoice == null) return NotFound();
        if (invoice.Status != ClientInvoiceStatus.Draft)
        {
            TempData["Error"] = "Only drafts can be edited.";
            return RedirectToAction(nameof(Details), new { id });
        }

        var client = await _db.Clients.FirstOrDefaultAsync(c => c.Id == model.ClientId && c.AgentUserId == AgentId);
        if (client == null)
        {
            ModelState.AddModelError(nameof(model.ClientId), "Choose a client.");
        }
        if (model.LineItems.Count == 0 || model.LineItems.All(l => string.IsNullOrWhiteSpace(l.Description)))
        {
            ModelState.AddModelError(string.Empty, "Add at least one line item.");
        }
        CheckFitsTheColumns(model);
        if (!ModelState.IsValid)
        {
            await LoadClientsAsync();
            model.Id = id;
            return View(model);
        }

        invoice.ClientId = model.ClientId;
        invoice.IssueDate = model.IssueDate;
        invoice.DueDate = invoice.DocumentType == ClientInvoiceDocumentType.Invoice ? model.DueDate : null;
        invoice.Notes = model.Notes?.Trim();
        invoice.UpdatedAt = DateTime.UtcNow;

        _db.ClientInvoiceLineItems.RemoveRange(invoice.LineItems);
        invoice.LineItems.Clear();
        ApplyDiscount(invoice, model);
        ApplyLineItems(invoice, model.LineItems, model.DiscountMode);
        await ApplyTotalsAsync(invoice, client!);

        await _db.SaveChangesAsync();

        TempData["Success"] = "Draft updated.";
        return RedirectToAction(nameof(Details), new { id });
    }

    public async Task<IActionResult> Details(int id)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var invoice = await _db.ClientInvoices
            .Include(i => i.LineItems)
            .Include(i => i.Client)
            .FirstOrDefaultAsync(i => i.Id == id && i.AgentUserId == AgentId);
        if (invoice == null) return NotFound();

        ViewBag.Agent = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == AgentId);
        // 515: the adviser's website logo brands the document, when they have one.
        ViewBag.LogoUrl = await _db.AgentWebsites.AsNoTracking().Where(w => w.AgentUserId == AgentId).Select(w => w.LogoUrl).FirstOrDefaultAsync();
        ViewBag.PublicUrl = BuildPublicDocumentUrl(invoice.ViewToken);
        // 688: the pay options the client will see, so the page can say when there are none.
        var methods = await _db.AgentPaymentMethods.AsNoTracking().Where(m => m.AgentUserId == AgentId).ToListAsync();
        ViewBag.PayOptions = PaymentMethodLinks.OptionsFor(methods, (ViewBag.Agent as AgentUser)?.DefaultPaymentLink, invoice);
        // 452: what happened to each email this invoice generated, newest first.
        ViewBag.EmailHistory = await _db.ClientInvoiceEmails.AsNoTracking()
            .Where(e => e.ClientInvoiceId == invoice.Id)
            .OrderByDescending(e => e.CreatedAt)
            .ToListAsync();
        return View(invoice);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Send(int id)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        // 542: the line items name what the invoice is for in the email.
        var invoice = await _db.ClientInvoices.Include(i => i.Client).Include(i => i.AgentUser).Include(i => i.LineItems).FirstOrDefaultAsync(i => i.Id == id && i.AgentUserId == AgentId);
        if (invoice == null) return NotFound();
        if (string.IsNullOrWhiteSpace(invoice.Client?.Email))
        {
            TempData["Error"] = "This client has no email address on file.";
            return RedirectToAction(nameof(Details), new { id });
        }
        // 683 (audit 2026-11-26, W04-02): a void document is not emailed. From a tab opened before it was voided
        // the button still posted here, and the send brought it back as Sent: into aging and automatic reminders.
        if (invoice.Status == ClientInvoiceStatus.Void)
        {
            TempData["Error"] = $"{(invoice.DocumentType == ClientInvoiceDocumentType.Estimate ? "Estimate" : "Invoice")} {invoice.DocumentNumber} is void, so it was not emailed.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // 683 (X02-03, the review of batch 31): the same document is not emailed to the same address again within
        // two minutes of the last copy that went (the invoice's own email history says when: ClientInvoiceEmailLog).
        // This is what keeps one person from being mailed over and over; asked before the hour's allowance, so a
        // refused press costs none of it. A copy that failed, or one that went to an address since corrected, does
        // not hold the next one back.
        var sentTo = invoice.Client.Email.Length <= 200 ? invoice.Client.Email : invoice.Client.Email[..200];   // as the history keeps it
        var lastCopyAt = await _db.ClientInvoiceEmails.AsNoTracking()
            .Where(e => e.ClientInvoiceId == invoice.Id && e.Kind == ClientInvoiceEmailKind.Send && e.SentAt != null && e.ToEmail == sentTo)
            .MaxAsync(e => e.SentAt);
        if (AdviserSendAllowances.TooSoonForSameRecipient(lastCopyAt, DateTime.UtcNow))
        {
            TempData["Error"] = $"{(invoice.DocumentType == ClientInvoiceDocumentType.Estimate ? "Estimate" : "Invoice")} {invoice.DocumentNumber} was emailed to this client a moment ago. Please wait two minutes before sending it again.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // 683 (X02-03): the hour's invoice and estimate emails for the account (InvoiceSendsAnHour), asked when one
        // is about to go. A send the provider then refuses still counts.
        if (!await AdviserSendAllowances.TryTakeHourlyAsync(_db, AgentId, AdviserSendAllowances.InvoiceSend,
                AdviserSendAllowances.InvoiceSendsAnHour, DateTime.UtcNow))
        {
            TempData["Error"] = AdviserSendAllowances.HourlyRefusal(AdviserSendAllowances.InvoiceSendsAnHour, "invoices and estimates");
            return RedirectToAction(nameof(Details), new { id });
        }

        // 542: a letter from the adviser, not a bare button (the owner's estimate in that shape went to
        // Yahoo's Spam): the greeting, the number, amount, dates and items, and the adviser's sign-off.
        var html = IPRO.Scheduler.ClientInvoiceEmail.Html(invoice, BuildPublicDocumentUrl(invoice.ViewToken));
        var docLabelCap = invoice.DocumentType == ClientInvoiceDocumentType.Estimate ? "Estimate" : "Invoice";
        // 530: the business names the email, so the client knows whose invoice it is before opening it.
        var business = AdviserSender.BusinessName(invoice.AgentUser);
        var subject = business.Length == 0 ? $"{docLabelCap} {invoice.DocumentNumber}" : $"{docLabelCap} {invoice.DocumentNumber} from {business}";

        // 452 (2026-09-02): the mail goes FIRST and the invoice only becomes Sent once the provider
        // accepted it. Until this change the status was stamped before the send and the provider's
        // answer was thrown away, so a rejected address or a quota refusal still showed "Invoice
        // sent to x" -- and the agent had no way to know. Every attempt is recorded, with the
        // provider's message id so the delivery pipeline can report Delivered / Bounced on it.
        var result = await _email.SendDetailedAsync(invoice.Client.Email, $"{invoice.Client.FirstName} {invoice.Client.LastName}".Trim(), subject, html, customArgs: AdviserSender.Tags(invoice.AgentUser, EmailStreams.Notify), replyToEmail: AdviserSender.ReplyToEmail(invoice.AgentUser), replyToName: AdviserSender.ReplyToName(invoice.AgentUser));
        await ClientInvoiceEmailLog.RecordAsync(_db, invoice, ClientInvoiceEmailKind.Send, invoice.Client.Email, subject, result.Success, result.ProviderMessageId, result.Message);
        if (!result.Success)
        {
            TempData["Error"] = $"{docLabelCap} {invoice.DocumentNumber} could not be sent to {invoice.Client.Email}: {result.Message} Nothing was changed; check the client's email address and try again.";
            return RedirectToAction(nameof(Details), new { id });
        }

        // A5-M-RESEND (fixed 2026-08-20): re-sending a PAID invoice used to flip it back to Sent,
        // which put it straight back into the overdue-reminder query -- the client got dunned for
        // a bill they had already settled. A resend of a paid invoice is just a copy.
        //
        // 683 (W04-02): and only a DRAFT becomes Sent. "Resend email" on an estimate the client had approved (or
        // declined) turned it back into Sent: "Convert to Invoice" went away and the client's page asked them to
        // approve again. A resend of anything already sent, approved, declined or paid is a copy.
        if (invoice.Status == ClientInvoiceStatus.Draft)
        {
            invoice.Status = ClientInvoiceStatus.Sent;
        }
        invoice.SentAt = DateTime.UtcNow;
        invoice.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = $"{docLabelCap} sent to {invoice.Client.Email}.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> MarkPaid(int id, ClientInvoicePaymentMethod method)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var invoice = await _db.ClientInvoices.FirstOrDefaultAsync(i => i.Id == id && i.AgentUserId == AgentId);
        if (invoice == null) return NotFound();

        // 683 (audit 2026-11-26, W04-07, found with W04-05's tests): only the page hid this button; the action
        // took any document in any state. From a tab opened earlier, a voided invoice was marked paid, a paid
        // one was marked again (its paid date and method overwritten), and an estimate became "Paid".
        var label = $"{(invoice.DocumentType == ClientInvoiceDocumentType.Estimate ? "Estimate" : "Invoice")} {invoice.DocumentNumber}";
        var refusal = invoice.DocumentType != ClientInvoiceDocumentType.Invoice ? $"{label} is an estimate: convert it to an invoice, then mark that paid."
            : invoice.Status == ClientInvoiceStatus.Paid ? $"{label} is already marked paid. Nothing was changed."
            : invoice.Status == ClientInvoiceStatus.Void ? $"{label} is void, so it was not marked paid."
            : invoice.Status is not (ClientInvoiceStatus.Sent or ClientInvoiceStatus.Approved) ? $"{label} has not been sent yet. Send it to the client first, then mark it paid."
            : null;
        if (refusal != null)
        {
            TempData["Error"] = refusal;
            return RedirectToAction(nameof(Details), new { id });
        }

        invoice.Status = ClientInvoiceStatus.Paid;
        invoice.PaidAt = DateTime.UtcNow;
        invoice.PaidMethod = method;
        invoice.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = "Invoice marked as paid.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Void(int id)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var invoice = await _db.ClientInvoices.FirstOrDefaultAsync(i => i.Id == id && i.AgentUserId == AgentId);
        if (invoice == null) return NotFound();

        // 683 (W04-07): a paid document is not voided (the payment stays on the books), and a void one is
        // not voided again. The page shows no Void button for either; an earlier tab still had it.
        if (invoice.Status is ClientInvoiceStatus.Paid or ClientInvoiceStatus.Void)
        {
            var label = $"{(invoice.DocumentType == ClientInvoiceDocumentType.Estimate ? "Estimate" : "Invoice")} {invoice.DocumentNumber}";
            TempData["Error"] = invoice.Status == ClientInvoiceStatus.Paid ? $"{label} is paid, so it cannot be voided." : $"{label} is already void.";
            return RedirectToAction(nameof(Details), new { id });
        }

        invoice.Status = ClientInvoiceStatus.Void;
        invoice.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = $"{(invoice.DocumentType == ClientInvoiceDocumentType.Estimate ? "Estimate" : "Invoice")} voided.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> ConvertToInvoice(int id)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var invoice = await _db.ClientInvoices.FirstOrDefaultAsync(i => i.Id == id && i.AgentUserId == AgentId);
        if (invoice == null) return NotFound();
        if (invoice.DocumentType != ClientInvoiceDocumentType.Estimate || invoice.Status != ClientInvoiceStatus.Approved)
        {
            TempData["Error"] = "Only an approved estimate can be converted to an invoice.";
            return RedirectToAction(nameof(Details), new { id });
        }

        invoice.DocumentType = ClientInvoiceDocumentType.Invoice;
        invoice.Status = ClientInvoiceStatus.Draft;
        invoice.DocumentNumber = await _invoiceService.GenerateDocumentNumberAsync(AgentId, ClientInvoiceDocumentType.Invoice);
        var (_, today) = await AgentDayAsync();   // 564: the adviser's own day
        invoice.IssueDate = today;
        invoice.DueDate = today.AddDays(15);
        invoice.SentAt = null;
        invoice.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        TempData["Success"] = $"Converted to invoice {invoice.DocumentNumber}.";
        return RedirectToAction(nameof(Details), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Duplicate(int id)
    {
        var gate = await RequireClientInvoicingAccessAsync();
        if (gate != null) return gate;

        var source = await _db.ClientInvoices.Include(i => i.LineItems).Include(i => i.Client).FirstOrDefaultAsync(i => i.Id == id && i.AgentUserId == AgentId);
        if (source == null) return NotFound();

        var (_, today) = await AgentDayAsync();   // 564: the adviser's own day
        var copy = new ClientInvoice
        {
            AgentUserId = AgentId,
            ClientId = source.ClientId,
            DocumentType = source.DocumentType,
            Status = ClientInvoiceStatus.Draft,
            IssueDate = today,
            DueDate = source.DocumentType == ClientInvoiceDocumentType.Invoice ? today.AddDays(15) : null,
            Notes = source.Notes,
            ViewToken = Guid.NewGuid().ToString("N"),
            DocumentNumber = await _invoiceService.GenerateDocumentNumberAsync(AgentId, source.DocumentType),
            DiscountType = source.DiscountType,     // 566: the copy keeps the discount, on the invoice and on its items
            DiscountValue = source.DiscountValue,
            DiscountAmount = source.DiscountAmount,
            SubTotal = source.SubTotal,
            TaxRegion = source.TaxRegion,
            TaxRate = source.TaxRate,
            TaxAmount = source.TaxAmount,
            Total = source.Total,
            Currency = source.Currency,
            LineItems = source.LineItems.OrderBy(l => l.SortOrder).Select(l => new ClientInvoiceLineItem
            {
                Description = l.Description,
                Quantity = l.Quantity,
                UnitPrice = l.UnitPrice,
                DiscountType = l.DiscountType,
                DiscountValue = l.DiscountValue,
                DiscountAmount = l.DiscountAmount,
                Amount = l.Amount,
                IsTaxable = l.IsTaxable,
                SortOrder = l.SortOrder
            }).ToList()
        };
        // 563: the copy is taxed by what is true today (the client may have a province now), not by
        // the figures the original was saved with.
        if (source.Client != null)
        {
            await ApplyTotalsAsync(copy, source.Client);
        }

        _db.ClientInvoices.Add(copy);
        await _db.SaveChangesAsync();

        TempData["Success"] = $"Duplicated as {copy.DocumentNumber}.";
        return RedirectToAction(nameof(Details), new { id = copy.Id });
    }

    private async Task LoadClientsAsync()
    {
        var clients = await _db.Clients.AsNoTracking().Where(c => c.AgentUserId == AgentId).OrderBy(c => c.LastName).ThenBy(c => c.FirstName).ToListAsync();
        ViewBag.Clients = clients;
        // 563: the editor shows the subtotal, the tax and the total while the invoice is written, so
        // it needs each client's rule (the same one the save applies).
        var business = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == AgentId);
        var rates = await _invoiceService.ActiveTaxRatesAsync();
        ViewBag.TaxByClient = clients.ToDictionary(c => c.Id, c => IPRO.Business.Services.ClientInvoiceTaxRules.Resolve(c, business, rates));
        // 570: the editor reminds a business that charges tax and has no GST/HST number on its Profile.
        ViewBag.TaxNumberMissing = string.IsNullOrWhiteSpace(business?.TaxRegistrationNumber);
        // 568: what this business has invoiced before, offered in the editor as a description is typed.
        ViewBag.RememberedItems = await RememberedInvoiceItems.ForAgentAsync(_db, AgentId);
    }

    // 566: one discount on the whole document, when that is where the editor says the discount is.
    // 683 (audit 2026-11-26, W04-19): a line's description is varchar(500), the notes varchar(2000) and every amount
    // decimal(10,2); a longer text or a bigger figure failed the save with an error page and the typed document was
    // lost. Now the form comes back, as typed, with a message. The total is checked with room for the highest tax.
    private const int MaxLineDescription = 500, MaxNotes = 2000;
    private const decimal MaxAmount = 99_999_999.99m;

    private void CheckFitsTheColumns(ClientInvoiceEditViewModel model)
    {
        InvoiceLineRules.CheckQuantities(ModelState, model.LineItems);   // 683 (audit 2026-11-26, W10-23)
        var notes = model.Notes?.Trim() ?? string.Empty;
        if (notes.Length > MaxNotes)
        {
            ModelState.AddModelError(nameof(model.Notes), $"The notes can be at most {MaxNotes:N0} characters (they have {notes.Length:N0}).");
        }
        var tooBig = Math.Abs(model.DiscountValue ?? 0m) > MaxAmount;
        var lines = model.LineItems ?? new List<ClientInvoiceLineItemInputModel>();
        var gross = 0m;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var description = line.Description?.Trim() ?? string.Empty;
            if (description.Length == 0) continue;   // a line with no description is not saved
            if (description.Length > MaxLineDescription)
            {
                ModelState.AddModelError($"LineItems[{i}].Description", $"Line {i + 1}: a description can be at most {MaxLineDescription} characters (it has {description.Length:N0}). Put the rest in the notes.");
            }
            if (Math.Abs(line.Quantity) > MaxAmount || Math.Abs(line.UnitPrice) > MaxAmount || Math.Abs(line.DiscountValue ?? 0m) > MaxAmount)
            {
                tooBig = true;
                continue;
            }
            gross += Math.Abs(ClientInvoiceMath.LineGross(line.Quantity, line.UnitPrice));   // a quantity of 0 is saved as 1 (batch 17 review)
        }
        if (tooBig || gross * 1.2m > MaxAmount)
        {
            ModelState.AddModelError(string.Empty, "An amount is larger than an invoice can hold. Check the quantities and prices.");
        }
    }

    private static void ApplyDiscount(ClientInvoice invoice, ClientInvoiceEditViewModel model)
    {
        var typed = model.DiscountValue ?? 0m;
        var onInvoice = ClientInvoiceMath.CleanMode(model.DiscountMode) == ClientInvoiceMath.ModeInvoice && typed > 0 && model.DiscountType != InvoiceDiscountType.None;
        invoice.DiscountType = onInvoice ? model.DiscountType : InvoiceDiscountType.None;
        invoice.DiscountValue = !onInvoice ? 0m : model.DiscountType == InvoiceDiscountType.Percent ? Math.Min(typed, 100m) : typed;
    }

    // 566: a line's amount is quantity x unit price less its own discount, when the discount is on the items.
    private static void ApplyLineItems(ClientInvoice invoice, List<ClientInvoiceLineItemInputModel> lineItems, string? discountMode = null)
    {
        var onLines = ClientInvoiceMath.CleanMode(discountMode) == ClientInvoiceMath.ModeLines;
        var sortOrder = 0;
        foreach (var item in lineItems.Where(l => !string.IsNullOrWhiteSpace(l.Description)))
        {
            var gross = ClientInvoiceMath.LineGross(item.Quantity, item.UnitPrice);
            var typed = item.DiscountValue ?? 0m;
            var discount = onLines ? ClientInvoiceMath.Discount(gross, item.DiscountType, typed) : 0m;
            invoice.LineItems.Add(new ClientInvoiceLineItem
            {
                Description = item.Description!.Trim(),
                Quantity = item.Quantity <= 0 ? 1 : item.Quantity,
                UnitPrice = item.UnitPrice,
                DiscountType = discount > 0 ? item.DiscountType : InvoiceDiscountType.None,
                DiscountValue = discount <= 0 ? 0m : item.DiscountType == InvoiceDiscountType.Percent ? Math.Min(typed, 100m) : typed,
                DiscountAmount = discount,
                Amount = gross - discount,
                IsTaxable = item.IsTaxable,
                SortOrder = sortOrder++
            });
        }
    }

    // 563: tax is charged on the lines that are ticked, at the client's province's rate or, when
    // the client has no province on file, the business's own (ClientInvoiceTaxRules).
    // 566: and on the price after any discount (ClientInvoiceMath). SubTotal is what is left after
    // a discount on the whole invoice, so SubTotal + TaxAmount is still the Total.
    private async Task ApplyTotalsAsync(ClientInvoice invoice, Client client)
    {
        var totals = ClientInvoiceMath.Totals(invoice.LineItems.Select(l => (l.Amount, l.IsTaxable)), invoice.DiscountType, invoice.DiscountValue);
        invoice.DiscountAmount = totals.InvoiceDiscount;
        if (totals.InvoiceDiscount <= 0)
        {
            invoice.DiscountType = InvoiceDiscountType.None;
            invoice.DiscountValue = 0m;
        }
        invoice.SubTotal = totals.SubTotal;
        var business = await _db.AgentUsers.AsNoTracking().FirstOrDefaultAsync(a => a.Id == AgentId);
        var tax = await _invoiceService.CalculateTaxAsync(client, business, totals.TaxableAmount);
        invoice.TaxRate = tax.Rate;
        invoice.TaxAmount = tax.Amount;
        invoice.TaxRegion = tax.Region;
        invoice.Total = invoice.SubTotal + invoice.TaxAmount;
    }

    private IQueryable<ClientInvoice> BuildFilteredQuery(string documentType, string status, int? clientId, string? search, DateTime today)
    {
        var query = _db.ClientInvoices
            .AsNoTracking()
            .Include(i => i.Client)
            .Where(i => i.AgentUserId == AgentId);

        query = documentType?.Trim().ToLowerInvariant() switch
        {
            "estimate" => query.Where(i => i.DocumentType == ClientInvoiceDocumentType.Estimate),
            "invoice" => query.Where(i => i.DocumentType == ClientInvoiceDocumentType.Invoice),
            _ => query
        };

        query = status?.Trim().ToLowerInvariant() switch
        {
            "draft" => query.Where(i => i.Status == ClientInvoiceStatus.Draft),
            "sent" => query.Where(i => i.Status == ClientInvoiceStatus.Sent),
            "approved" => query.Where(i => i.Status == ClientInvoiceStatus.Approved),
            "declined" => query.Where(i => i.Status == ClientInvoiceStatus.Declined),
            "paid" => query.Where(i => i.Status == ClientInvoiceStatus.Paid),
            "void" => query.Where(i => i.Status == ClientInvoiceStatus.Void),
            // 523 (slice 2): what is owed and past its due date, in the adviser's own day.
            "overdue" => query.Where(i => i.DocumentType == ClientInvoiceDocumentType.Invoice
                                          && (i.Status == ClientInvoiceStatus.Sent || i.Status == ClientInvoiceStatus.Approved)
                                          && i.DueDate != null && i.DueDate < today),
            _ => query
        };

        if (clientId.HasValue)
        {
            query = query.Where(i => i.ClientId == clientId.Value);
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(i =>
                i.DocumentNumber.Contains(search) ||
                i.Client.FirstName.Contains(search) ||
                i.Client.LastName.Contains(search) ||
                i.Client.Email.Contains(search));
        }

        return query;
    }

    // 678 (audit E-3): formula cells neutralized too (CsvCell).
    private static string CsvEscape(string? value) => IPRO.Utility.CsvCell.Escape(value);

    // Decision 38 (2026-12-06): an invoice line description only the adviser types (ApplyLineItems here, copied by the
    // recurring job from the adviser's schedule), kept as typed in the Xero and QuickBooks files; still CSV-quoted.
    private static string AdviserText(string? value) => IPRO.Utility.CsvCell.QuoteOnly(value);

    private async Task<IActionResult?> RequireClientInvoicingAccessAsync()
    {
        var access = await _entitlements.GetAccessAsync(AgentId, PackageFeatureCodes.ClientInvoicing);
        if (access.IsIncluded) return null;
        TempData["Error"] = access.UpgradeMessage;
        return RedirectToAction("Index", "Billing");
    }
}
