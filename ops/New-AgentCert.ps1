# New-AgentCert.ps1 -- issue a Let's Encrypt certificate for ANY custom domain and bind it in Azure.
#
# WHY THIS EXISTS
# Binding a custom domain in the agent portal gets you as far as "Azure: Bound" and then stops. The
# site is HTTPS-only, Azure has no certificate for the new hostname, so the visitor is redirected to
# HTTPS and hits SSL_ERROR_BAD_CERT_DOMAIN -- the served cert is Microsoft's *.azurewebsites.net.
# Firefox blocks it outright. Observed on an adviser's own domain (say www.example.test), 2026-08-06.
#
# Azure's free App Service Managed Certificate is NOT an option on this subscription: it accepts the
# create request (202) and never produces a certificate. Reproduced repeatedly in July 2026 across two
# hostnames; that is why the platform domains ended up on lego in the first place. See
# DOCS/20_CERTIFICATES.md.
#
# Renew-Certs.ps1 (retired, last resort) names the two PLATFORM domains and calls this script for each.
# This script is the general case: any domain, any app, any DNS provider -- because agent domains live
# wherever the agent's registrar is (example.test may be on GoDaddy; the platform's own zone is elsewhere).
#
# USAGE
#   powershell -File New-AgentCert.ps1 -Domain www.example.com -Email certificates@example.com
#   powershell -File New-AgentCert.ps1 -Domain www.example.com -Email certificates@example.com -WebApp ipro-prod-web -ResourceGroup ipro-production
#
# WHAT IT NEEDS FROM YOU
# One DNS TXT record, published at the agent's registrar while the script waits. It prints exactly
# what to create and then polls public DNS until it appears.
#
# -Email is the Let's Encrypt account address. 683 (audit 2026-11-26, O01-13): it used to default to a
# person's own mailbox, in a public repository. Give it with -Email, or set IPRO_ACME_EMAIL on this
# PC once; use a role address (for example certificates@example.com), never a personal one.
#
# THE CERTIFICATE FILE'S PASSWORD (TODO 738 (18))
# lego writes the certificate as a password-protected .pfx file and Azure asks for that password at the
# upload. Each run makes its own password, uses it for that run and forgets it; no script or file on
# the PC holds one. The .pfx file is deleted once the upload has been tried (nobody knows its
# password any more). This script never prints the password and never writes it to a file. It IS on
# the command line of cmd.exe and lego.exe for as long as lego runs (the whole DNS wait) and of az
# during the upload: a PC that records command lines (process auditing, security software) records it
# there. lego keeps its own .crt and .key files in the certs folder: that folder is the thing to guard.

param(
    [Parameter(Mandatory = $true)][string]$Domain,
    [string]$WebApp = "ipro-prod-web",
    [string]$ResourceGroup = "ipro-production",
    [string]$Email = $env:IPRO_ACME_EMAIL,
    [int]$DnsWaitMinutes = 30
)

$ErrorActionPreference = "Continue"
$LegoDir = "C:\Users\admin\lego"
$Domain = $Domain.Trim().Trim('.').ToLowerInvariant()
$Email = ([string]$Email).Trim()

# 683 (audit 2026-11-26, O01-12): -Domain and -Email are pasted into a cmd.exe line further down. A value
# with a quote and an ampersand in it ran as a command. Both must look like what they are before
# anything else happens: a host name (letters, digits, hyphens, dots) and a plain email address.
if ($Domain -notmatch '^(?=.{1,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+([a-z]{2,63}|xn--[a-z0-9-]{1,59})$') {
    Write-Output "FAIL  -Domain must be a host name such as www.example.com. Nothing was requested."
    exit 1
}
if ($Email -notmatch '^[A-Za-z0-9._+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$') {
    Write-Output "FAIL  give the Let's Encrypt account address with -Email (or set IPRO_ACME_EMAIL). Nothing was requested."
    exit 1
}

function Step { param([string]$T) Write-Output "`n=== $T ===" }

Step "Preflight"
$fail = $false

if (Test-Path (Join-Path $LegoDir "lego.exe")) { "  ok    lego.exe present" } else { "  FAIL  lego.exe missing"; $fail = $true }

try {
    $acct = az account show --query name -o tsv 2>$null
    if ($LASTEXITCODE -eq 0 -and $acct) { "  ok    az signed in ($acct)" } else { "  FAIL  az not signed in"; $fail = $true }
} catch { "  FAIL  az unavailable"; $fail = $true }

# The hostname must already be bound in Azure. Issuing a certificate for a hostname App Service does
# not serve would produce a valid cert that can never be attached to anything.
# 683 (audit 2026-11-26, O01-12): the WHOLE name must be bound. The old test looked for the name anywhere in
# the list, so example.com passed while only www.example.com was bound, and a certificate was issued
# for a name the app does not serve.
$bound = az webapp config hostname list --webapp-name $WebApp --resource-group $ResourceGroup --query "[].name" -o tsv 2>$null
$boundNames = @($bound | ForEach-Object { ([string]$_).Trim().ToLowerInvariant() } | Where-Object { $_ })
if ($boundNames -contains $Domain) {
    "  ok    $Domain is bound to $WebApp"
} else {
    "  FAIL  $Domain is NOT bound to $WebApp/$ResourceGroup."
    "        Add and bind the domain in the agent portal first -- this script only adds the certificate."
    $fail = $true
}

