using IPRO.Web.Models;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace IPRO.Web.Infrastructure;

// 683 (audit 2026-11-26, W10-23): the lines of an invoice, an estimate or a recurring schedule. A quantity of 0 or
// below was saved as 1 without a word, so "-1 x $50" meant as a credit billed the client $50 more. The save now
// refuses it with a message on the line; a credit is written with a minus sign on the unit price.
public static class InvoiceLineRules
{
    public static string QuantityMessage(int lineNumber) =>
        $"Line {lineNumber}: the quantity must be more than 0. For a credit, put a minus sign on the unit price.";

    // Only lines that are saved (those with a description) are checked.
    public static void CheckQuantities(ModelStateDictionary modelState, IReadOnlyList<ClientInvoiceLineItemInputModel>? lines)
    {
        if (lines == null) return;
        for (var i = 0; i < lines.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i].Description)) continue;
            if (lines[i].Quantity <= 0)
                modelState.AddModelError($"LineItems[{i}].Quantity", QuantityMessage(i + 1));
        }
    }
}
