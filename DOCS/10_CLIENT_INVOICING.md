# Client Invoicing: Estimates, Invoices, and Recurring Billing

Client Invoicing lets an agent bill their own clients directly from IPRO — separate from the agent's own IPRO subscription billing. It is a Platinum/Broker package feature by default; Super Admin can change which packages include it under **Packages**.

## Create an Estimate or Invoice

1. Select **Client Invoices** in the Agent Portal.
2. Click **New Estimate** or **New Invoice**.
3. Choose the client, issue date, and (for invoices) due date.
4. Add one or more line items with a description, quantity, and unit price, and tick **Tax** on each line that is taxed. The quantity must be more than 0; for a credit, put a minus sign on the unit price.
5. Add optional notes — these are shown to the client.
6. Click **Save Draft**.

As you fill in the lines, the subtotal, the tax and the total show under them, so you see what the client will be charged before you save.

### Items You Have Used Before

You do not have to type the same item twice. Click in a line's **Description** and a short list appears of the items you have invoiced before, the ones you use most first, each with its price. Start typing and the list narrows to what matches.

Pick one (click it, or use the arrow keys and Enter) and the line fills in: the description, the unit price you last charged for it, and the **Tax** tick as you last used it. The cursor moves to the quantity. Change the price on the line if it is different this time; the new price is the one offered next time.

The list is built from your own invoices, estimates and recurring schedules; there is nothing to set up. Other businesses never see your items. Items from a voided document are left out. An item you stop using sinks down the list as others are used more.

### Tax on each line

Every line has a **Tax** tick, ticked to begin with. Leave it ticked on what is taxed and untick what is not: a bakery unticks its plain bread and leaves its cakes ticked, on the same invoice. Tax is charged on the ticked lines only, and a line added to bring the bill down (a discount as a negative amount) lowers the tax when it is ticked.

The rate comes from the client's province, using the Canadian provincial tax table Super Admin manages under **Tax Rates**. When a client has no province on file, the rate for your own province (from your **Profile**) is used, and the editor says so. US and other non-Canadian clients are not taxed.

The client's **Country** is chosen from a list on the client's page. If a client's record still carries a country iPro does not recognise (typed before the list existed, or changed by the client in their portal) and their province is a Canadian one, the province decides: that province's tax is charged, and the client's page, the editor and the draft say the country needs correcting. Choose **Canada** to keep the tax, or the right country to end it. Invoices already sent are not changed. A draft keeps the tax it was saved with: if a draft for such a client was saved without tax, its page says so, and opening it with **Edit** and saving it works the tax out again before you send it.

When no tax will be charged, the editor says so in red under the totals, with the reason: the client is outside Canada, the province on the client's record is not one we recognise (use the two-letter code, for example ON), or neither the client nor your Profile has a province.

If you do not charge tax at all, untick **Tax** on your lines.

### Your GST/HST Number

If you are registered for GST/HST, type your registration number once on your **Profile** page, under Company Details (**GST/HST number**, for example `123456789 RT0001`). It is then printed on every invoice and estimate you send: under your company's details at the top, and in the Tax summary.

Leave it empty if you are not registered; nothing is printed. While it is empty and an invoice is charging tax, the editor reminds you under the totals that the number will not print, with a link to your Profile (it opens in a new tab, so the invoice you are writing is not lost).

The box takes the number as you write it. If you carry a second number, such as Quebec's QST, type both in the same box.

### Discounts

Under the lines, **Discount** has three choices:

- **None**: no discount (how every invoice starts).
- **Whole invoice** (or **Whole estimate**): one discount for the whole document. A box appears in the totals: type the number and choose **%** or **$**. The invoice shows the subtotal (the lines at their full prices), then the discount, then the tax and the total.
- **Each item**: a **Discount** box appears on every line. Type a number and choose **%** or **$** for any item that has a discount, and leave the others empty. The invoice gets a Discount column showing what came off each item, and the totals show **Discounts** with the sum of them, between the subtotal and the tax.