if ($fail) { Write-Output "`nPreflight FAILED -- nothing was requested."; exit 1 }

# TODO 738 (18): a fresh certificate-file password for THIS run. It used to be read out of a script on this
# PC that held it in plain text. It is made here, lives in memory, goes to lego and to the Azure upload on
# their command lines, and this script never writes it to a file or shows it. Letters and digits only: it
# is pasted into the cmd.exe line below.
$pfxBytes = New-Object byte[] 24
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
$rng.GetBytes($pfxBytes)
$rng.Dispose()
$pfxPassword = [System.BitConverter]::ToString($pfxBytes).Replace('-', '')
$pfxBytes = $null
if ($pfxPassword -notmatch '^[0-9A-F]{48}$') {
    Write-Output "`n  FAIL  could not make a certificate-file password. Nothing was requested."
    exit 1
}
"  ok    a one-time certificate-file password was made for this run"

Step "Requesting certificate for $Domain"
"  lego will print a TXT record below. Publish it at the domain's registrar."
"  DNS for an agent domain is wherever THEIR registrar is -- not necessarily cPanel."

$logPath = Join-Path $LegoDir ("agentcert-" + ($Domain -replace '[^a-z0-9]', '-') + ".log")
Remove-Item $logPath -ErrorAction SilentlyContinue

# 683 (audit 2026-11-26, O01-11): when this request began. A certificate file left by an earlier run must
# not pass for a new one further down.
$requestStarted = Get-Date

$env:MANUAL_PROPAGATION_TIMEOUT = ($DnsWaitMinutes * 60).ToString()
$env:MANUAL_POLLING_INTERVAL = "15"

# Driven through cmd.exe with stdin redirected: lego's --dns manual provider
# blocks on Enter, and MSYS pipes do not interoperate with a native Windows binary's stdin.
# --dns.propagation.disable-ans/-rns skip lego's own propagation pre-check, which is unreliable in
# this environment; Let's Encrypt still performs the real validation.
$inner = '"' + (Join-Path $LegoDir 'lego.exe') + '"' +
         " run --accept-tos --email `"$Email`" --domains `"$Domain`" --dns manual" +
         " --dns.propagation.disable-ans --dns.propagation.disable-rns" +
         " --path .\certs --pfx --pfx.password `"$pfxPassword`" 2>&1"

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = "cmd.exe"
$psi.Arguments = '/c "' + $inner + '"'
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.UseShellExecute = $false
$psi.WorkingDirectory = $LegoDir

$proc = New-Object System.Diagnostics.Process
$proc.StartInfo = $psi
$proc.Start() | Out-Null

$expected = $null
$reader = $proc.StandardOutput
while (-not $reader.EndOfStream) {
    $line = $reader.ReadLine()
    if ($null -eq $line) { break }
    Add-Content -Path $logPath -Value $line -Encoding utf8
    if ($line -match 'TXT\s+"([^"]+)"') { $expected = $matches[1] }
    if ($line -match "Press 'Enter' when you are done") { break }
}

if (-not $expected) {
    Write-Output "  FAIL  lego did not emit a DNS challenge. See $logPath"
    try { $proc.StandardInput.WriteLine(""); $proc.StandardInput.Flush() } catch {}
    $proc.WaitForExit(10000) | Out-Null
    exit 1
}

Write-Output ""
Write-Output "  ############################################################"
Write-Output "  CREATE THIS DNS RECORD NOW:"
Write-Output ""
Write-Output "    Name:  _acme-challenge.$Domain"
Write-Output "    Type:  TXT"
Write-Output "    Value: $expected"
Write-Output ""
Write-Output "  In GoDaddy the Name field is usually just the part before the"
Write-Output "  domain, e.g. _acme-challenge.www"
Write-Output "  ############################################################"
Write-Output ""

$deadline = (Get-Date).AddMinutes($DnsWaitMinutes)
$found = $false
while ((Get-Date) -lt $deadline) {
    try {
        $txt = Resolve-DnsName -Name "_acme-challenge.$Domain" -Type TXT -Server 8.8.8.8 -ErrorAction SilentlyContinue
        foreach ($r in $txt) { if ($r.Strings -contains $expected) { $found = $true; break } }
    } catch {}
    if ($found) { break }
    Start-Sleep -Seconds 15
}

if ($found) {
    Write-Output "  DNS record is visible on 8.8.8.8. Submitting to Let's Encrypt..."
    Start-Sleep -Seconds 10
} else {
    # Deliberate: this DNS host has taken 20+ minutes before while the record was already live.
    # Let's Encrypt does its own lookup at validation time and is the real authority.
    Write-Output "  Timed out waiting to SEE the record. Submitting anyway -- Let's Encrypt will judge."
}

$proc.StandardInput.WriteLine("")
$proc.StandardInput.Flush()
while (-not $reader.EndOfStream) {
    $line = $reader.ReadLine()
    if ($null -eq $line) { break }
    Add-Content -Path $logPath -Value $line -Encoding utf8
}
$proc.WaitForExit()
$inner = $null; $psi.Arguments = $null

$pfx = Join-Path $LegoDir "certs\certificates\$Domain.pfx"
if (-not (Test-Path $pfx)) {
    Write-Output "`n  FAIL  no certificate produced. See $logPath"
    exit 1
}
# 683 (audit 2026-11-26, O01-11): the file must have been written by THIS run. When the request failed, the
# file of an earlier run was uploaded, bound and reported as SUCCESS, and the certificate still
# ended on its old date.
if ((Get-Item $pfx).LastWriteTime -lt $requestStarted) {
    Write-Output "`n  FAIL  $pfx is from an earlier run ($((Get-Item $pfx).LastWriteTime)): no new certificate was issued. See $logPath"
    Write-Output "        Nothing was uploaded or bound."
    exit 1
}

