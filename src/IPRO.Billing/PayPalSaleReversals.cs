using System.Globalization;
using System.Text.Json;
using IPRO.DataAccess;
using IPRO.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace IPRO.Billing;

// Decision 44 (2026-12-06), 683 (audit 2026-11-26, B01-25; TODO 724): a refund or a chargeback PayPal makes on an
// adviser's payment to iPro was acknowledged and ignored: the invoice stayed paid, revenue counted the money, and
// nobody heard of it until they looked at PayPal. The owner's decision: record it on the invoice, take it out of
// revenue, and list the account under "Needs attention" in SuperAdmin. NOTHING automatic for the adviser: no email,
// no lock, no change to the subscription.
//
// What each notice becomes (one PayPalSaleReversal row per PayPal id, so a resent notice changes nothing):
// - a refund: netted in Revenue (and the dashboard's 30 days) unless a credit note already covers it. The owner's own
//   refunds (a cancellation's unused time, a Refer a Friend reward) are made at PayPal too, so PayPal reports them
//   here as well; once he marks them in Refunds, their credit note nets them and this row is not counted twice.
// - a chargeback (reversal): always netted; the buyer's bank took the money back.
// - a dispute opened: listed for attention only; no money has moved yet (a lost dispute arrives as a refund or a
//   reversal of its own).
public static class PayPalSaleReversals
{
    // What one PayPal notice says. Amount is positive (a reversal's total comes negative).
    public sealed record Notice(string Kind, string Reference, string SaleId, string SubscriptionId, decimal Amount, string Currency);

    // One row as SuperAdmin's pages show it.
    public sealed record Entry(PayPalSaleReversal Row, string InvoiceNumber, string Adviser, bool CoveredByCreditNote)
    {
        public bool NeedsAttention => Row.ReviewedAt == null && !CoveredByCreditNote && Row.FundsReturnedAt == null;
        public string What => Row.Kind switch
        {
            PayPalSaleReversal.RefundKind => "Refunded at PayPal",
            PayPalSaleReversal.ReversalKind when Row.FundsReturnedAt != null => "Chargeback won: funds returned to iPro",
            PayPalSaleReversal.ReversalKind => "Chargeback (payment reversed)",
            _ => "Dispute opened at PayPal"
        };
    }

    // The PayPal event types this reads; the PayPal app's webhook must be subscribed to them (TODO 724).
    public static string? KindOf(string? eventType) => eventType switch
    {
        "PAYMENT.SALE.REFUNDED" or "PAYMENT.CAPTURE.REFUNDED" => PayPalSaleReversal.RefundKind,
        "PAYMENT.SALE.REVERSED" or "PAYMENT.CAPTURE.REVERSED" => PayPalSaleReversal.ReversalKind,
        "CUSTOMER.DISPUTE.CREATED" => PayPalSaleReversal.DisputeKind,
        _ => null
    };

    // Reads the notice. A refund's resource is the refund (its id, sale_id, amount.total; v2 captures: amount.value and
    // a link "up" to the capture); a dispute's names the sale in disputed_transactions[].seller_transaction_id.
    public static Notice? Read(string? eventType, JsonElement root, JsonElement resource)
    {
        var kind = KindOf(eventType);
        if (kind == null) return null;

        string reference, sale, subscription = string.Empty;
        decimal amount;
        string currency;
        if (kind == PayPalSaleReversal.DisputeKind)
        {
            reference = First(Text(resource, "dispute_id"), Text(resource, "id"));
            sale = string.Empty;
            if (resource.ValueKind == JsonValueKind.Object &&
                resource.TryGetProperty("disputed_transactions", out var transactions) && transactions.ValueKind == JsonValueKind.Array)
            {
                foreach (var transaction in transactions.EnumerateArray())
                {
                    sale = Text(transaction, "seller_transaction_id");
                    if (sale.Length > 0) break;
                }
            }
            (amount, currency) = Money(resource, "dispute_amount");
        }
        else
        {
            reference = Text(resource, "id");
            // Review fix (batch 23): parent_payment is a payment (PAY-...), never the sale, so it is not read here. A body
            // that names no sale is completed from PayPal by the caller (PayPalBillingService.RefundSaleIdAsync).
            sale = First(Text(resource, "sale_id"), Text(resource, "capture_id"), LinkedSale(resource));
            // A notice whose resource is the sale itself (no sale_id, no link to one): the sale is its own id.
            if (sale.Length == 0 && string.Equals(Text(root, "resource_type"), "sale", StringComparison.OrdinalIgnoreCase)) sale = reference;
            subscription = Text(resource, "billing_agreement_id");
            (amount, currency) = Money(resource, "amount");
        }
        if (reference.Length == 0) reference = Text(root, "id");   // the event's own id, the same on a resend
        return new Notice(kind, Clip(reference, PayPalSaleReversal.ReferenceLength), Clip(sale, PayPalSaleReversal.ReferenceLength),
            subscription, Math.Abs(amount), currency);
    }

