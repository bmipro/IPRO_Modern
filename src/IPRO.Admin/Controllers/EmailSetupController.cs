using IPRO.Admin.Models;
using IPRO.DataAccess.Repositories;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace IPRO.Admin.Controllers;

[Authorize(Policy = "SuperAdmin")]
public class EmailSetupController : Controller
{
    private readonly IUnitOfWork _uow;
    private readonly IConfiguration _configuration;
    private readonly IWebHostEnvironment _environment;

    public EmailSetupController(IUnitOfWork uow, IConfiguration configuration, IWebHostEnvironment environment)
    {
        _uow = uow;
        _configuration = configuration;
        _environment = environment;
    }

    public async Task<IActionResult> Index()
    {
        var provider = _configuration["Email:Provider"] ?? "Azure";
        var azureConnectionString = _configuration["Email:AzureCommunicationConnectionString"] ?? string.Empty;
        var fromEmail = _configuration["Email:FromEmail"] ?? string.Empty;
        var fromName = _configuration["Email:FromName"] ?? string.Empty;
        var replyToEmail = _configuration["Email:ReplyToEmail"] ?? string.Empty;
        var recentLogs = (await _uow.OperateLogs.FindAsync(l =>
                l.Module == "Billing" &&
                (l.Action == "InvoiceEmailFailed" || l.Action == "InvoiceEmail" || l.Action == "BillingIssueEmail")))
            .OrderByDescending(l => l.CreatedAt)
            .Take(25)
            .Select(EmailLogViewModel.FromLog)
            .ToList();

        var model = new EmailSetupViewModel
        {
            Provider = provider,
            HasAzureConnectionString = IsAzureConnectionStringConfigured(azureConnectionString),
            AzureConnectionStringPreview = MaskAzureConnectionString(azureConnectionString),
            FromEmail = fromEmail,
            FromName = fromName,
            ReplyToEmail = replyToEmail,
            EnvironmentName = _environment.EnvironmentName,
            RecentLogs = recentLogs,
            RecentFailureCount = recentLogs.Count(l => l.Action == "InvoiceEmailFailed")
        };

        model.Settings = BuildSettings(model);
        return View(model);
    }

    private static bool IsAzureConnectionStringConfigured(string value) =>
        !string.IsNullOrWhiteSpace(value) && value.Contains("endpoint=", StringComparison.OrdinalIgnoreCase);

    // Batch 32 (X06-13): Azure Communication Services is the one provider iPro's own email goes through (SendGrid's code
    // is removed), so every row is Azure's. The Provider row is OK when it is unset or "Azure"; any other value stops
    // the app at start-up in Production (EmailProviderChoice), so it is shown as needing attention.
    internal static List<EmailSettingStatusViewModel> BuildSettings(EmailSetupViewModel model) =>
    [
        new()
        {
            Name = "Email__Provider",
            Value = string.IsNullOrWhiteSpace(model.Provider) ? "Not set (means Azure)" : model.Provider,
            IsConfigured = model.IsAzureProvider,
            HelpText = "The service that sends iPro's own email. \"Azure\" (Azure Communication Services) is the only value; with any other value the app does not start in Production."
        },
        new()
        {
            Name = "Email__AzureCommunicationConnectionString",
            Value = model.AzureConnectionStringPreview,
            IsConfigured = model.HasSendingCredential,
            HelpText = "Azure Communication Services connection string (starts with endpoint=). Required on both ipro-prod-web and ipro-prod-admin."
        },
        new()
        {
            Name = "Email__FromEmail",
            Value = string.IsNullOrWhiteSpace(model.FromEmail) ? "Missing" : model.FromEmail,
            IsConfigured = !string.IsNullOrWhiteSpace(model.FromEmail),
            // 683 (audit 2026-11-26, A02-14): the help follows the provider that is sending; it named SendGrid on Azure.
            HelpText = "Sender address. Its domain must be verified in Azure Communication Services, with a matching sender username."
        },
        new()
        {
            Name = "Email__FromName",
            Value = string.IsNullOrWhiteSpace(model.FromName) ? "Missing" : model.FromName,
            IsConfigured = !string.IsNullOrWhiteSpace(model.FromName),
            HelpText = "Display name shown in recipients' inboxes."
        },
        new()
        {
            Name = "Email__ReplyToEmail",
            Value = string.IsNullOrWhiteSpace(model.ReplyToEmail) ? "Missing" : model.ReplyToEmail,
            IsConfigured = !string.IsNullOrWhiteSpace(model.ReplyToEmail),
            HelpText = "Replies go here. Use support or billing if users should be able to respond."
        }
    ];

    // 683 (audit 2026-11-26, A02-14): the Azure connection string is judged as one: only its endpoint's host is shown,
    // never the access key. It went through the SendGrid check and read "does not look like a SendGrid key" on
    // production, the screen meant for an email outage pointing at a key that was never wrong.
    internal static string MaskAzureConnectionString(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "Missing";
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!part.StartsWith("endpoint=", StringComparison.OrdinalIgnoreCase)) continue;
            return Uri.TryCreate(part["endpoint=".Length..].Trim(), UriKind.Absolute, out var endpoint) && !string.IsNullOrEmpty(endpoint.Host)
                ? $"Configured (endpoint {endpoint.Host})"
                : "Configured but its endpoint= is not a web address";
        }
        return "Configured but has no endpoint= part";
    }
}