It is one or the other: changing the choice does not delete what you typed, but only the chosen kind is saved.

Tax is charged on the price after the discount. A discount on the whole invoice is shared between the taxed and the untaxed lines in proportion, so a 10% discount on bread (not taxed) and a cake (taxed) lowers the tax by 10% of the cake's tax. A discount is never more than what it comes off, and a percent is never more than 100.

The totals under the lines show the result as you type. A duplicate keeps the discount, and so does every invoice a recurring schedule makes.

## Send a Document to a Client

1. Open the draft from **Client Invoices**.
2. Click **Send to Client**.
3. The client receives a short email from you: it greets them by name, gives the document's number, amount, date (and due date, for an invoice) and what it is for, and has a button to view the document — no account or login required. An estimate's email tells them they can approve it online.

The email's subject names your business, for example **Invoice INV-1010 from Global Business Solution**, and reminders do the same. When your client replies to the email, the reply comes to your own email address.

Every email your clients receive about their business with you (documents, payment reminders, portal invitations, testimonial requests, appointment replies) closes with your name, business, phone, email and address, taken from your **Profile**. Keep them current there: the email address on your Profile is also where your clients' replies go.

A document number (`EST-####` for estimates, `INV-####` for invoices) is assigned once and does not change, even if the document is later edited while still a draft.

## What the Client Sees

- A read-only, printable page in the agent's branding: their company name, address, phone and email, and their website logo when they have one; the client's bill-to information; each line with quantity, unit price, a tick in the Tax column when the line is taxed, and amount; a Discount column when an item was discounted; the tax summary (the taxable amount and the tax by name), subtotal, the discount when there is one on the whole document, tax and total; for an invoice, the due date, payment received and balance due, and once paid, the date and method. The status reads in words (Awaiting payment, Awaiting your reply, Paid, Approved, Declined, Void).
- For an **estimate**: **Approve** and **Decline** buttons. Approving does not charge anything — it just flags the estimate as approved.
- For an **invoice** awaiting payment: a pay button for each payment method you have saved under **Client Invoices** -> **Payments** (**Pay with PayPal**, **Pay by card**, **Pay with Square**, **Pay Now** for another payment page), and for Interac e-Transfer a line with the amount and the email to send it to (see **Getting Paid by Your Clients** below). With no payment method saved there, the invoice shows no pay button and tells the client to contact you, with your phone and email; your own page of that invoice says so too, with a link to **Payments**, until you save one (except a **Pay Now** link you set on your Profile before the Payments page existed, which shows until you save the Payments page). The client can also arrange payment another way (cheque, e-transfer, cash) directly with the agent.

IPRO does not process the payment itself — the agent always confirms and records payment manually (see **Mark Paid** below).

## Knowing Whether the Client Received It

Every email an invoice generates is tracked (added 2026-09-02):

- **Send** mails the document first and only then marks it **Sent**. If the mail provider refuses the address, the document stays a draft, the Send button stays, and the banner tells you why.
- The invoice page lists each email under the public link: sent, **delivered**, **bounced** (with the reason), **reported as spam** by the recipient, or **could not be sent**. Delivery events come from the mail provider and usually arrive within a minute. An email the recipient's mail server delays stays "delivery report pending" until it arrives or is given up on.
- **Viewed by client** appears the moment the client opens the invoice link, with the time and how many times. Your own preview does not count.
- The invoice list has a **Delivery** column: Viewed, Delivered, Sent, Bounced, Spam complaint, Send failed, or Not sent yet.
- **Resend email** on a sent document sends it again, for a bounce or a changed address. A resend is a copy: it does not reopen a paid invoice, and an estimate your client approved or declined stays approved or declined. A void document cannot be emailed.
- **Email Activity** has an **Invoices** tab listing every invoice email and reminder.

