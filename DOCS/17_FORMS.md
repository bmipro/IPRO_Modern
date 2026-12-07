# Forms

## What It Is

A way to build a custom form once — with text fields, multi-line text, checkboxes, dropdowns, and section headers — and reuse it on any page of your website with a **Custom Form** block. Visitor submissions land in your Website Leads inbox, the same place contact-form and newsletter signups already go.

## Build a Form

1. Select **Forms** in the Agent Portal menu (under Website).
2. Click **New Form**.
3. Enter a form title (shown to visitors), an optional description, and the submit button text and success message a visitor sees after submitting.
4. Click **Add Field** for each question or input you need, and choose its type:
   - **Text (single line)** — a short answer, e.g. a name or reference number.
   - **Text (multi-line)** — a longer answer, e.g. "tell us more."
   - **Checkboxes (select multiple)** — a group of options a visitor can pick any number of, e.g. "which services are you interested in?"
   - **Dropdown (select one)** — a single choice from a list.
   - **Section header** — a heading with no input of its own, used to break a long form into clearly labeled parts.
   - **Date & time picker** — a calendar/clock input, e.g. "preferred meeting time."
5. For Checkbox and Dropdown fields, add 2 or more answer options.
6. Mark a field **Required** if a visitor must fill it in before submitting (not available on Section headers).
7. Click **Save Form**.

A form is fully editable and deletable at any time — editing a form updates it everywhere it's currently attached.

To see a form as visitors will, click **Preview** beside it in the **Forms** list. It opens in a new tab.

## Starting from a Template

Don't want to start from a blank form? Click **Start from a Template** on the Forms screen to browse a
library of ready-made forms — a few general-purpose ones, plus a few written for your specific business
type. Click **Use This Template** on any of them and it's copied into your own Forms list immediately —
edit it right away, or leave it exactly as it is and attach it to a page.

A template you adopt becomes a completely independent form the moment you adopt it: it's yours to edit
or delete, and it stays exactly as you left it even if the original template is later changed or removed
from the library.

## The Request Meeting Page Comes Pre-Wired

Every new website starts with a **Request Meeting** page that already carries a real meeting-request
form matched to your business type — what you'd like to discuss, who it's for (or loan intent /
entity type for Mortgage / Accountants), preferred meeting format, a date & time picker, and a notes
box. It appears in your Forms list as **"Request a Meeting"** the moment your site is created, so you
can edit its questions like any other form, and submissions land in Website Leads like any other form.
IPRO manages the per-vertical master templates in SuperAdmin → Starter Forms; your copy is yours alone.

## Attach a Form to a Page

1. Open **My Website** > **Manage Pages** and edit the page. Choose **Custom Form** in the list beside **Add Block**, then click **Add Block**.
2. In the new block, pick the form to display under **Which form?**.
3. Click **Save Block**. Visitors to that page now see the form, always showing whatever fields the form currently has — no need to touch the page again if you later add or change a field.

The same form can be attached to more than one page or block.

A newsletter or Did You Know sign-up sends the visitor a confirmation email, with three limits: someone whose address bounced or who reported your email as spam gets none; someone who unsubscribed gets the newsletter's (it is their way back) but not the Did You Know one; and one mailbox gets at most three confirmations a day from all iPro websites together. There is also a limit on the visitor's side: one internet connection (one office or home network) can cause at most 50 confirmation emails a day across all iPro websites; after that the form says "Too many sign-ups have come from your internet connection today. Please try again tomorrow." and nothing is saved. Messages that send no confirmation (the contact form, a download) are not affected. If the confirmation email cannot be sent just then (the email service is not answering, or iPro's hourly sending limit is reached), the form says "We couldn't send your confirmation email right now. Please try again later." instead of asking the visitor to check their email; the sign-up is still listed under your website leads. Another spelling of a Gmail address (dots, a +tag) is the same person and lands on the contact you already have.

A visitor who presses the button twice sends one submission: the same form with the same answers from the same email address within five minutes is taken once. A different form, or the same form with other answers, is a new submission and reaches you (until 2026-11-30 anything further from that address within five minutes was dropped, while the page said it was sent). The contact form, the form on a kept own website and testimonials follow the same rule: the same message twice is one, a different message is another.

## Send a Form Through a Campaign

A form doesn't need to be on a page to be sent out — from a Campaign's **Details** screen, add a step from the **Forms** tab and pick one of your forms. This adds an email step with a link to that form, hosted on your own site, that clients can click straight from their inbox. Your site needs to be published for the link to work, since the form page lives on your site's own domain.

## What Visitors See

Every Custom Form block always asks for a first name and email address (required), plus an optional last name and phone number, above your own custom fields — this is what lets a submission become a real lead in your CRM. Below your fields, the visitor must tick a consent box: "I agree that (your business name) may use my information to respond to this request." The form includes the same spam protections as every other public form on your site (a hidden honeypot field, a timing check, and a simple math question).

## Where Submissions Go

Each submission creates a Website Lead of type **Form submission**, with a summary of every answer shown right in the Website Leads list. Click **View Answers** on a form-submission lead to see each field and its answer laid out individually — useful when a visitor selected several checkboxes at once.

## Deleting a Form

Deleting a form doesn't delete any leads it already generated — their submitted answers are kept exactly as they were received. Any page still displaying the deleted form's block simply stops showing that block; nothing breaks.

## Package Availability

Forms are included with every package.