    // Records the notice once. True when this call wrote the row; false for a resend, or a notice with no id at all.
    public static async Task<bool> RecordAsync(IPRODbContext db, Notice notice, DateTime nowUtc, ILogger logger)
    {
        if (notice.Reference.Length == 0)
        {
            logger.LogWarning("PayPal {Kind} notice carried no id; nothing was recorded.", notice.Kind);
            return false;
        }
        var rows = db.Set<PayPalSaleReversal>();
        if (await rows.AsNoTracking().AnyAsync(r => r.Kind == notice.Kind && r.PayPalReference == notice.Reference)) return false;

        // The invoice the payment paid: its PayPal reference holds the sale (alone or in a comma-separated list).
        Invoice? invoice = null;
        if (notice.SaleId.Length > 0)
        {
            var sale = notice.SaleId;
            var candidates = await db.Invoices.AsNoTracking().Where(i => i.PayPalTransactionId.Contains(sale)).ToListAsync();
            invoice = candidates
                .Where(i => CreditNotes.SaleIds(i.PayPalTransactionId).Contains(sale, StringComparer.Ordinal))
                .OrderByDescending(i => i.IsPaid)
                .ThenByDescending(i => i.IssuedAt)
                .FirstOrDefault();
        }
        int? agentId = invoice?.AgentUserId;
        int? billingId = invoice?.BillingId;
        if (invoice == null && notice.SubscriptionId.Length > 0)
        {
            var subscriptionId = notice.SubscriptionId;
            var billing = await db.Billings.AsNoTracking().FirstOrDefaultAsync(b => b.PayPalSubscriptionId == subscriptionId);
            if (billing != null)
            {
                agentId = billing.AgentUserId;
                billingId = billing.Id;
            }
        }

        var row = new PayPalSaleReversal
        {
            Kind = notice.Kind,
            PayPalReference = notice.Reference,
            PayPalSaleId = notice.SaleId,
            AgentUserId = agentId,
            BillingId = billingId,
            InvoiceId = invoice?.Id,
            Amount = notice.Amount,
            Currency = notice.Currency,
            OccurredAt = nowUtc
        };
        rows.Add(row);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Two deliveries of the same notice at the same moment: the unique index lets one in.
            db.Entry(row).State = EntityState.Detached;
            if (await rows.AsNoTracking().AnyAsync(r => r.Kind == notice.Kind && r.PayPalReference == notice.Reference)) return false;
            throw;
        }

