namespace IPRO.Entities;

// Decision 44 (2026-12-06), 683 (audit 2026-11-26, B01-25; TODO 724): money PayPal reports it gave back on an adviser's
// payment to iPro -- a refund (PAYMENT.SALE.REFUNDED, PAYMENT.CAPTURE.REFUNDED), a chargeback (PAYMENT.SALE.REVERSED,
// PAYMENT.CAPTURE.REVERSED) -- and a dispute opened on one (CUSTOMER.DISPUTE.CREATED, no money moved yet). One row per
// PayPal id (Kind + PayPalReference is unique), so PayPal's resends of the same notice change nothing. The invoice the
// payment paid is found by its sale id; the row nets it in SuperAdmin's revenue (unless a credit note already did) and
// lists the account under "Needs attention" on the SuperAdmin dashboard until it is marked reviewed on Refunds. Nothing
// is done to the adviser's account, subscription or mailbox.
public class PayPalSaleReversal
{
    public const string RefundKind = "refund";
    public const string ReversalKind = "reversal";
    public const string DisputeKind = "dispute";
    public const int ReferenceLength = 100;
    public const int ReviewedByLength = 100;

    public int Id { get; set; }
    public string Kind { get; set; } = string.Empty;
    // PayPal's own id for the refund, the reversal or the dispute.
    public string PayPalReference { get; set; } = string.Empty;
    // The sale (or capture) it was made against: what the invoice's PayPalTransactionId records.
    public string PayPalSaleId { get; set; } = string.Empty;
    public int? AgentUserId { get; set; }
    public int? BillingId { get; set; }
    public int? InvoiceId { get; set; }
    // What went back to the payer, positive, tax included (PayPal's gross); for a dispute, the amount disputed.
    public decimal Amount { get; set; }
    public string Currency { get; set; } = "CAD";
    public DateTime OccurredAt { get; set; } = DateTime.UtcNow;
    public DateTime? ReviewedAt { get; set; }
    public string ReviewedBy { get; set; } = string.Empty;
    // Review fix (batch 23): set by SuperAdmin on a chargeback the owner contested and won (PayPal returned the money);
    // the row then no longer comes off revenue.
    public DateTime? FundsReturnedAt { get; set; }
}
