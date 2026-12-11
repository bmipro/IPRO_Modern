using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using IPRO.Business.Services;
using IPRO.Email;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace IPRO.IntegrationTests;

// Batch 32, writer A.
//
//   Decision 64  the sentence an adviser reads when the email service refuses a message says what to check
//   X06-13       SendGrid, dropped in 2026-09, is gone as a sender and as a webhook; Azure is the one provider, and
//                SuperAdmin's Email Setup shows only what really sends
//   X04-05       the tracking-link signing key and the visitor-hash key are their own settings, never the Event Grid
//                webhook secret; with none set (staging) links go direct and visitor hashes are plain, as before
public class Batch32ATests
{
    // ---- decision 64 ---------------------------------------------------------------------------------------

    [Fact]
    public void A_refused_email_tells_the_adviser_to_check_the_address()
    {
        Assert.Equal("The email service did not accept this email. Please check the email address.", EmailSendText.Refused);
        // Still a whole sentence the screens can put their own words around, naming nothing of iPro's set-up.
        Assert.True(char.IsUpper(EmailSendText.Refused[0]));
        Assert.EndsWith(".", EmailSendText.Refused);
        foreach (var inside in new[] { "Email__", "Azure", "Amazon", "SendGrid", "Status" })
            Assert.DoesNotContain(inside, EmailSendText.Refused, StringComparison.OrdinalIgnoreCase);
    }

    // ---- X06-13: the provider --------------------------------------------------------------------------------

    [Fact]
    public void Azure_is_the_only_provider_and_SendGrid_no_longer_starts_in_Production()
    {
        Assert.Equal(new[] { "Azure" }, EmailProviderChoice.Known);
        Assert.Equal(EmailProviderChoice.Azure, EmailProviderChoice.Resolve(null, isProduction: true));
        Assert.Equal(EmailProviderChoice.Azure, EmailProviderChoice.Resolve("azure", isProduction: true));

        var refused = Assert.Throws<InvalidOperationException>(() => EmailProviderChoice.Resolve("SendGrid", isProduction: true));
        Assert.Contains("\"SendGrid\"", refused.Message);
        Assert.Contains("does not start", refused.Message);

        // Outside Production an unknown value still resolves to Azure, as before.
        Assert.Equal(EmailProviderChoice.Azure, EmailProviderChoice.Resolve("SendGrid", isProduction: false));
    }

    [Fact]
    public void SendGrids_sender_its_settings_and_its_webhook_are_gone()
    {
        Assert.Null(typeof(EmailSettings).Assembly.GetType("IPRO.Email.SendGridEmailService"));
        Assert.Null(typeof(EmailSettings).GetProperty("SendGridApiKey"));

        var newsletter = typeof(IPRO.Web.Controllers.NewsletterController);
        Assert.DoesNotContain(newsletter.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static),
            m => m.Name.Contains("SendGrid", StringComparison.OrdinalIgnoreCase));

        // Its address is an ordinary path now: no longer listed as a machine's endpoint, so a browser that lands there
        // gets the branded page like any other unknown address.
        Assert.True(IPRO.Utility.StatusPagePolicy.ShouldRender("/Newsletter/SendGridEvents", "text/html"));

        foreach (var app in new[] { "IPRO.Web", "IPRO.Admin" })
        {
            var program = File.ReadAllText(RepoFile("src", app, "Program.cs"));
            Assert.DoesNotContain("SendGridEmailService", program);
            Assert.Contains("builder.Services.AddScoped<AzureEmailService>", program.Replace("IEmailService, AzureEmailService>", "AzureEmailService>"));
        }

