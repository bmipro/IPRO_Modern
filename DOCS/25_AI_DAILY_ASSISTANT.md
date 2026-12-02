# AI Daily Assistant

## What It Is

Every night the platform reviews your website leads and follow-ups and writes one prioritised **Suggested next action** onto your dashboard, with a short AI-written sentence on why it matters. It is a nudge for the first thing to do in the morning, not a report.

## Where It Shows

The **AI Daily Assistant** card sits at the top of the Dashboard, directly under the welcome line.

## Read the Card

1. Three counters: **New leads**, **Leads over 24 hours old**, **No follow-up scheduled**.
2. **Suggested next action**, one of:
   - call a named client because a named follow-up is N days overdue;
   - call a named lead that has been waiting N hours;
   - schedule a follow-up with a named client because nothing is on the books;
   - **You're all caught up** when none of those apply.
3. A grey one-line explanation from the AI of why that action matters, when one was generated.
4. **View** opens the right place: the client's record, the new-leads inbox, or the follow-up's client.

The priority is fixed: an overdue follow-up beats a waiting lead, which beats a client with no follow-up.

## How Often It Updates

Once a day, overnight. There is no refresh, regenerate, dismiss or snooze button. If you have already dealt with the item by the time you look, the card checks the live record and falls back to "all caught up" rather than showing stale advice.

## What Is Sent to the AI

This runs every night by itself, whether or not you open the Dashboard. For the grey sentence, iPro sends the AI service (Anthropic) one fixed line about the situation and nothing else:

- "A client follow-up is 3 days overdue." (only the number of days changes);
- "A new website lead (a contact request, not yet an existing client) has gone unanswered for 30 hours." (only the number of hours changes);
- "A client currently has no follow-up task scheduled at all."

What is **not** sent: no client or lead name, email, phone or other detail, and not the title or notes of your follow-up. The client's name and the follow-up's title appear on your own Dashboard card only; they never leave iPro. When nothing is due, no AI call is made at all.

If the AI explanation could not be generated, the counters and the suggested action still appear; only the grey sentence is missing.

## Turning AI Off

There is no switch for this in your own portal. If you do not want anything of yours sent to the AI service, contact iPro support and ask for AI to be switched off on your account. Once it is off, the card still shows the counters and the suggested action every morning, without the grey sentence, and **Draft with AI** is refused. Ask iPro again to turn it back on.

## Package Availability

The AI Daily Assistant is included with **Platinum** and **Broker** packages. On other packages the card shows the upgrade message instead.
