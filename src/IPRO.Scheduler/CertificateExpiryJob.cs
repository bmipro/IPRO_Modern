using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Hangfire;
using IPRO.Email;
using IPRO.Utility;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace IPRO.Scheduler;

// Watches TLS expiry on the platform's own names.
//
// WHY A WATCHDOG WHEN AZURE RENEWS THE CERTIFICATES ITSELF
// Since 2026-09-23 (TODO 505) every platform name carries an App Service managed certificate, which
// Azure renews on its own about 45 days before expiry. A renewal can still fail quietly: the July
// 2026 attempt never issued because the zone's CAA records did not allow DigiCert, and nothing said
// so. And what this guards is not portal-shaped: newsletter images resolve through
// https://app.iproadvisers.com/media/..., so an expired certificate breaks images in every
// newsletter, including mail already delivered, and nothing in the product reports it. Reading the
// live certificates every morning turns a silent non-renewal into a red row on the Job Scheduler
// dashboard and an email, a month before it matters. (A second copy of the check runs on the
// owner's machine, Check-CertExpiry.ps1, only while that machine is on.)
//
// WHY IT THROWS
// Hangfire has no "warning" state -- a job either succeeded or failed. Throwing after the email is
// sent is what turns an unrenewed certificate into a red row on the dashboard, which is the whole
// point of running it here. AutomaticRetry(Attempts = 0) keeps that from re-running and re-sending.
//
// 521 (2026-09-25): until then the red row and the email said "renew with the lego script on the
// other machine", the routine 505 retired. A watchdog that fires once in six months and then gives
// the wrong instruction is worse than silence: the text now says what to check, and the default
// list grew from the two hosts once renewed by hand to every platform name.
[AutomaticRetry(Attempts = 0)]
public class CertificateExpiryJob
{
    private static readonly string[] DefaultDomains =
    {
        "app.iproadvisers.com",     // newsletter image URLs resolve here on real sends
        "admin.iproadvisers.com",
        "www.iproadvisers.com",
        "iproadvisers.com",
        "www.iproaccountants.com",
        "iproaccountants.com",
        "www.ipromortgages.com",
        "ipromortgages.com"
    };

    // Deliberately NOT listed: advisers' custom domains. They carry the same kind of managed
    // certificate, but their list changes with every signup, and a failure there shows on one
    // adviser's site, not in every newsletter.

    private const int DefaultWarnDays = 30;

    internal static IReadOnlyList<string> DefaultWatchList => DefaultDomains;

    // 638 (found 2026-11-20 checking DOCS/20_CERTIFICATES.md): every adviser's free address
    // (name.247advisers.com) is served by ipro-prod-web under a *.247advisers.com WILDCARD certificate that was
    // bought from Sectigo and uploaded by hand. It does not renew itself (it expires 2027-01-25), and nothing
    // watched it: the guide called it "managed by the host, not our responsibility". It is watched now through a
    // name no adviser uses (every name under the wildcard gets the same certificate), and warned about earlier,
    // since buying and uploading takes longer than Azure's own renewal.
    internal const int FreeAddressWarnDays = 60;
    internal const string FreeAddressNote = "the *.{0} certificate on every adviser's free address; bought and uploaded by hand, it does not renew itself";

    // 675 (2026-11-23): with FreeAddressCertificate__Mode On, FreeAddressCertificateJob renews it from Let's Encrypt 30
    // days before expiry, so a warning 21 days ahead means that job has failed for nine mornings in a row.
    internal const int FreeAddressAutoWarnDays = 21;
    internal const string FreeAddressAutoNote = "the *.{0} certificate on every adviser's free address; the free-address-certificate job renews it 30 days before expiry, and has not";

    internal static string FreeAddressCheckHost(IConfiguration configuration)
    {
        var root = (configuration["App:TemporarySiteRootDomain"] ?? string.Empty).Trim().Trim('.').ToLowerInvariant();
        return "certificate-check." + (root.Length == 0 ? "247advisers.com" : root);
    }

