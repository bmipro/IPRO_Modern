# Newsletters and Campaigns

## Create a Newsletter

1. Select **Newsletter** in the Agent Portal.
2. Click **Create Newsletter**.
3. Optionally choose **Start from a template** to pre-fill the subject and body from one of Super Admin's starter templates, or start blank.
4. Optionally enter a topic and click **Draft with AI** to get a starting subject line and body written for you — review and edit before saving, it's a starting point, not a finished newsletter. This is a Platinum/Broker package feature; on Silver or Gold the button explains the upgrade needed instead of drafting.
5. Enter the subject line.
6. Optionally enter an **Edition** (e.g. "November 2026 Newsletter") and choose a **Banner Image** from the shared starter-banner gallery — the same stock picture library used for website Hero blocks and article covers. Pick a group to narrow the list, then click **Use this banner**; each picture is shown as the wide strip cut from its middle. iPro adds pictures to the library from time to time, and a new one is offered to every adviser at once. Leave Edition blank to default to the current month automatically.
7. Compose the HTML newsletter body in the rich editor (formatting toolbar, or switch to raw HTML source).
8. Add a plain-text version for email clients that do not display HTML.
9. Click **Save and Preview**. The newsletter is saved as a draft and its preview opens, where you can test-send it and choose who receives it.