A hard bounce means the address does not exist. It puts your marketing emails to that client on hold, the same as on every other channel, and you get an email saying so. Correct the address on the client's record and they resume (see **When an Email Bounces or Is Reported as Spam** in the Clients guide). A client who reports an email as spam is unsubscribed from all your marketing email, and only they can undo that.

## Converting an Approved Estimate to an Invoice

1. Once a client approves an estimate, open it from **Client Invoices**.
2. Click **Convert to Invoice**.
3. The document becomes an invoice with a new `INV-####` number and a Draft status, ready to send.

The invoice's issue date becomes today and its due date 15 days later. If you want different dates, edit the draft and change them before you send it.

## Marking a Document Paid

1. Open the invoice from **Client Invoices**.
2. Choose how it was paid (Paid Online, Paid by Cheque, Paid by Cash, Paid by EFT, or Paid (Other)) and click **Mark Paid**.
3. The invoice status updates to Paid and the payment date/method is recorded.

**Mark Paid** appears once the invoice has been sent; a draft must be sent first, and a paid or void invoice no longer shows it. From a page left open since before the invoice changed, the button answers with what the invoice is now (already paid, void, still a draft) and changes nothing; **Void** does the same for a paid or already void document.

### Duplicate or Void a Document

- **Duplicate** (on any estimate or invoice) makes a new draft for the same client with the same lines, notes and discount, a new number, today's date and, for an invoice, a due date 15 days later. Use it for repeat work.
- **Void** cancels a document that is not paid yet; it asks you to confirm. A void document stays in your list marked Void, is left out of your totals, and the client's link shows it as Void. Void cannot be undone: duplicate the document if you need it again.

## Your Money at a Glance, and Who Owes What

The **Client Invoices** page opens with four cards: what is outstanding, what is overdue (with a link to
exactly those invoices), what was paid this month against last month, and the average number of days
your clients take to pay. The dashboard shows the same four numbers when your package includes
invoicing. Only invoices count as money: estimates, drafts and void documents are left out, and a
payment counts in the month it was received in your own time zone.

**Who owes what** (a button on the Client Invoices page) lists every unpaid invoice by client and by
how long it is past due: current, 1-30, 31-60, 61-90 and over 90 days. Each overdue invoice has a
**Send reminder** button, which sends the same reminder email the schedule below sends, records it on
the invoice, and will not send a second one within a day. The status filter on the invoices list also
has **Overdue**.

## Invoice Reminders You Control

**Invoice reminders** (a button on the Client Invoices page) is the schedule your clients are reminded
on. Six stages, each a switch: a set number of days before the due date, on the due date, the day
after, then 7, 14 and 30 days overdue. Until you change anything, nothing goes before or on the due
date and every overdue stage is on. Three wordings (before, on the day, overdue) can be yours; leave a
box empty for the stock words, and use `{invoice}`, `{amount}`, `{due}`, `{days}`, `{client}` and
`{company}` where you want them filled in. The page previews each email as a sample invoice would
read it.

Reminders go out once a day at 13:00 UTC: about 9 a.m. Eastern in summer and 8 a.m. Eastern in winter. They go only for invoices that are sent and unpaid. Each
stage is sent once per invoice, no two reminders go within five days of each other (your own Send
reminder button counts), and after 30 days the automatic reminders stop; "Who owes what" keeps the
button for anything older. Every reminder links to the invoice and is recorded on it, so **Knowing
Whether the Client Received It** covers reminders too.

## Getting Paid by Your Clients

1. Select **Client Invoices**, then **Payments**.
2. Enter what each service you use gives you: your **PayPal.me** name, a **Stripe** Payment Link, a **Square** payment link, the email your **Interac e-Transfers** go to, or any other payment page's https:// link. Each card says where to find it. Leave the ones you don't use empty.
3. Save. Every invoice you send from then on shows a **Pay** button per method — **Pay with PayPal** (with the exact total filled in), **Pay by card** (Stripe, with your invoice number passed along), **Pay with Square**, **Pay Now** for another link — and, for e-Transfer, a line telling the client the amount and the email to send it to.