        logger.LogWarning(
            "PayPal reported a {Kind} {Reference} of {Amount} {Currency} on payment {Sale} (invoice {InvoiceId}, agent {AgentId}); " +
            "it is listed under Needs attention in SuperAdmin. Nothing was changed for the adviser.",
            notice.Kind, notice.Reference, notice.Amount, notice.Currency, notice.SaleId, invoice?.Id, agentId);
        return true;
    }

    // ---- reading them back ------------------------------------------------------------------------------------------

    // The latest rows, newest first, for SuperAdmin -> Refunds.
    public static async Task<List<Entry>> ListAsync(IPRODbContext db, int take = 100) =>
        await EntriesAsync(db, await db.Set<PayPalSaleReversal>().AsNoTracking()
            .OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.Id).Take(take).ToListAsync());

    // The dashboard's "Needs attention": not marked reviewed, and not already covered by a credit note.
    public static async Task<List<Entry>> NeedingAttentionAsync(IPRODbContext db) =>
        (await EntriesAsync(db, await db.Set<PayPalSaleReversal>().AsNoTracking()
            .Where(r => r.ReviewedAt == null)
            .OrderByDescending(r => r.OccurredAt).ThenByDescending(r => r.Id).ToListAsync()))
        .Where(e => e.NeedsAttention)
        .ToList();

    // Money PayPal gave back since fromUtc (refunds and chargebacks; a dispute is not money yet), every refund once,
    // covered by a credit note or not. The dashboard's tile read this until 683 (A01-25); it now nets as Revenue does
    // (RevenueFigures.NetSinceAsync), which takes a covered refund off through its credit note.
    public static async Task<decimal> ReturnedSinceAsync(IPRODbContext db, DateTime fromUtc) =>
        await db.Set<PayPalSaleReversal>().AsNoTracking()
            .Where(r => r.OccurredAt >= fromUtc && (r.Kind == PayPalSaleReversal.RefundKind || r.Kind == PayPalSaleReversal.ReversalKind)
                        && r.FundsReturnedAt == null)   // Review fix (batch 23): a chargeback iPro won back is money iPro has
            .SumAsync(r => (decimal?)r.Amount) ?? 0m;

    // The invoices shown that PayPal refunded or reversed money on: invoice id -> what to print beside "Paid".
    public static async Task<Dictionary<int, string>> InvoiceMarksAsync(IPRODbContext db, List<int> invoiceIds)
    {
        if (invoiceIds.Count == 0) return new Dictionary<int, string>();
        var rows = await db.Set<PayPalSaleReversal>().AsNoTracking()
            .Where(r => r.InvoiceId != null && invoiceIds.Contains(r.InvoiceId.Value))
            .ToListAsync();
        return rows
            .GroupBy(r => r.InvoiceId!.Value)
            .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(r => r.Kind switch
            {
                PayPalSaleReversal.RefundKind => $"Refunded at PayPal {CreditNotes.Money(r.Amount)}",
                PayPalSaleReversal.ReversalKind when r.FundsReturnedAt != null => $"Chargeback {CreditNotes.Money(r.Amount)}, won back",
                PayPalSaleReversal.ReversalKind => $"Chargeback {CreditNotes.Money(r.Amount)}",
                _ => "Dispute opened"
            }).Distinct()));
    }

    // Revenue's rows for the refunds and chargebacks of [from, endExclusive) that no credit note covers: negative, like a
    // credit note, at the tax rate of the invoice they were made against (PayPal's amount includes the tax).
    public static async Task<List<CreditNoteEntry>> LedgerEntriesAsync(IPRODbContext db, DateTime from, DateTime endExclusive)
    {
        var rows = await db.Set<PayPalSaleReversal>().AsNoTracking()
            .Where(r => r.OccurredAt >= from && r.OccurredAt < endExclusive &&
                        (r.Kind == PayPalSaleReversal.RefundKind || r.Kind == PayPalSaleReversal.ReversalKind) &&
                        r.FundsReturnedAt == null)   // Review fix (batch 23): won back, so not taken out of revenue
            .ToListAsync();
        if (rows.Count == 0) return new List<CreditNoteEntry>();
        var covered = await CoveredAsync(db, rows);
        rows = rows.Where(r => !covered.Contains(r.Id)).ToList();
        if (rows.Count == 0) return new List<CreditNoteEntry>();

        var invoiceIds = rows.Where(r => r.InvoiceId != null).Select(r => r.InvoiceId!.Value).Distinct().ToList();
        var invoices = invoiceIds.Count == 0
            ? new Dictionary<int, Invoice>()
            : await db.Invoices.AsNoTracking().Where(i => invoiceIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id);
        var agentIds = rows.Where(r => r.AgentUserId != null).Select(r => r.AgentUserId!.Value).Distinct().ToList();
        var agents = agentIds.Count == 0
            ? new Dictionary<int, AgentUser>()
            : await db.AgentUsers.AsNoTracking().Where(a => agentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id);
        var billingIds = rows.Where(r => r.BillingId != null).Select(r => r.BillingId!.Value).Distinct().ToList();
        var packageOfBilling = billingIds.Count == 0
            ? new Dictionary<int, string>()
            : (await db.Billings.AsNoTracking().Where(b => billingIds.Contains(b.Id))
                    .Join(db.BillingRules.AsNoTracking(), b => b.BillingRuleId, p => p.Id, (b, p) => new { b.Id, p.PackageName })
                    .ToListAsync())
                .ToDictionary(x => x.Id, x => x.PackageName);

        var entries = new List<CreditNoteEntry>();
        foreach (var r in rows)
        {
            Invoice? invoice = r.InvoiceId != null && invoices.TryGetValue(r.InvoiceId.Value, out var found) ? found : null;
            var agentId = r.AgentUserId ?? invoice?.AgentUserId ?? 0;
            agents.TryGetValue(agentId, out var agent);
            var rate = invoice?.TaxRate ?? 0m;
            var net = rate > 0m ? Math.Round(r.Amount / (1m + rate), 2, MidpointRounding.AwayFromZero) : r.Amount;
            var (billToName, billToCompany, billToEmail, billToAddress) = CreditNotes.BillToOf(invoice, agent, agentId);
            var isRefund = r.Kind == PayPalSaleReversal.RefundKind;
            var against = r.PayPalSaleId.Length > 0 ? $" against PayPal payment {r.PayPalSaleId}" : string.Empty;
            entries.Add(new CreditNoteEntry(
                isRefund ? CreditNotes.PayPalRefundKind : CreditNotes.PayPalReversalKind, r.Id, r.PayPalReference, r.OccurredAt, agentId,
                r.BillingId ?? invoice?.BillingId,
                r.BillingId != null && packageOfBilling.TryGetValue(r.BillingId.Value, out var package) ? package : string.Empty,
                (isRefund ? "Refunded at PayPal" : "Chargeback: PayPal reversed the payment") + against,
                net, r.Amount - net, r.Amount, rate, invoice?.TaxRegion ?? string.Empty,
                string.IsNullOrWhiteSpace(r.Currency) ? "CAD" : r.Currency,
                invoice?.InvoiceNumber ?? string.Empty, r.PayPalSaleId, r.PayPalReference,
                billToName, billToCompany, billToEmail, billToAddress, agent?.TimeZone ?? string.Empty, agent == null,
                r.InvoiceId));
        }
        return entries;
    }

    // Marked reviewed by SuperAdmin: it leaves "Needs attention"; what it does to revenue does not change. Null when it
    // was already reviewed (another tab) or is not there.
    public static async Task<PayPalSaleReversal?> MarkReviewedAsync(IPRODbContext db, int id, string reviewedBy, DateTime nowUtc)
    {
        var who = Clip((reviewedBy ?? string.Empty).Trim(), PayPalSaleReversal.ReviewedByLength);
        var marked = await db.Set<PayPalSaleReversal>()
            .Where(r => r.Id == id && r.ReviewedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ReviewedAt, (DateTime?)nowUtc).SetProperty(r => r.ReviewedBy, who));
        return marked == 0 ? null : await db.Set<PayPalSaleReversal>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id);
    }

    // Review fix (batch 23): a chargeback the owner contested and won: PayPal put the money back, so the row no longer comes
    // off revenue (Revenue, its tax lines, the dashboard) and leaves "Needs attention". Only a chargeback; a refund is not
    // won back, and a dispute never came off revenue. Null when it is not an open chargeback (already marked, another
    // kind, or not there).
    public static async Task<PayPalSaleReversal?> MarkFundsReturnedAsync(IPRODbContext db, int id, string markedBy, DateTime nowUtc)
    {
        var who = Clip((markedBy ?? string.Empty).Trim(), PayPalSaleReversal.ReviewedByLength);
        var marked = await db.Set<PayPalSaleReversal>()
            .Where(r => r.Id == id && r.Kind == PayPalSaleReversal.ReversalKind && r.FundsReturnedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.FundsReturnedAt, (DateTime?)nowUtc)
                .SetProperty(r => r.ReviewedAt, r => r.ReviewedAt ?? (DateTime?)nowUtc)
                .SetProperty(r => r.ReviewedBy, r => r.ReviewedBy == "" ? who : r.ReviewedBy));
        return marked == 0 ? null : await db.Set<PayPalSaleReversal>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == id);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static async Task<List<Entry>> EntriesAsync(IPRODbContext db, List<PayPalSaleReversal> rows)
    {
        if (rows.Count == 0) return new List<Entry>();
        var covered = await CoveredAsync(db, rows);
        var invoiceIds = rows.Where(r => r.InvoiceId != null).Select(r => r.InvoiceId!.Value).Distinct().ToList();
        var numbers = invoiceIds.Count == 0
            ? new Dictionary<int, string>()
            : await db.Invoices.AsNoTracking().Where(i => invoiceIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, i => i.InvoiceNumber);
        var agentIds = rows.Where(r => r.AgentUserId != null).Select(r => r.AgentUserId!.Value).Distinct().ToList();
        var agents = agentIds.Count == 0
            ? new Dictionary<int, AgentUser>()
            : await db.AgentUsers.AsNoTracking().Where(a => agentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id);
        return rows.Select(r =>
        {
            string adviser;
            if (r.AgentUserId == null) adviser = "No iPro account found for this payment";
            else if (agents.TryGetValue(r.AgentUserId.Value, out var a))
            {
                var name = $"{a.FirstName} {a.LastName}".Trim();
                adviser = name.Length == 0 ? a.UserName : $"{name} ({a.UserName})";
            }
            else adviser = $"Adviser #{r.AgentUserId} (account deleted)";
            var number = r.InvoiceId != null && numbers.TryGetValue(r.InvoiceId.Value, out var n) ? n : string.Empty;
            return new Entry(r, number, adviser, covered.Contains(r.Id));
        }).ToList();
    }

    // TODO 736 (12) (review of batch 23, C L6): what PayPal gave back on the payments of these invoices, by invoice, tax
    // included: refunds, and chargebacks not won back. A Refer a Friend reward is paid as a refund of the adviser's own
    // payment; it is a reward, not money back for the service, so a refund a reward's credit note covers is left out.
    public static async Task<Dictionary<int, decimal>> ReturnedOnInvoicesAsync(IPRODbContext db, List<int> invoiceIds)
    {
        if (invoiceIds.Count == 0) return new Dictionary<int, decimal>();
        var rows = await db.Set<PayPalSaleReversal>().AsNoTracking()
            .Where(r => r.InvoiceId != null && invoiceIds.Contains(r.InvoiceId.Value) &&
                        (r.Kind == PayPalSaleReversal.RefundKind || r.Kind == PayPalSaleReversal.ReversalKind) &&
                        r.FundsReturnedAt == null)
            .ToListAsync();
        if (rows.Count == 0) return new Dictionary<int, decimal>();
        var rewardRefundIds = (await CoverageAsync(db, rows)).ByReward;
        return rows
            .Where(r => !rewardRefundIds.Contains(r.Id))
            .GroupBy(r => r.InvoiceId!.Value)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Amount));
    }

    // The refunds a credit note already nets: the owner typed PayPal's refund id when he marked a refund or a referral
    // reward refunded (the reward's may list several), or a refund row names the same payment for the same amount.
    private static async Task<HashSet<int>> CoveredAsync(IPRODbContext db, List<PayPalSaleReversal> rows) =>
        (await CoverageAsync(db, rows)).Covered;

    // TODO 736 (11) (review of batch 23, C L2): one credit note stands for ONE refund. The "same payment, same amount"
    // rule covered EVERY refund of that amount on that payment, so a second, real refund (the payment refunded twice
    // at PayPal by mistake) was shown as "Covered by a credit note": only the credit note was netted, and the second
    // refund never reached Needs attention. Now a credit note whose own PayPal refund id is among the reported refunds
    // stands for that one, and otherwise for the EARLIEST refund of its payment and amount; a later one is not covered.
    // ByReward: the covered refunds that a Refer a Friend reward's credit note stands for.
    private static async Task<(HashSet<int> Covered, HashSet<int> ByReward)> CoverageAsync(IPRODbContext db, List<PayPalSaleReversal> rows)
    {
        var covered = new HashSet<int>();
        var byReward = new HashSet<int>();
        var refunds = rows.Where(r => r.Kind == PayPalSaleReversal.RefundKind).ToList();
        if (refunds.Count == 0) return (covered, byReward);
        var notes = await db.SubscriptionChanges.AsNoTracking()
            .Where(c => c.CreditNoteNumber != "")
            .Select(c => new { c.PayPalRefundId, c.RefundPayPalTransactionId, c.RefundGrossAmount })
            .ToListAsync();
        var rewards = await db.Referrals.AsNoTracking()
            .Where(r => r.CreditNoteNumber != "")
            .Select(r => new { r.RefundTransactionId, r.RefundPlan })
            .ToListAsync();

        // Every refund PayPal reported on the same payments, oldest first: which refund a credit note stands for must
        // not depend on the rows the caller asked about (one period, the newest 100, the ones not yet reviewed).
        var saleIds = refunds.Where(r => r.PayPalSaleId.Length > 0).Select(r => r.PayPalSaleId).Distinct().ToList();
        var onSameSales = saleIds.Count == 0
            ? new List<PayPalSaleReversal>()
            : await db.Set<PayPalSaleReversal>().AsNoTracking()
                .Where(r => r.Kind == PayPalSaleReversal.RefundKind && saleIds.Contains(r.PayPalSaleId))
                .ToListAsync();
        var read = onSameSales.Select(r => r.Id).ToHashSet();
        var pool = onSameSales.Concat(refunds.Where(r => !read.Contains(r.Id)))
            .OrderBy(r => r.OccurredAt).ThenBy(r => r.Id)
            .ToList();

        // 1. By PayPal's own refund id, as typed when the refund or the reward was marked.
        var noteIds = new HashSet<string>(notes.SelectMany(n => Tokens(n.PayPalRefundId)), StringComparer.OrdinalIgnoreCase);
        var rewardIds = new HashSet<string>(rewards.SelectMany(r => Tokens(r.RefundTransactionId)), StringComparer.OrdinalIgnoreCase);
        foreach (var refund in pool)
        {
            if (rewardIds.Contains(refund.PayPalReference)) { covered.Add(refund.Id); byReward.Add(refund.Id); }
            else if (noteIds.Contains(refund.PayPalReference)) covered.Add(refund.Id);
        }

        // 2. By payment and amount, for when the owner typed another id than PayPal's refund id: a cancellation's one
        // refund, and each line of a reward's refund plan ("sale=amount;..."; review fix, batch 23), stand for one
        // refund each. A cancellation's credit note that names a reported refund is that refund's and covers no other.
        var slots = notes
            .Select(n => (Ids: Tokens(n.PayPalRefundId).ToList(), Sale: SettledSale(n.RefundPayPalTransactionId), Amount: n.RefundGrossAmount, Reward: false))
            .Concat(rewards.SelectMany(r =>
            {
                var ids = Tokens(r.RefundTransactionId).ToList();
                return ReferralProgram.ParsePlan(r.RefundPlan).Select(p => (Ids: ids, Sale: p.Sale, Amount: p.Amount, Reward: true));
            }))
            .ToList();

        // Review fix (batch 24, C L2): a cancellation's credit note that names a refund PayPal reported stands for THAT
        // refund, whatever amount or payment PayPal recorded it with. The id-matched refund used to count only when it
        // also had the note's payment and amount; when it did not (the owner refunded 45.00, the note says 45.20), the
        // note went on to cover a second refund of its amount as well: one credit note, two refunds covered. The refunds
        // named may be on other payments than the ones read above, so they are looked up by their own id.
        var reported = new HashSet<string>(pool.Select(r => r.PayPalReference), StringComparer.OrdinalIgnoreCase);
        var namedElsewhere = slots
            .Where(s => !s.Reward && s.Sale.Length > 0)
            .SelectMany(s => s.Ids)
            .Where(id => !reported.Contains(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (namedElsewhere.Count > 0)
        {
            var found = await db.Set<PayPalSaleReversal>().AsNoTracking()
                .Where(r => r.Kind == PayPalSaleReversal.RefundKind && namedElsewhere.Contains(r.PayPalReference))
                .Select(r => r.PayPalReference)
                .ToListAsync();
            reported.UnionWith(found);
        }

        var standsFor = new HashSet<int>();
        foreach (var slot in slots)
        {
            if (slot.Sale.Length == 0) continue;
            bool SamePaymentAndAmount(PayPalSaleReversal r) =>
                string.Equals(r.PayPalSaleId, slot.Sale, StringComparison.Ordinal) && r.Amount == slot.Amount;

            if (slot.Reward)
            {
                // A reward's lines share one list of ids, so a line is spoken for only by a named refund of its own
                // payment and amount.
                var byId = pool.FirstOrDefault(r => !standsFor.Contains(r.Id) && SamePaymentAndAmount(r) &&
                                                    slot.Ids.Contains(r.PayPalReference, StringComparer.OrdinalIgnoreCase));
                if (byId != null)
                {
                    standsFor.Add(byId.Id);
                    continue;
                }
            }
            else if (slot.Ids.Any(id => reported.Contains(id))) continue;
            foreach (var refund in pool.Where(r => !covered.Contains(r.Id) && SamePaymentAndAmount(r)).Take(1))
            {
                covered.Add(refund.Id);
                standsFor.Add(refund.Id);
                if (slot.Reward) byReward.Add(refund.Id);
            }
        }
        return (covered, byReward);
    }

    private static string SettledSale(string? reference) => CreditNotes.SaleIds(reference).LastOrDefault() ?? string.Empty;

    private static IEnumerable<string> Tokens(string? text) =>
        (text ?? string.Empty).Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static (decimal Amount, string Currency) Money(JsonElement parent, string name)
    {
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(name, out var money) || money.ValueKind != JsonValueKind.Object)
            return (0m, "CAD");
        var raw = First(Text(money, "total"), Text(money, "value"));
        decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var amount);
        var currency = First(Text(money, "currency"), Text(money, "currency_code")).ToUpperInvariant();
        // Review fix (batch 23): the column holds 3 letters. A longer value failed the insert, the notice was answered
        // with an error, and PayPal sent it again for days without it ever being recorded.
        return (amount, currency.Length == 3 && currency.All(char.IsAsciiLetterUpper) ? currency : "CAD");
    }

    // The sale or capture a refund links back to ("up" in PayPal's v1 and v2 refund resources).
    private static string LinkedSale(JsonElement resource)
    {
        if (resource.ValueKind != JsonValueKind.Object || !resource.TryGetProperty("links", out var links) || links.ValueKind != JsonValueKind.Array)
            return string.Empty;
        foreach (var link in links.EnumerateArray())
        {
            var href = Text(link, "href");
            // Review fix (batch 23): a link with rel "sale" names the sale too, whatever its address looks like.
            if (string.Equals(Text(link, "rel"), "sale", StringComparison.OrdinalIgnoreCase))
            {
                var last = href.Split('?', '#')[0].TrimEnd('/');
                var id = last[(last.LastIndexOf('/') + 1)..];
                if (id.Length > 0) return id;
            }
            foreach (var marker in new[] { "/sale/", "/captures/" })
            {
                var at = href.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;
                var id = href[(at + marker.Length)..].Split('/', '?', '#')[0];
                if (id.Length > 0) return id;
            }
        }
        return string.Empty;
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? (value.GetString() ?? string.Empty).Trim()
            : string.Empty;

    private static string First(params string[] values) => values.FirstOrDefault(v => v.Length > 0) ?? string.Empty;

    private static string Clip(string value, int length) => value.Length <= length ? value : value[..length];
}
