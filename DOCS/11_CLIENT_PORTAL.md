# Client Portal

The Client Portal is a secure, separate login for an agent's own clients — distinct from the agent's own IPRO login. It is a Platinum/Broker package feature by default; Super Admin can change which packages include it under **Packages**.

## Invite a Client to the Portal

1. Open the client's profile from **Clients**.
2. Under **Client Portal**, click **Invite to Portal**.
3. The client receives an email from you with a link to set their own password and activate their account. The link works for 7 days.
4. The status updates to "Invited, pending activation" until they complete setup, then to "Active since &lt;date&gt;".

If a client loses their invite email, click **Resend Invite** — this generates a fresh activation link and clears any half-finished setup. The earlier link stops working.

While the invite is pending, the card also says whether the invite email actually went out ("Invite emailed Sep 2, 3:10 pm") or why it could not ("The invite could not be emailed: ..."). The activation link itself is shown **once**, on the client's profile straight after you click **Invite to Portal** or **Resend Invite**, so you can copy it and pass it to the client directly. For safety iPro does not keep the link where it could be read back later: if you need it again, click **Resend Invite** for a new one.

## Where the portal lives (the address to give a client)

The client portal is on **your own domain** when you have connected one and it is live; otherwise it is on the platform host. The sign-in address is shown on the client's profile under **Client Portal**, both while the invite is pending and once the client is active:

```
https://<your-domain>/ClientPortalAccount/Login                      (a connected custom domain)
https://app.iproadvisers.com/ClientPortalAccount/Login?adviser=<n>   (no custom domain attached; <n> is your adviser number)
```

The invite email's activation link and the appointment emails are built on the same address. Your free `<name>.247advisers.com` site also serves the portal, but links we send clients do not use it.

### A client's sign-in is yours alone

Since 2026-10-17 a client's portal sign-in reaches your clients only: the sign-in page checks a password against one adviser's clients, never every adviser's. Which adviser:

- on your own domain (once it is live) or your free site: you (the address decides);
- on iPro's shared address: the adviser the address names (`?adviser=<n>`). The address on the client's profile and in our emails carries it;
- on the shared address with no adviser in it (a link sent before 2026-10-17, a bookmark, the page a client is sent to when their session has run out): the adviser with the oldest client record for that email that has a portal password. For nearly every client that is you, so those links keep working.

An invitation link opens on your own address or on the shared one, not on another adviser's. If a client says their right password is refused, give them the sign-in address shown on their profile.

## When a Client Forgets Their Password

A client whose portal is already set up can get a new password three ways. None of them ends their access, and their documents, invoices and messages stay as they are.

1. **You reset it.** Open the client's profile. On the **Client Portal** card click **Reset Password**. The client is emailed a link to choose a new password; it works for 24 hours. Their current password keeps working until they choose the new one, so a link nobody opens changes nothing.
2. **The client asks for it.** On the portal's sign-in page the client clicks **Forgot your password?**, enters their email and gets the same link. The page reads the same whether or not the email has an account.
3. **The client changes it while signed in.** Under **My Information** there is **Change your password**: the current password, then the new one twice (at least 8 characters). They are asked to sign in again with the new password.

**Emails that tell the client about their sign-in.** The client gets an email from you, at their own address, when their portal is signed in to from a browser that had not signed in before ("New sign-in to your client portal"), and when their portal password is changed ("Your client portal password was changed"). Each says when, and the kind of browser and device. Their first password, chosen from your invitation, sends none. If it was not them, the email asks them to reply; the reply reaches you, and **Reset Password** on their page sends them a link to choose a new one.

Whichever way, anyone still signed in under the old password is signed out. One portal email goes to a client in two minutes; a second press sooner is refused.

**Reset Password** is for a forgotten password. To end a client's access, use **Revoke Access** (next section).

## Revoke Portal Access

A client can change their own details under **My Information** in the portal. Changing the email they sign in with takes their current password; the old address is told by email, and every session signed in under the old address ends, so they sign in again with the new one. The same happens when you correct a client's email on their profile. The fields have the same lengths as on your own client form (a name 80 characters, a phone number 40, and so on); a longer value is refused with a sentence naming the field.

Click **Revoke Access** on the client's profile at any time. This immediately clears their portal password, so they can no longer log in until re-invited. Any session they have open ends at once, and it stays ended after a new invitation: they sign in again with the password they choose then.

## When a Client's Sign-In Is Locked

After 5 wrong passwords in a row, a client's portal sign-in is locked for 15 minutes, even with the right password. The sign-in page says:

> Sign-in with this email is locked for 15 minutes after 5 wrong passwords in a row. If you have forgotten your password, ask your advisor to send you a new invitation.

The client gets one email from you about it (replies come to you), and no more than one a day.

A browser the client has signed in with before (in the last 90 days, since their last password) can still sign in during the lock: it takes their password, with 5 tries of its own every 15 minutes. So a stranger guessing at their email cannot keep them out of the device they normally use. On a new device they wait 15 minutes, or you send a new invitation.

