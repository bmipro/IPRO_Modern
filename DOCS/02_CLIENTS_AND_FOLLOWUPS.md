# Clients, Account Types, Notes, and Follow-ups

## View and Search Clients

1. Select **Clients** in the Agent Portal menu.
2. Search by name, company, email, phone, city, or account type.
3. Optionally filter by account type or newsletter subscription, then click **Filter**.
4. Click the eye icon to open the complete client record.
5. Click the edit icon to change the client.

The list shows 50 clients a page, the newest first. With more than 50, page links (**Previous**, the page numbers, **Next**) and a count of the clients shown appear under the list; moving between pages keeps your search and filters.

### On the Client's Page

Besides the details, notes and follow-ups, a client's page has:

- **Client Portal**: **Invite to Portal** emails the client an invitation to their own sign-in (see the Client Portal guide, "Invite a Client to the Portal").
- **Portal Documents**: the files you and the client have shared through the portal, with **Upload** to add one (see the Client Portal guide, "Documents").
- **Testimonial**: **Request Testimonial** emails the client a request to write one (see the Testimonials guide, "Request a Testimonial from a Specific Client").
- **Ask for a Google Review**, at the foot of the Testimonial card, once your Google review link is saved on **My Profile** and its switch is on (see the Testimonials guide, "Ask a Client for a Google Review").

The Client Portal and Testimonial cards show the upgrade message instead when your package does not include them.

## Add a Client

1. Open **Clients**.
2. Click **Add Client**.
3. Enter the client's name and email. These are required.
4. Add any available address, company, phone, personal, or business information.
5. Assign one or more account types if appropriate.
6. Choose whether the client is subscribed to newsletters.
7. Save the client.

The email address is normalized to lowercase and must be unique for that agent. Package contact limits are enforced before creating the client.

**Country** is chosen from a list: Canada, the United States, then the other countries. It matters for the tax on your invoices to this client (see Client Invoicing, **Tax on each line**). A client saved earlier with a country that is not on the list keeps it, shown first in the list as it was typed, until you choose another.

## Edit or Delete a Client

1. Open **Clients**.
2. Click the edit icon beside the client.
3. Make changes and save.

To delete a client, click the trash icon and confirm. The client moves to **Recently Deleted** for 30 days (see below); nothing is destroyed straight away.

## When an Email Bounces or Is Reported as Spam

Three different things stop your marketing emails to a client, and the client's record says which:

- **Unsubscribed**: the client asked to stop, from a link in an email or from their portal. Only they can turn it back on.
- **Reported spam**: the client marked one of your emails as spam. That counts as asking to stop, and only they can undo it.
- **Email bounced**: an email to their address came back because the address does not exist or cannot receive mail. Nobody asked for anything; the address is wrong. Open the client, click **Edit**, correct the email address and save. Email to them is switched back on, and the **Newsletter subscribed** switch works again.

When one of these happens you get an email saying which it was: at most one email an hour, listing everyone since the last one, each with the reason and what you can do (so a notice can arrive up to an hour after the event, and 120 addresses that bounce together arrive as one email, not 120). A very long list is cut at 200 names; the rest are under **Clients** with the newsletter filter set to **Not subscribed**, where each client's page says whether their email has stopped and why. You can always contact the client directly; only the newsletters, campaigns, e-cards, e-letters, polls and Did You Know emails sent from your portal are affected.

## Recently Deleted

Deleting a client no longer destroys anything immediately. The client and everything that belonged to them (notes, follow-ups, life events, account-type links, portal documents, invoices and estimates with their lines, queued e-cards and e-letters, testimonial submissions) move to **Recently Deleted**, reachable from the button at the top of **Clients**. They stay there for 30 days.

- **Restore** on that page brings the client back with all of it, and re-links the history that was kept as part of your own records (newsletter and poll sends, website leads).
- If the page answers that the client **was not restored: the database was busy**, nothing was changed and the client is still in Recently Deleted: press **Restore** again.
- After 30 days a nightly clean-up removes the entry and, only then, the files.
- A restored client gets a new internal number. Anything that shows the client, such as an invoice, points at the restored record.
- The page shows how many days each entry has left; entries with three days or fewer are marked in red.

## Import Clients from CSV

**Accented names come through whichever way the file was saved.** Excel's plain **CSV (Comma delimited)** and its **CSV UTF-8** both work: iPro reads the file in the encoding it was saved in, so "Renée Côté" arrives as written (since 2026-11-29; before that, a plain Excel CSV lost its accented letters).

1. Open **Clients**.
2. Click **Import CSV**.
3. Select a `.csv` file containing First Name, Last Name, and Email columns.
4. Click **Import Now**.
5. Review the result message for imported, skipped, or duplicate contacts.

The import respects package access and the remaining contact allowance.

When rows are skipped, the result message says why: no email address, no first name or no last name, already among your clients (or in the file twice), an email address that is not valid, or over your package's contact limit. A file whose first row has no **Email** column is not imported at all, and the message says so: add a heading row, or rename the column that holds the email addresses to `Email`.

A **Country** column may be spelled as it is in your file. The spellings that clearly mean Canada (`CA`, `CAN`, `CDN`, `canada`, `Ontario, Canada`) are stored as **Canada**; a row with no country is taken to be in Canada; anything else is kept as it is in the file. When a row has no province and its country names one (`Ontario, Canada`), the province is kept too (**ON**), so the client is taxed by their own province and not by yours.

Column headings are matched whatever their capitals, spaces, dashes or underscores: `First Name`, `FirstName`, `first_name` and `FIRST-NAME` are the same column. A file made with **Export CSV** imports again with every column (since 2026-11-30; before that ten of its columns, such as the date of birth, the company and the cell number, came back empty).