    private readonly IEmailService _email;
    private readonly IConfiguration _configuration;
    private readonly ILogger<CertificateExpiryJob> _logger;

    public CertificateExpiryJob(IEmailService email, IConfiguration configuration, ILogger<CertificateExpiryJob> logger)
    {
        _email = email;
        _configuration = configuration;
        _logger = logger;
    }

    // What one handshake found: the certificate's expiry and what the TLS layer thought of it.
    internal readonly record struct CertificateProbe(DateTime NotAfterUtc, SslPolicyErrors Errors);

    // The live handshake; a test puts its own answer here, so the job's verdict is read without a network.
    internal Func<string, Task<CertificateProbe?>> Probe { get; init; } = GetCertificateAsync;

    public async Task RunAsync()
    {
        var domains = _configuration.GetSection("Certificates:Watch").Get<string[]>();
        if (domains == null || domains.Length == 0) domains = DefaultDomains;
        var freeAddress = FreeAddressCheckHost(_configuration);
        if (!domains.Contains(freeAddress, StringComparer.OrdinalIgnoreCase)) domains = domains.Append(freeAddress).ToArray();

        var warnDays = _configuration.GetValue<int?>("Certificates:WarnDays") ?? DefaultWarnDays;

        var problems = new List<string>();

        foreach (var domain in domains)
        {
            // Per-domain isolation, matching the other jobs: one unreachable host must not stop the
            // rest from being checked.
            try
            {
                var probe = await Probe(domain);
                if (probe == null)
                {
                    problems.Add($"{domain}: certificate could not be read");
                    _logger.LogWarning("Certificate check failed for {Domain}", domain);
                    continue;
                }

                // 683 (audit 2026-11-26, S01-16): only the expiry was read, so a host that had lost its custom-domain
                // binding (App Service then answers with its own *.azurewebsites.net certificate, valid for months)
                // was logged as healthy while browsers refused it. A certificate for another name is a problem.
                // Chain errors alone are not: an expired certificate raises them too, and expiry is judged below.
                if ((probe.Value.Errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0)
                {
                    problems.Add($"{domain}: the certificate served is not for this name (check that the certificate is still bound to the app for this host)");
                    _logger.LogWarning("Certificate served for {Domain} is not for that name", domain);
                    continue;
                }

                var expiry = probe.Value.NotAfterUtc;
                var daysLeft = (int)Math.Floor((expiry - DateTime.UtcNow).TotalDays);
                var isFreeAddress = string.Equals(domain, freeAddress, StringComparison.OrdinalIgnoreCase);
                if (daysLeft <= (isFreeAddress ? FreeAddressThreshold(_configuration, warnDays) : warnDays))
                {
                    var what = isFreeAddress ? $" ({string.Format(FreeAddressNoteFor(_configuration), domain["certificate-check.".Length..])})" : string.Empty;
                    problems.Add($"{domain}{what}: {daysLeft} days left (expires {expiry:yyyy-MM-dd})");
                    _logger.LogWarning("Certificate for {Domain} expires in {Days} days ({Expiry:u})", domain, daysLeft, expiry);
                }
                else
                {
                    _logger.LogInformation("Certificate for {Domain} has {Days} days remaining", domain, daysLeft);
                }
            }
            catch (Exception ex)
            {
                problems.Add($"{domain}: check threw -- {ex.Message}");
                _logger.LogWarning(ex, "Certificate check threw for {Domain}", domain);
            }
        }

        if (problems.Count == 0) return;

        await NotifyAsync(problems, warnDays);

        // Surfaces as a failed job on the Job Scheduler dashboard. See the class comment.
        throw new InvalidOperationException(FailureMessage(problems, warnDays));
    }

    internal static int FreeAddressThreshold(IConfiguration configuration, int warnDays) =>
        FreeAddressCertificateService.ModeFrom(configuration) == FreeAddressCertificateMode.On
            ? FreeAddressAutoWarnDays
            : Math.Max(warnDays, FreeAddressWarnDays);

    internal static string FreeAddressNoteFor(IConfiguration configuration) =>
        FreeAddressCertificateService.ModeFrom(configuration) == FreeAddressCertificateMode.On ? FreeAddressAutoNote : FreeAddressNote;

    private static bool IsHandRenewed(string problem) => problem.Contains("does not renew itself", StringComparison.Ordinal);
    private static bool IsSelfRenewed(string problem) => problem.Contains("the free-address-certificate job renews it", StringComparison.Ordinal);
    private static bool IsFreeAddress(string problem) => IsHandRenewed(problem) || IsSelfRenewed(problem);

    // The red row's text. Static, so a test reads it without a network.
    internal static string FailureMessage(IReadOnlyCollection<string> problems, int warnDays) =>
        "The certificate check found a problem -- " + string.Join("; ", problems) +
        $". Azure renews these managed certificates itself about 45 days before expiry, so one inside {warnDays} days " +
        "means that renewal has not happened: check that the zone's CAA record still allows digicert.com and that " +
        "the certificate is still bound to the app. A host that could not be read may simply be down. " +
        "See DOCS/20_CERTIFICATES.md, \"When a managed certificate does not renew\"." +
        (problems.Any(IsHandRenewed)
            ? " The free-address certificate is the exception: Azure never renews it. Renew it with the seller and upload " +
              "and bind the new one to ipro-prod-web (DOCS/20_CERTIFICATES.md, \"The free-address certificate\")."
            : string.Empty) +
        (problems.Any(IsSelfRenewed)
            ? " The free-address certificate is the exception: it renews itself from Let's Encrypt, and the " +
              "free-address-certificate job's row on the Job Scheduler says why it has not. Until it does, it can be renewed " +
              "by hand (DOCS/20_CERTIFICATES.md, \"The free-address certificate\")."
            : string.Empty);

    private async Task NotifyAsync(IReadOnlyCollection<string> problems, int warnDays)
    {
        var to = ResolveAlertRecipient();
        if (string.IsNullOrWhiteSpace(to))
        {
            _logger.LogWarning("Certificate expiry alert had no deliverable recipient; skipping email");
            return;
        }

        var html = AlertHtml(problems, warnDays);

        try
        {
            // 454 (2026-09-11): a returned false is a refused send, not a thrown one; say so.
            var sent = await _email.SendAsync(to, "IPRO Operations", "A certificate needs attention", html);
            if (!sent) _logger.LogWarning("Certificate expiry alert email to {To} was not sent: the provider refused it", to);
        }
        catch (Exception ex)
        {
            // The thrown exception below is still the durable signal, so a mail failure must not
            // swallow the alert entirely.
            _logger.LogWarning(ex, "Could not send certificate expiry alert email");
        }
    }

    // The email's body. Static, so a test reads it without a network.
    internal static string AlertHtml(IReadOnlyCollection<string> problems, int warnDays)
    {
        var rows = string.Concat(problems.Select(p =>
            $"<li style=\"margin-bottom:6px\">{System.Net.WebUtility.HtmlEncode(p)}</li>"));

        // 675: the checklist is about Azure's managed certificates; the free-address certificate gets its own words, and
        // an email about it alone no longer sends anyone to a CAA record that has nothing to do with it.
        var checklist = problems.Any(p => !IsFreeAddress(p))
            ? $"""
                <p style="margin-top:18px">Azure renews these certificates itself, about 45 days before they expire.
                  One inside {warnDays} days means that renewal has not happened. Check, in this order:</p>
                <ol style="padding-left:18px">
                  <li style="margin-bottom:6px">The domain's CAA record still allows DigiCert: <code>0 issue "digicert.com"</code>. Without it Azure cannot issue, and reports nothing.</li>
                  <li style="margin-bottom:6px">In the Azure portal, the managed certificate for that host: its status, and that it is still bound to the site.</li>
                  <li style="margin-bottom:6px">DOCS/20_CERTIFICATES.md, "When a managed certificate does not renew".</li>
                </ol>
              """
            : string.Empty;
        var freeAddress =
            problems.Any(IsSelfRenewed)
                ? """
                    <p style="margin-top:18px">The free-address certificate (every adviser's free address) renews itself from Let's Encrypt,
                      30 days before it expires. The free-address-certificate job's row on the Job Scheduler says why it has not.
                      Until it does, it can be renewed by hand: DOCS/20_CERTIFICATES.md, "The free-address certificate".</p>
                  """
                : problems.Any(IsHandRenewed)
                    ? """
                        <p style="margin-top:18px">The free-address certificate (every adviser's free address) does not renew itself:
                          renew it with the seller, then upload it to ipro-prod-web and bind it (DOCS/20_CERTIFICATES.md,
                          "The free-address certificate").</p>
                      """
                    : string.Empty;

        return $"""
            <div style="font-family:Arial,sans-serif;max-width:640px;margin:auto;color:#17223a">
              <div style="padding:22px;background:#b42318;color:white">
                <h1 style="margin:0;font-size:22px">A certificate needs attention</h1>
              </div>
              <div style="padding:24px;border:1px solid #dce4ef;border-top:0">
                <ul style="padding-left:18px">{rows}</ul>
                {checklist}{freeAddress}
                <p style="color:#475569;font-size:13px;margin-top:18px">
                  A host that could not be read at all may simply be down: check the site first.
                  Newsletter images are served from app.iproadvisers.com/media. If that certificate lapses,
                  images break in newsletters that have already been delivered, and nothing in the
                  portal will report it.
                </p>
              </div>
            </div>
            """;
    }

    // Email:NotificationEmail ships as a CHANGE_THIS_ placeholder and is not set in Azure, so
    // trusting it blindly would send alerts into the void. Fall through to the From address, which
    // is real and monitored.
    private string? ResolveAlertRecipient()
    {
        var candidates = new[]
        {
            _configuration["Certificates:AlertEmail"],
            _configuration["Email:NotificationEmail"],
            _configuration["Email:FromEmail"]
        };

        foreach (var candidate in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (candidate.Contains("CHANGE_THIS", StringComparison.OrdinalIgnoreCase)) continue;
            if (!candidate.Contains('@')) continue;
            return candidate;
        }
        return null;
    }

    // 683 (audit 2026-11-26, S01-17): how long the connection and, separately, the handshake may take.
    internal static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(15);

    private static Task<CertificateProbe?> GetCertificateAsync(string host) => GetCertificateAsync(host, 443, StepTimeout);

    internal static async Task<CertificateProbe?> GetCertificateAsync(string host, int port, TimeSpan stepTimeout)
    {
        // Raw handshake rather than an HTTP call: this has to report the certificate even when the
        // site is down, mid-deploy, or returning 5xx. The validation callback accepts everything
        // because the certificate is being inspected, not trusted -- an already-expired one still
        // has to be readable here.
        using var client = new TcpClient();
        var connect = client.ConnectAsync(host, port);
        if (await Task.WhenAny(connect, Task.Delay(stepTimeout)) != connect) return null;
        await connect;

        // 683 (S01-16): what the TLS layer found is kept (the certificate is still accepted, so it can be read).
        var errors = SslPolicyErrors.None;
        using var ssl = new SslStream(client.GetStream(), false);
        // 683 (audit 2026-11-26, S01-17): the handshake has a time limit too. A host that took the connection and then
        // said nothing held the job (and one of Hangfire's workers) until a restart, and the hosts after it went
        // unchecked. A handshake that runs out of time is a certificate that could not be read.
        using var handshakeTimeout = new CancellationTokenSource(stepTimeout);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                RemoteCertificateValidationCallback = (_, _, _, found) => { errors = found; return true; }
            }, handshakeTimeout.Token);
        }
        catch (OperationCanceledException) when (handshakeTimeout.IsCancellationRequested)
        {
            return null;
        }

        if (ssl.RemoteCertificate == null) return null;
        using var cert = new X509Certificate2(ssl.RemoteCertificate);
        return new CertificateProbe(cert.NotAfter.ToUniversalTime(), errors);
    }
}