Step "Uploading to Azure"
# Batch 26 review C-2: one failed upload used to throw the new certificate file away (its password is
# forgotten below), and a second run is a second DNS record and a second certificate from Let's Encrypt.
# The upload is tried up to three times, and what az says is shown instead of hidden. Should az ever
# repeat its arguments in an error, the password is masked before the line is printed.
$thumb = $null
$uploadExit = 1
for ($uploadTry = 1; $uploadTry -le 3; $uploadTry++) {
    $uploadOut = az webapp config ssl upload --certificate-file $pfx --certificate-password $pfxPassword `
        --name $WebApp --resource-group $ResourceGroup --query thumbprint -o tsv 2>&1
    $uploadExit = $LASTEXITCODE
    $thumb = [string](@($uploadOut | Where-Object { $_ -isnot [System.Management.Automation.ErrorRecord] }) | Select-Object -Last 1)
    if ($uploadExit -eq 0 -and $thumb) { break }
    "  upload try $uploadTry of 3 failed (az ended with code $uploadExit)"
    @($uploadOut | Where-Object { $_ -is [System.Management.Automation.ErrorRecord] }) | ForEach-Object { "        az: " + ([string]$_).Replace($pfxPassword, '<the one-time password>') }
    if ($uploadTry -lt 3) { Start-Sleep -Seconds 20 }
}
$uploadOut = $null
# TODO 738 (18): the file's password is known to nobody once this run ends, so the file is of no use, whether
# the upload worked or not; after a good upload Azure holds the certificate. lego keeps its own .crt and
# .key beside it for the next run.
$pfxPassword = $null
Remove-Item $pfx -Force -ErrorAction SilentlyContinue
if ($uploadExit -ne 0 -or -not $thumb) {
    Write-Output "  FAIL  the upload failed three times: nothing was bound, and the .pfx file is deleted (its one-time password is gone)."
    Write-Output "        lego's own $Domain.crt and $Domain.key remain in $(Join-Path $LegoDir 'certs\certificates')."
    Write-Output "        Read az's words above, put that right, and run the script again for $Domain."
    exit 1
}
$thumb = $thumb.Trim()
"  uploaded, thumbprint $thumb"

Step "Binding"
az webapp config ssl bind --certificate-thumbprint $thumb --ssl-type SNI `
    --name $WebApp --resource-group $ResourceGroup 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) { Write-Output "  FAIL  bind failed"; exit 1 }

Step "Verifying"
Start-Sleep -Seconds 20
try {
    $client = New-Object System.Net.Sockets.TcpClient($Domain, 443)
    $ssl = New-Object System.Net.Security.SslStream($client.GetStream(), $false, { $true })
    $ssl.AuthenticateAsClient($Domain)
    $cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]$ssl.RemoteCertificate
    "  subject : $($cert.Subject)"
    "  issuer  : $($cert.Issuer)"
    "  expires : $($cert.NotAfter)"
    # 683 (O01-11): success means the name serves the certificate uploaded just now (the same
    # thumbprint), not merely one with the right name on it: the old one has the right name too.
    if ($cert.Thumbprint -eq ([string]$thumb).Trim()) {
        "`n  SUCCESS - https://$Domain now serves the new certificate (to $($cert.NotAfter))."
    } else {
        "`n  WARNING - the name does not serve the new certificate yet (served $($cert.Thumbprint), uploaded $thumb); give Azure a minute and re-check."
    }
    $ssl.Dispose(); $client.Dispose()
} catch {
    "  could not read the certificate back: $($_.Exception.Message)"
}

Write-Output ""
Write-Output "REMEMBER: Let's Encrypt certificates last 90 days and this one does NOT auto-renew."
Write-Output "Add $Domain to the `$Domains list in Check-CertExpiry.ps1 so the watchdog covers it."
Write-Output "When its alert names $Domain, renew it by running this script again for $Domain."