The money goes straight to your own account with that service; IPRO is not in the middle. When a client pays, mark the invoice paid (**Marking a Document Paid**), as before.

Every time these details change, you get an email showing what they were and what they are now. Invoices you have already sent show the new details too, so if you did not make the change, put your details back on this page and change your password straight away. Only you, the account owner, can open this page; a team member cannot. If you set a Payment Link on your Profile before this page existed, it is filled in here the first time you open the page; save once to keep it.

## Recurring Invoices

1. Select **Client Invoices**, then **Recurring Schedules**.
2. Click **New Schedule**, choose a client, frequency (Monthly/Quarterly/Annually), the next run date, and line items. The lines are edited exactly as on an invoice: the same **Tax** tick on each, the same **Discount** choice, and the totals show what each invoice will come to. Every invoice the schedule makes keeps them. A schedule on the 29th, 30th or 31st runs on the last day of a shorter month and goes back to its own day at the next run.
3. Each time the schedule runs, a new **Draft** invoice is created automatically — it is never sent to the client automatically. Review it and click **Send to Client** yourself.
4. Use **Pause**/**Resume** to temporarily stop or restart a schedule, or **Delete** to remove it. Nothing is billed for the time a schedule was paused: when you resume it, the next invoice is made on the schedule's next date from today, and the page tells you that date.
5. While your account is switched off, or your plan does not include Client Invoicing (for example after a subscription has ended), schedules make no invoices. When the account is back, each schedule starts again from its next date; periods missed in between are not made, so make any you need by hand. A card payment that failed while your subscription is still active does not stop them.

The next run date can be up to a year in the past (the schedule catches up) and up to five years ahead, and an invoice can give between 0 and 365 days to pay. A schedule found outside these limits is paused, not run. To restart it, edit it to bring it within the limits, then press **Resume**; until then **Resume** says what to change.

## For Your Accountant

**For your accountant** (a button on the Client Invoices page) is a statement for one month or one
quarter: what you invoiced (by invoice date), the tax you collected by rate, what came in (by the day
you recorded each payment), and what was still owed on the period's last day, all in your own time
zone. Drafts, void documents and estimates are not included. Print it or save it as a PDF, download
the rows as a CSV, or download the period's invoices in Xero's sales-invoice import layout (one row
per line item; check the tax type and the account code on your first import, Xero's wizard lets you
map them). Your accountant decides which basis your return uses.

## Exporting

Click **Export CSV** on the Client Invoices list to download every document matching the current filters (document number, type, status, client, dates, and totals).

### Exporting to QuickBooks

Click **Export for QuickBooks** on the Client Invoices list to download a CSV formatted for QuickBooks Online's own **Import Invoices** wizard (in QuickBooks: **Settings → Import Data → Invoices**). A few things to know:

- Only **invoices** are included — estimates aren't a QuickBooks concept, so they're left out.
- The file has one row per line item, with the invoice number, customer, dates, and terms repeated on each row — this is the exact shape QuickBooks' import wizard expects.
- Your line descriptions go into the file exactly as you typed them (a description starting with - or = is not changed), in both this file and the Xero file. Client names and email addresses that start with one of = + - @ get an apostrophe in front, so a spreadsheet does not run them as a formula.
- Paid/unpaid status is included in the file for your own reference, but importing it does **not** mark anything as paid inside QuickBooks. After importing, reconcile payments there the same way you normally would.
- Tax is in two columns, **ItemTaxCode** and **ItemTaxAmount**, on every row: the tax on that row, or `Exempt` and 0.00 for an item that carries none. The rows of an invoice add up to its subtotal and its tax. In the import wizard, map these two columns to QuickBooks' item tax code and item tax amount, and match the code shown (for example `ON 13%`) to your own tax code there. A discount on the whole invoice is one row for the taxed items' share and one for the rest.