A date of birth is best written year first (`1970-04-03`), as **Export CSV** writes it. A date such as `23/04/1970` or `04/23/1970` is read either way, because only one order makes sense. A date such as `03/04/1970` could be 3 April or 4 March, so it is left blank and the result message names its row; add it on the client's page or write it year first and import again. A date of birth that is no date at all (`31/02/1970`, or a word) is left blank as well, and the result message names its row too. A row with a quote mark in the wrong place in one of its cells is not imported, and the result message names its row so you can correct it.

## Export Clients

1. Open **Clients**.
2. Click **Export**.
3. Open the downloaded CSV in Excel or another spreadsheet tool.

The export always holds all your clients: a search or filter on the list does not narrow it. To work with only some of them, filter the spreadsheet after opening it.

## Manage Account Types

Account types group clients for search, newsletters, and campaigns. Examples include `2026 Seminar`, `Life Insurance Prospect`, or `Mortgage Renewal`.

1. Open **Clients**.
2. Click **Account Types**.
3. Enter a name and optional description.
4. Save the account type.
5. Assign it while creating or editing clients.

Existing account types can be renamed. Delete one only when it is no longer needed.

## Add a Client Note

1. Open the client record.
2. Find **Add note**.
3. Enter the note or comment.
4. Click the plus button.
5. Confirm it appears in the client's activity timeline.

Website inquiries are also added to this timeline automatically when the lead is connected to a CRM client.

## Add a Follow-up

Add one from either place:

- **The client record**: open the client, use the follow-up area, enter a title, due date, and optional notes, and save.
- **Follow-ups** (the queue): use the same quick-add row at the top of the page — search for the client by name or email, enter a title and due date, and save. Useful when you want to add a follow-up without navigating to that client's record first.

Both write to the same underlying record, so it immediately shows up everywhere follow-ups are shown (queue, Calendar, Dashboard, client record).

## Review Follow-ups

Use either:

- **Follow-ups** for a queue filtered by open, overdue, today, upcoming, completed, or all.
- **Calendar** for a monthly calendar view.
- The client record for follow-ups belonging to one client.

Follow-up history uses pagination when the list becomes long.

## The Morning Follow-up Email

IPRO emails you your follow-ups so nothing depends on remembering to look:

- **When it comes:** around 7 a.m. in your own time zone (never after noon), one email a day at most.
- **On which days:** any morning when a follow-up is due that day or became overdue within the last week, and every Monday while anything is still overdue, however old. A follow-up nobody completes is in your inbox daily for a week and then once a week, so it is not forgotten and does not become a daily email for ever.
- **What it lists:** what is due today first, then what is overdue (the most recently overdue first), with a button that opens your follow-up list. Your notes are never included.
- **Nothing to do, no email:** a morning with nothing due and nothing newly overdue sends nothing, unless it is a Monday with something still open.
- **To stop it or start it again:** **My Profile** → untick or tick **Email me my follow-ups each morning**. Completing a follow-up (the check icon) takes it off the list.

## Complete or Delete a Follow-up

1. Open the follow-up queue, calendar, dashboard, or client record.
2. Click the check icon to mark it complete.
3. Use the delete action only if the follow-up should not remain in history. If the follow-up was synced to Google Calendar, deleting it also removes the matching Google event immediately.

## Connect Google Calendar (optional, two-way sync)

By default the Calendar runs entirely on IPRO. Agents whose package includes it can also connect their own Google Calendar from **My Profile → Calendar Source**:

1. Click **Connect Google Calendar** and sign in to the Google account to link.
2. Once connected, every follow-up you add in IPRO is pushed to that Google Calendar automatically, and events you create, edit, or delete directly in Google appear on the IPRO Calendar too (synced roughly every 15 minutes, not instantly; **Sync now** on the Calendar page brings changes across right away).
3. Events from Google that aren't tied to any IPRO client show on the Calendar for context (marked with a Google icon) but aren't linked to a client record and can't be marked complete — they're just there so your day looks complete in one place.
4. If a Google event linked to an IPRO follow-up is deleted directly in Google, IPRO unlinks it rather than deleting the follow-up itself — a follow-up is part of a client's history, so it's never silently removed just because the calendar entry vanished.
5. Click **Disconnect** at any time to stop syncing; anything already synced stays as-is.

This is gated by a package feature ("Google Calendar two-way sync") that Super Admin can enable on any package, same as other premium features.

## Client Life-Event Reminders (birthdays, policy renewals, anniversaries)

Agents whose package includes this feature see a **Life Events** card on each client record:

1. If the client has a **Date of Birth** on file, their birthday is covered automatically — no setup needed. A reminder follow-up ("🎂 Birthday: ...") is created 7 days before it every year.
2. For anything else that repeats yearly — a policy renewal, an anniversary, or a custom date — add it from the **Life Events** card: choose a type, a label (e.g. "Auto Policy Renewal"), the date, and how many days ahead to be reminded (default 7).
3. A client can have multiple life events (e.g. separate auto, home, and life policy renewal dates).
   Under **Comes**, choose **Every year** for a date that comes back each year, or **Once** for one that does not (the end of a mortgage term). A date that comes once is reminded once and then left alone. A campaign can also start by itself from these dates: see *A campaign that starts by itself from a client's date* in the Newsletters and Campaigns guide.
4. Once the reminder window is reached, a normal follow-up is created automatically — it shows up on the Follow-up queue, the Calendar, the Dashboard, and syncs to Google Calendar exactly like any other follow-up, since it's the same underlying record.
5. Each reminder is created once per year per event; deleting the generated follow-up doesn't stop future years' reminders, but deleting the life event itself does.

This is gated by a package feature ("Client life-event reminders") that Super Admin can enable on any package, same as other premium features.