        using var settings = JsonDocument.Parse(File.ReadAllText(RepoFile("src", "IPRO.Web", "appsettings.json")));
        var email = settings.RootElement.GetProperty("Email");
        Assert.False(email.TryGetProperty("SendGridApiKey", out _));
        Assert.False(email.TryGetProperty("SendGridEventWebhookPublicKey", out _));
        Assert.Equal("Azure", email.GetProperty("Provider").GetString());
    }

    // ---- X06-13: SuperAdmin's Email Setup ---------------------------------------------------------------------

    private static IPRO.Admin.Models.EmailSetupViewModel Setup(string provider, string connection = "Configured (endpoint acs.example.test)", bool hasConnection = true) => new()
    {
        Provider = provider,
        HasAzureConnectionString = hasConnection,
        AzureConnectionStringPreview = connection,
        FromEmail = "donotreply@example.test",
        FromName = "iPro",
        ReplyToEmail = "support@example.test",
    };

    [Theory]
    [InlineData("Azure", true)]
    [InlineData("azure", true)]
    [InlineData("", true)]          // unset means Azure
    [InlineData("SendGrid", false)] // a production app does not start with it; the screen says it needs attention
    [InlineData("Folder", false)]
    public void The_provider_row_is_OK_only_for_Azure_or_no_value(string provider, bool ok)
    {
        var rows = IPRO.Admin.Controllers.EmailSetupController.BuildSettings(Setup(provider));
        var row = Assert.Single(rows, r => r.Name == "Email__Provider");
        Assert.Equal(ok, row.IsConfigured);
        if (provider.Length == 0) Assert.Equal("Not set (means Azure)", row.Value);
    }

    [Fact]
    public void Every_row_and_the_sending_card_are_Azures_whatever_the_provider_says()
    {
        foreach (var provider in new[] { "Azure", "SendGrid", "" })
        {
            var model = Setup(provider, "Missing", hasConnection: false);
            Assert.Equal("Azure Communication Services", model.ProviderDisplayName);
            Assert.False(model.HasSendingCredential);

            var rows = IPRO.Admin.Controllers.EmailSetupController.BuildSettings(model);
            Assert.Equal(new[] { "Email__Provider", "Email__AzureCommunicationConnectionString", "Email__FromEmail", "Email__FromName", "Email__ReplyToEmail" },
                rows.Select(r => r.Name).ToArray());
            // (The Provider row's value is what is set, so it shows "SendGrid" back when that is the slip.)
            Assert.All(rows, r => Assert.DoesNotContain("SendGrid", r.Name + " " + r.HelpText, StringComparison.OrdinalIgnoreCase));
            Assert.All(rows.Where(r => r.Name != "Email__Provider"), r => Assert.DoesNotContain("SendGrid", r.Value, StringComparison.OrdinalIgnoreCase));
            Assert.False(rows.Single(r => r.Name == "Email__AzureCommunicationConnectionString").IsConfigured);
        }

        Assert.True(Setup("Azure").HasSendingCredential);

        var view = File.ReadAllText(RepoFile("src", "IPRO.Admin", "Views", "EmailSetup", "Index.cshtml"));
        Assert.DoesNotContain("verified in SendGrid", view);
        Assert.Contains("Amazon SES", view);
        Assert.Contains("Email__Ses__Streams", view);
    }

    // ---- X04-05 ----------------------------------------------------------------------------------------------

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    [Fact]
    public void The_webhook_secret_never_signs_a_link_or_keys_a_visitor_hash()
    {
        var hookOnly = Config(("Email:AzureEventWebhookSecret", "the-hook"));
        Assert.Null(EmailTrackingLinks.SigningKey(hookOnly));
        Assert.Empty(EmailTrackingLinks.VerificationKeys(hookOnly));
        Assert.Null(IPRO.Web.Controllers.PublicWebsiteController.VisitorHashKey(hookOnly));

        // Each key is its own setting, and the visitor hash no longer borrows the link key either.
        var own = Config(("Email:AzureEventWebhookSecret", "the-hook"), ("Email:TrackingSigningKey", "links"), ("Analytics:VisitorHashKey", "visits"));
        Assert.Equal("links", EmailTrackingLinks.SigningKey(own));
        Assert.Equal(new[] { "links" }, EmailTrackingLinks.VerificationKeys(own));
        Assert.Equal("visits", IPRO.Web.Controllers.PublicWebsiteController.VisitorHashKey(own));
        Assert.Null(IPRO.Web.Controllers.PublicWebsiteController.VisitorHashKey(Config(("Email:TrackingSigningKey", "links"))));

        // TrackingSigningKeyPrevious still verifies the links already in inboxes, alone or after the current key.
        Assert.Equal(new[] { "older" }, EmailTrackingLinks.VerificationKeys(Config(("Email:AzureEventWebhookSecret", "the-hook"), ("Email:TrackingSigningKeyPrevious", "older"))));
        Assert.Equal(new[] { "links", "older" }, EmailTrackingLinks.VerificationKeys(Config(("Email:TrackingSigningKey", "links"), ("Email:TrackingSigningKeyPrevious", "older"))));
    }

    [Fact]
    public void With_no_key_at_all_as_on_staging_links_go_direct_opens_still_count_and_hashes_are_plain()
    {
        var staging = Config(("Email:AzureEventWebhookSecret", "the-hook"));
        const string html = "<p><a href=\"https://www.example.test/rates\">Rates</a></p>";

        var sent = EmailTrackingLinks.Instrument(html, "ecard", "tok123", "https://app.example.test", EmailTrackingLinks.SigningKey(staging));
        Assert.Contains("href=\"https://www.example.test/rates\"", sent);
        Assert.DoesNotContain("/t/c/", sent);
        Assert.Contains("https://app.example.test/t/o/ecard/tok123.gif", sent);

        var key = IPRO.Web.Controllers.PublicWebsiteController.VisitorHashKey(staging);
        Assert.Equal(
            IPRO.Web.Controllers.PublicWebsiteController.VisitorHashFor(null, 7, "2026-12", "203.0.113.20", "Mozilla/5.0"),
            IPRO.Web.Controllers.PublicWebsiteController.VisitorHashFor(key, 7, "2026-12", "203.0.113.20", "Mozilla/5.0"));
    }

    // ---- helpers ---------------------------------------------------------------------------------------------

    private static string RepoFile(params string[] parts)
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "IPRO.sln")))
            dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return Path.Combine(new[] { dir! }.Concat(parts).ToArray());
    }
}