Every newsletter sends inside a branded wrapper: your banner (if chosen), a colored title bar showing the Edition and your website link (in your own portal color, picked from the color dots at the bottom of the portal's left menu), your content, then a footer with your name, company, phone, and email — plus your profile photo next to your name if you've uploaded one (Agent Portal → **My Profile** → **Photo**). You only ever compose the middle part — the wrapper is added automatically at send time, so **Preview** and **Test Send** both show the exact finished email, banner and footer included. This wrapper applies to newsletters only, not drip campaign steps (see below).

Super Admin manages the library of starter templates agents can choose from (see `07_SUPER_ADMIN.md`).

## Add Extra Articles to a Newsletter

Beyond the main subject/body, a newsletter can carry extra article cards (each with its own title, image, and content) that render below the main body inside the same branded wrapper. From the **Edit** page:
- **Insert from Articles**: pick one of your existing library Articles from the dropdown and click Insert — copies its title, image, and content in as a new article card. Fastest way to reuse something you already wrote for Did You Know or a Drip Campaign.
- **Add Article**: write something fresh, specific to this one newsletter issue, right there in the form (own rich-text editor, own optional image).

Either way, remove one with the trash icon next to it; order follows the order you added them in. The share icon beside an article card starts a social post from it (see **Share to Social** below).

### Sidebar Buttons

Further down the same **Edit** page, **Sidebar Buttons** adds a narrow column of link buttons beside the newsletter body, for example "Visit my website" or "Book an appointment". Under **Add Button**, enter the button label and its web address (starting with https:// or http://, or a page of your own site such as /contact, which the email turns into that page's full address) and click **Add Button**; remove one with its trash icon. The buttons take your portal color. With no buttons added, the newsletter has no sidebar.

### Share to Social

**Share to Social** at the top of the **Edit** page opens **Social Posts** with the newsletter's subject as the topic and the opening of its plain-text version (about the first 500 characters) as the starting text, ready for you to shape and post (see the Social Posts guide). The share icon on an article card does the same with that article's title and the opening of its text.

## Edit, Duplicate, or Reuse a Newsletter

1. Open **Newsletter**.
2. Locate the newsletter.
3. Click **Edit** to change the reusable content.
4. Click **Duplicate** to create a separate version without overwriting the original. The copy keeps the banner, the edition title, the articles and the sidebar buttons; change the edition title if it names an earlier month.
5. Save before previewing or sending.

The newsletter is reusable. Each send creates a separate send record with its own audience, schedule, and tracking.

## Preview a Newsletter

1. Open the newsletter.
2. Click **Preview**.
3. Review the subject, formatting, links, images, and mobile readability.
4. Return to edit if changes are needed.

## Send a Test

1. Open the newsletter preview.
2. Click **Test Send**.
3. Check the agent's current profile email, including spam or junk folders.
4. Correct any formatting or links before sending to clients.

An account can send 10 test emails an hour, counted across all its newsletters. After that the page says "You have sent 10 test emails in the last hour. Please try again later."

## What Your Clients See in Their Inbox

The web address in the newsletter's header and contact line is your custom domain once it is live, written as you set
it under **My Website** -> **Shown in your emails as**; until then, your temporary domain.

Every newsletter and drip campaign email goes out with your business name at the start of the subject line, for example **Global Business Solution: October market update**, so your clients know it is from you before they open it. If your subject already includes your business name, it is left exactly as you wrote it. When a client replies, the reply comes to your own email address. The test send shows the subject exactly as your clients will see it.

At the foot of every newsletter and drip campaign email your clients see why they are receiving it, your company name and mailing address (from **My Profile**), an unsubscribe link, and "Sent with iPro on behalf of" your company. That is what Canada's anti-spam law asks of a commercial email. E-cards, e-letters, polls, Did You Know emails and testimonial requests close with the same lines.

A client who clicks the unsubscribe link lands on their email preferences page. It confirms they are unsubscribed and offers two choices: keep receiving birthday and anniversary greetings only, or **Resubscribe to everything** if they clicked by mistake. Only the client can make either choice; you cannot resubscribe them yourself. Greetings kept this way end if a card to them bounces, if they report one as spam, or if they press the Unsubscribe button their mail app shows on it; they can tick the box again on their preferences page.

If the person was already deleted from your Clients when they press Unsubscribe in an old newsletter, their choice is still kept for 30 days (as long as Recently Deleted keeps them): restore them, or add or import their address again, and they come back unsubscribed.

## Choose the Audience

Click **Send** and choose one audience:

- **All newsletter subscribers** sends to all opted-in clients.
- **Account type / group** sends to opted-in clients assigned to one account type.
- **One individual client** sends to that client only if they are currently opted in.

Only clients with usable email addresses are included. All three audience choices respect each client's **Newsletter subscribed** setting on their client profile — a client who has unsubscribed (or was never opted in) is skipped by every audience type, not just "All newsletter subscribers."

## Send Now

1. Choose the audience.
2. Select **Send now**.
3. Confirm the send.
4. The page answers at once: it says the newsletter is being sent and to how many. The sending itself happens in the background and usually starts within a minute.
5. The result (sent, could not be sent, still to go) appears in the send history on the newsletter's own page as it completes, and that page updates by itself. A send that fails or stops part-way says so there, in its own row.

## Schedule for Later

1. Choose the audience.
2. Select **Schedule for later**.
3. Choose a future date and time in the agent's profile time zone.
4. Confirm the schedule.

To stop a future send, open the newsletter's send history and select **Cancel** before dispatch begins.

A newsletter goes once to the same people. Pressing **Confirm Send** a second time, or asking again for the same newsletter to the same audience for a time within ten minutes of the first, sends nothing more, and the page says "A send of this newsletter to the same people is already scheduled or going out. Nothing new was sent." A different audience is a different send; so is the same audience at another time, or after you cancel the first one.

## Review Delivery Tracking

Open the newsletter preview and review the send history, which now shows open rate and click rate percentages alongside the raw counts:

- Recipients, sent, opened, and open rate
- Clicked and click rate
- Delivered, failed, deferred, bounced, or rejected (recipient-level detail below the send history table)
- Provider response or issue

A recipient who marked the newsletter as spam reads **Reported spam**: it arrived (it counts as delivered, not failed), and they are now unsubscribed from all your marketing email. A recipient who clicked the unsubscribe link reads **Unsubscribed**.

The mail service's delivery reports update these results. Open tracking can be affected by privacy protection, image blocking, and email client behavior.

**Delivered, but not in the main inbox list.** A newsletter is sent as bulk mail, with the one-click unsubscribe that Gmail and Yahoo require of it. Those mailbox providers often file such mail under a tab or folder of its own: **Promotions** in Gmail, **Newsletters** or **Offers** in Yahoo. It has arrived, and a search of the mailbox finds it. A client who moves one to the inbox, or adds your address to their contacts, usually gets the later ones in the inbox. Messages, document requests and invitations are sent one at a time and land in the inbox as ordinary mail.

**An open in the first minute is not counted.** Mail servers and security tools often load a message the moment it arrives, before a person has seen it. So an open or a click in the first 60 seconds after sending is left out, for every kind of email. If you test on yourself, wait a minute before opening.

## Subscribers and Unsubscribe

1. Open **Newsletter**.
2. Select **Subscribers** to review opted-in CRM clients.
3. Newsletter emails include an unsubscribe path.
4. An unsubscribe updates the CRM client's newsletter preference.

## Write a Reusable Article

1. Select **Articles** (under the Marketing section of the left nav).
2. Create an article: title, a short summary (the teaser line under the title in your website's Blog listing), and content with the full rich-text editor (headings, bold, italic, underline, lists, links). A Did You Know block does not use the summary: it shows the first lines of the article itself.
3. Optionally attach an image and mark it Published.
4. Articles aren't sent anywhere on their own — pick published articles directly on a Did You Know website block, attach one to its own page with the Article Page block, pull one into a Drip Campaign step, or insert one into a newsletter. Write once, reuse everywhere.

## Create a Drip Campaign

1. Select **Campaigns**.
2. Create a campaign name and description.
3. Add steps in the order they should be sent.
4. For each step, set the subject, content (same rich editor used for newsletters), and delay in days.
5. Alternatively, pull in an existing newsletter, form, or **Article** as a step instead of writing fresh content.
6. Each step has **Edit** (change its subject, delay days and body, then **Save Step**) and a delete (trash) button, which removes the step at once without asking. Under **Edit** you can also replace the step's content with an existing newsletter (**Use Newsletter Content**) or article (**Use Article Content**).

Steps go out in the order you added them, and they cannot be moved. To change the order, delete steps and add them again in the order you want: a new step always goes to the end.

Each campaign's **Performance** section shows sent, delivered, opened, and clicked counts plus open/click rate percentages per step, based on the same delivery reports from the mail service used for newsletters.

### Start from a ready-made series

Under **Start from a ready-made series** on the Campaigns page you find written series for your profession: a welcome for a new client, a note to someone you have not spoken to in a while, a thank-you with a request for a few words, and series for renewals, year-ends or seasonal visits. Click **Read the emails** to read a series before you take it.

**Use this series** adds it to your campaigns as your own copy, **switched off**. Nothing is sent by taking one. Read each email, change any wording under **Edit**, and press **Activate** when it says what you want. Your copy is yours: you can take the same series again later and get a fresh one.

### Names and dates in a campaign email

In a step's subject or body you can write these words in square brackets, and iPro fills them in for each client when the email goes:

- `[First name]`: the client's first name. With no first name on file, "Hello [First name]," reads "Hello,".
- `[Your name]`: your first and last name.
- `[Your business]`: your company name (your own name when you have none).
- `[Date]`: the client's date, for a campaign that started from one, written like "March 14, 2027". For a client you added yourself it reads "coming up".

### A campaign that starts by itself from a client's date

If your package includes client life events, each campaign's page has a card **Start by itself from a client's date**. Choose the kind of date (your renewal date or **Anniversary**), how many days before it the campaign should begin, switch on **Start this campaign by itself** and click **Save**. Each morning iPro then adds every client whose date is that many days away, and the campaign's emails go to them like any other enrollment. The card lists who is coming up in the next 60 days.

- The campaign must be active; while it is paused nobody is added.
- A client is added once for each time their date comes round, and never while they are already running in the campaign.
- A client whose date is already closer than the days you chose is not added by itself, because the first email would arrive late. The card says how many there are; add them yourself under **Enroll Audience** if you want them to get it.
- Someone who unsubscribed from your email is never added.

### A campaign that sends its own document request

If your package includes the client portal, each campaign's page has a card **Send a document request when a client is added**. Use it when the campaign's emails tell clients you will send them a document request, as the ready-made tax season and year-end series do.

1. Under **Start from a list**, choose a ready-made list for your profession or one of your own saved lists and click **Fill in**, or type the name and the documents yourself, one on each line.
2. Switch on **Send this request to each client added from now on** and click **Save**.

About five minutes after a client is added to the campaign, by you or by the campaign's own start from a date, iPro sends them this list as an ordinary document request: one email with the list and a button, with an invitation to your portal if they have no sign-in yet. It then appears under **Document Requests** like any other, with the same reminders.

- The campaign must be active; while it is paused nothing is sent.
- Clients already in the campaign when you switch it on are not sent one.
- A client who already has an open request of the same name is not sent another, and a client with no email address gets none. The card lists who got none, and why.
- A ready-made series that promises a document request arrives with a fitting list filled in and the switch off, so you can read the list first.

## Enroll Recipients in a Campaign

1. Open the campaign.
2. Enroll either an account type/group or one individual client.
3. Activate the campaign.
4. Review enrollment and step progress.
5. Click **Stop** beside an enrollment under **Enrollments** if the client should stop receiving the sequence. The enrollment then reads **Cancelled** and its remaining steps are not sent. Active enrollments are listed first, 50 to a page; use **Next** to see the rest.

**Enroll Group** enrolls the people in the group who subscribed to your mailings. When it leaves others out, the page says how many, for example "14 of these 40 have not subscribed to your mailings", and **Enroll them too** enrolls those as well: include them only if they agreed to receive your emails. Someone who unsubscribed from all your email is never enrolled. Enrolling one client by name works for anyone who has not unsubscribed.

A client has one running enrollment in a campaign at a time. Enrolling a group again adds only the clients who are not already running in it, and pressing Enroll twice does not enroll anyone twice. **Resume failed** restarts a failed enrollment from the step that never went out; if you have meanwhile enrolled that client again, the failed one is left as it is and the page says how many were not resumed, so nobody receives the remaining steps twice.

Campaign access is controlled by package features.

Every drip campaign email includes an unsubscribe link. A client who clicks it is asking to stop hearing from you, so it stops every marketing email from you to that client: the campaign enrollment is cancelled (its status changes to **Cancelled** and future steps stop), and your newsletters and other marketing emails stop too, except birthday or anniversary greetings the client has asked to keep receiving. Invoices and other transactional emails still arrive.

### When Each Step Goes Out

- **Step 1** is sent within a minute of enrolling the recipients (since 2026-09-02). Before that, the first step waited for the hourly run.
- Later steps are sent by the hourly run once their delay has passed.
- Each adviser's campaigns send up to 200 emails an hour, and advisers take turns, so one large campaign does not hold up the others. A step to more people than that goes out over the following hours (a step to 1,500 clients takes about 8 hours), so two clients enrolled together may receive the same step some hours apart. This includes step 1: enrolling a large group sends the first 200 within a minute and the rest 200 an hour.
- Each step's delivery is under **Email Activity → Campaigns**: one row per step, with the recipients and their delivered / opened status.