While a client is locked, their profile's **Client Portal** card says so, until when, and offers **Send a New Invitation**: the password they choose from it unlocks the sign-in at once. Super Admin can also clear the lock. A client who uses the portal with two advisers has a separate sign-in with each, signed in to from that adviser's own address or the sign-in link that names them; a lock on one does not stop the other.

## Portal Messages

1. Select **Portal Messages** in the Agent Portal to see every client conversation, most recent first, with an unread badge.
2. Click a conversation to open the full thread and reply.

Clients see the same thread from their side of the portal — it is one continuous conversation per client, not a ticket system.

When a client sends a message, uploads a document or asks for an appointment, you get a short email ("New in your client portal") with a link to it. You get at most one of these an hour; anything else that arrives meanwhile is waiting in the portal. The email never includes the message itself. A message can be up to 5,000 characters (longer text is better shared as a document), and a client can send up to 30 messages an hour.

## Portal Requests (Appointments)

Clients can request an appointment from their portal, optionally with a preferred date and notes. These appear under **Portal Requests** in the Agent Portal.

1. Filter by Pending / Scheduled / Declined / All.
2. For a pending request, pick the actual date and time (prefilled from the client's preferred date when they gave one, but yours to adjust) and click **Schedule** — this creates a real follow-up on your **Calendar**, and the client is emailed the confirmed date/time.
3. Click **Decline** to turn down a request — the client is emailed a polite decline notice; no calendar entry is created.

Once scheduled, the client sees the confirmed date/time on their own Appointments page, under "Upcoming", until you mark that follow-up done. "Upcoming" shows only the client's own appointments — never your other follow-ups for them, which stay private to you. The confirmation and decline emails both carry the client portal's sign-in address, and if either email cannot be sent you are told on the Portal Requests page (the appointment itself is still scheduled or declined).

A scheduled appointment *is* a follow-up, so there is no separate flow for changing it. Follow-ups can be added, completed and deleted, but not edited:

- **Moving it.** If you have connected Google Calendar (see the Calendar guide), move the appointment's event in Google. The appointment moves here too, and the client is emailed the new time (not for a move into the past or an appointment already marked done). Without Google Calendar, an appointment's time cannot be changed in iPro.
- **Cancelling it.** Delete the follow-up on the client's Details page. It disappears from the client's "Upcoming" list, but the client is **not** emailed, so tell them yourself. (A meeting booked online is different: see Online Booking below.)

## Online Booking

Let clients and website visitors pick a free time and book it themselves. Included with the client portal (Platinum and Broker). It is off until you turn it on.

1. Open **Online Booking** in the left menu and add one to five **kinds of meeting**: a name, a length (15 to 90 minutes) and where it takes place, such as "I will call you" or your office address.
2. Fill in the hours you take meetings for each day. The second pair of times is for after a break. Times follow the **Time Zone** on your Profile.
3. Check the rules: the shortest notice (24 hours to start with), how many days ahead people can book, the minutes free between meetings, the most booked meetings a day, and your days off.
4. Tick **Let people book a time with me** and click **Save**. The page then shows the address of your booking page: share it, or use it for a button on your website. To put it on a page of your website without copying the address, add a **Book a Meeting** block in the page editor (see the Website guide).

**Clients** who are signed in to the portal find it under **Appointments**, and are booked at once. **Website visitors** give their name and email, and confirm from a link we email them. Their time is kept for 30 minutes meanwhile. When they confirm, they are added to your clients if they are not there yet; they are not subscribed to your newsletter.

You are emailed about each meeting booked, moved or cancelled by somebody else, and it goes on your **Calendar**. The person gets a confirmation with a file for their own calendar, and a reminder the day before. They can move or cancel it themselves until 24 hours before.

**Connect Google Calendar first** (see the Calendar guide). iPro then checks your main Google calendar at the moment somebody books, and offers no time you are busy. Events marked **Free** in Google do not block a time. If Google does not answer, nothing is booked and the person is asked to try again. Without Google, iPro only knows about the meetings in iPro. It does not see Outlook, Apple or a second Google calendar.

Every booking screen a visitor sees, the confirmation included, ends with **Back to the website**. It leads to your iPro website, or to your own website when you keep one (see Keep Your Own Website in the Website guide), so nobody is left on a page with nowhere to go.

To change a booked meeting yourself:

- **Move it** under **Booked meetings** on the Online Booking page: press **Move**, pick a free time and press **Move to this time**. With Google Calendar connected you can also move it there. Either way the person is emailed the new time. The 24 hours are for them, not for you: you can move a meeting until it starts.
- **Cancel it** under **Booked meetings** on the Online Booking page, or delete it on the client's Details page or in Google. The person is emailed, with a button to pick another time while your online booking is on. A client with a meeting coming up can't be deleted until it is cancelled. Deleting a meeting that has already taken place emails nobody.
- **If your plan no longer includes online booking**, nobody can book a new meeting and the set-up is closed, but the meetings already booked stay on and their reminders still go out. The Online Booking page then lists just those meetings, each with **Move** and **Cancel**.

## Document Requests

Ask a client for the documents you need and let iPro remind them until everything is in. Included with the client portal (Platinum and Broker).

1. Open the client's page and click **Request documents** under **Document Requests**.
2. Pick a ready-made list for your profession, one of your own saved lists, or type the items yourself, one per line. Change any line before you send. Up to 30 items.
3. Add a due date and a short note if you want, then click **Send request**. The client gets one email with the list and a button. A client who has not used your portal yet is invited in the same email: they choose a password and see the list.

The client signs in to your portal and uploads each item beside its name, from a computer or a phone, or answers **I don't have this**. Their files also appear under **Portal Documents** on the client's page.

On the client's page, under **Document Requests**, click **Open** beside the request to see what is in. A label such as **1 to check** means a document is in and waits for you. For each item click **Accept**, or **Ask again** and say what is wrong ("page 2 is missing"). The client reads your reason, and is emailed about 15 minutes after your last **Ask again**, with everything still missing in one email; click **Send reminder now** to send it right away.

**Reminders.** The first goes 3 days after the request, then one a week, four at most, and one more the day before the due date. Each lists only what is still missing. They stop when nothing is missing. After the fourth, iPro adds a follow-up for you to phone the client. **Pause reminders** stops them, and **Close request** ends the request; the files stay.

**Document Requests** in the menu lists every client you are waiting for.

A campaign can send a request by itself to each client added to it: see **A campaign that sends its own document request** in the Newsletters and Campaigns guide.

If your plan no longer includes the client portal, reminders stop and clients can't upload until it does again. Nothing is deleted.

## Documents

Both the agent and the client can upload documents into a shared folder per client:

- Agents upload from the client's profile page, under **Portal Documents**.
- Clients upload from their own **Documents** page in the portal.

A **.txt** or **.csv** file must be plain text: a file of another kind saved under one of those names is refused. A .csv can hold formulas; if your spreadsheet program asks whether to run or update them when you open a client's file, answer no.

Both sides can download anything uploaded by either party. Files are capped at 20 MB per upload, and a client's uploads count toward your storage just like your own; when it is full, the client is told to send the file another way.

An agent can delete any document for their own clients. A client can only delete documents they themselves uploaded — not ones the agent shared with them, since those may be official records the agent needs kept.

### Important Behavior

- Allowed file types: PDF, Word (.doc/.docx), Excel (.xls/.xlsx), images (JPG/PNG/GIF/WebP), TXT, CSV. Any other file type — including executables, scripts, or HTML — is rejected at upload.
- Each upload's actual content is checked against its extension (a renamed file with mismatched contents is rejected), and downloads always force a file-save dialog rather than opening in the browser.
- Uploaded documents are stored in a private, non-public storage location — the only way to retrieve a file is through the authenticated Download links in the portal, never a bare public URL.
- A file may show a label instead of **Download**:
  - **Being checked for viruses**: a file just uploaded. It opens when the check is done.
  - **Blocked: virus found**: nobody can open it. iPro emails you, and the client if they uploaded it. If it answered a document request, the request asks for it again. Delete the file when you no longer need it.
  - **Not checked for viruses**: the check could not read it, most often because the file has a password. Click **Open anyway** only if you were expecting it.

## My Information

Clients can update their own contact details directly from their portal's **My Information** page: first and last name, email, phone, mobile, and full address (address, city, province/state, postal code and country). Changes save, with **Save Changes**, to the same client record you see in your CRM.

Changing the email there also changes the address the client signs in to the portal with, and it is the address your emails to them go to from then on.

## Invoices

Clients see the estimates and invoices you've sent them under their portal's **Invoices** tab, each linking to the same invoice page used for the standalone signed links. Drafts never appear there; a document shows up once you send it.

On that page the client can act on what you sent:

- **An estimate**: **Approve** or **Decline**. Your Client Invoices list then shows it as Approved or Declined.
- **An invoice**: pay online with the payment options you set under **Client Invoices** > **Payments** (a **Pay** button per method, and e-Transfer instructions). The money goes straight to your own account with that service (see the Client Invoicing guide). With no payment options set, the invoice has no pay buttons.

## When Your Plan No Longer Includes the Client Portal

If you move to a plan without the client portal, or your subscription lapses, your clients can still sign in and **read** everything (messages, documents, invoices, appointments), and change their own contact details and email preferences. They can't send new messages, upload or delete documents, or ask for appointments; the portal tells them to contact you directly. Everything works again as soon as your plan includes the portal. Meanwhile you can still download or delete the documents already shared, and click **Revoke Access** on a client's profile to end their access; inviting clients and uploading documents need the plan.

## Preferences

Clients can manage their own newsletter and campaign subscriptions from their portal's **Preferences** page, instead of only through the anonymous unsubscribe link in an individual email:

- **Newsletter**: a single subscribe/unsubscribe toggle, the same flag every newsletter (and poll) send checks.
- **Campaigns**: every drip campaign the client is currently active in, each with its own **Opt Out** button — opting out of one campaign does not affect any other campaign or the newsletter subscription.

The per-send and per-enrollment unsubscribe links already sent in newsletter and drip campaign emails keep working exactly as before; this page is an additional, authenticated way to reach the same settings, not a replacement.
