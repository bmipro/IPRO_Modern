using System;
using System.IO;
using Xunit;

namespace IPRO.IntegrationTests;

// 489 (2026-09-14). Three facts the privacy policy had fallen behind on, found while preparing the
// Google OAuth verification (DOCS/27) and building the platform's own open/click tracking (488):
// clicks are recorded now, not just opens; Google's reviewer reads the policy for how the app uses
// calendar data, and one table row did not say; and production has sent through Azure Communication
// Services since 30 August while the table still named SendGrid as the deliverer. The policy has two
// copies -- the rendered partial and the Markdown source the reviewer works from -- and these tests
// keep both in step.
// 683 (audit 2026-11-26, O02-19): the reviewer's change log left this public repository for the private notes, so
// the test that read it is gone (a test run on GitHub cannot read the notes). Logging each policy edit there is
// part of making the edit; Batch26DocsTests keeps the log from coming back here.
public class PrivacyPolicyTests
{
    private const string Partial = @"src\IPRO.Web\Views\Shared\_LegalPrivacy.cshtml";
    private const string Markdown = @"DOCS\legal\privacy-policy.md";

    [Theory]
    [InlineData(Partial)]
    [InlineData(Markdown)]
    public void The_email_paragraph_names_clicks_and_says_the_platform_measures_them_itself(string file)
    {
        var text = Read(file);
        Assert.Contains("delivered, bounced, opened, clicked or reported as spam", text);
        // 488: a pixel and a redirect of our own, so the policy says so in plain words.
        Assert.Contains("small image", text);
        Assert.Contains("advertising", text);
    }

    [Theory]
    [InlineData(Partial)]
    [InlineData(Markdown)]
    public void Google_calendar_use_is_described_where_google_will_look(string file)
    {
        var text = Read(file);
        Assert.Contains("Your Google Calendar, if you connect it", text);
        // 493: there is no calendar chooser (GoogleCalendarId is always "primary"), so the policy says so.
        Assert.Contains("primary Google calendar", text);
        Assert.DoesNotContain("calendar you choose", text);
        Assert.Contains("email address", text);
        Assert.Contains("encrypted", text);
        Assert.Contains("Disconnect", text);
        Assert.Contains("Limited Use", text);
        Assert.Contains("developers.google.com/terms/api-services-user-data-policy", text);
    }

    [Theory]
    [InlineData(Partial)]
    [InlineData(Markdown)]
    public void The_processor_table_names_the_service_that_actually_sends_the_mail(string file)
    {
        var text = Read(file);
        Assert.Contains("Azure Communication Services", text);
        // ACS email data location for ipro-prod-email is Canada (read from the resource on 2026-09-14).
        Assert.Contains("and reporting on delivery", text);
        // 604 (2026-10-26): Amazon SES (ca-central-1) has carried advisers' email to their clients since
        // 2026-10-04, and SendGrid is no provider of iPro's any more (suspended 2026-08-30, the owner's
        // "no" of 2026-09-29), so the table names the one and not the other.
        Assert.Contains("Amazon Web Services (Amazon SES)", text);
        Assert.DoesNotContain("SendGrid", text);
        Assert.DoesNotContain("Standby", text);
    }

    [Theory]
    [InlineData(Partial)]
    [InlineData(Markdown)]
    public void Both_copies_carry_the_same_last_updated_date(string file)
    {
        var text = Read(file);
        Assert.Contains("Last updated: 1 January 2027", text);   // 823: the website builder's 90 days (decision 102)
        Assert.DoesNotContain("Last updated: 21 December 2026", text);   // 730: the lawyer's wording of 21 December
        Assert.DoesNotContain("Last updated: 19 November 2026", text);   // 529: the pop-up's cookie named
        Assert.Contains("ipro_popup_seen", text);
        Assert.DoesNotContain("Last updated: 18 November 2026", text);   // 528: the two visitor cookies named
        Assert.Contains("ipro_bar_closed", text);
        Assert.Contains("ipro_poll_voted", text);
        Assert.DoesNotContain("Last updated: 26 October 2026", text);
        Assert.DoesNotContain("Last updated: 17 September 2026", text);
        Assert.DoesNotContain("Last updated: 15 August 2026", text);
    }

    /// <summary>730 and the corrections of 7 December, as the lawyer approved them on 21 December 2026. The first-pages
    /// paragraph is the lawyer's own wording: it changes only with the lawyer.</summary>
    [Theory]
    [InlineData(Partial)]
    [InlineData(Markdown)]
    public void The_wording_the_lawyer_approved_in_December_is_on_both_copies(string file)
    {
        var text = Flat(Read(file));
        Assert.Contains("When you create your account, you can optionally answer a few questions about your business.", text);
        Assert.Contains("to draft your first website pages (this information is sent to Anthropic solely for that purpose)", text);
        Assert.Contains("Nothing goes live until you approve it, and you can skip the questions entirely if you prefer.", text);
        Assert.Contains("and your answers to the sign-up questions, if you ask us to draft your first website pages", text);
        Assert.Contains("DigiCert (through Microsoft Azure)", text);
        Assert.Contains("for the free website addresses we provide (our own domain name only)", text);
        Assert.DoesNotContain("Issuing SSL certificates for custom domains", text);
        Assert.Contains("iPro sets no advertising or tracking cookies on your website.", text);
        Assert.Contains("If you add a Google map or a YouTube video, Google may set its own cookies", text);
        Assert.Contains("loads it from Google, which receives the visitor", text);
        Assert.Contains("it prepares your daily suggestions overnight; what it sends for that purpose contains no client names or client details", text);
        Assert.Contains("You can ask us to switch AI features off for your account.", text);
        Assert.DoesNotContain("They are not applied to your data in the background", text);
    }

    /// <summary>One line of plain text: line breaks, indents, bold marks and tags do not split a sentence.</summary>
    private static string Flat(string text)
    {
        text = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", "").Replace("**", "");
        text = text.Replace("&rsquo;", "'").Replace(((char)0x2019).ToString(), "'");
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ");
    }

    private static string Read(string relative)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir!, relative));
    }
}
