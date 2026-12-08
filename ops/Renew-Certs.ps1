# Renew-Certs.ps1 -- renew the Let's Encrypt certs and push them to Azure App Service.
#
# RETIRED 2026-09-23 (TODO 505). app.iproadvisers.com and admin.iproadvisers.com carry App Service
# managed certificates since that day, and Azure renews those by itself. Running this script would
# bind a 90-day Let's Encrypt certificate over the self-renewing one.
# 683 (audit 2026-11-26, O01-10): nothing in the script said so, and the desktop alert still sent the
# operator here. It now stops before it requests anything, unless -ReplaceManagedCertificate is
# given (the fallback for the day a managed certificate cannot be issued at all; read
# DOCS/20_CERTIFICATES.md, "When a managed certificate does not renew", first). -Preflight still
# runs without the switch: it changes nothing.
#
# WHAT IT DOES (only with -ReplaceManagedCertificate)
# For each platform name in $Targets that is close to its end it runs New-AgentCert.ps1, which sits
# beside this script: that one asks Let's Encrypt, shows the DNS TXT record to publish, waits, uploads
# the certificate to Azure and binds it, and stops with a clear message if any part fails.
# TODO 738 (18): it used to run two wrapper scripts on this PC (run_app.ps1, run_admin.ps1) that held the
# certificate-file password in plain text, and read the password out of them. It needs neither any
# more: New-AgentCert.ps1 makes a one-time password for each run and forgets it (that script never prints
# or saves it; it is on lego's and az's command line while they run).
#
# WHAT IT STILL NEEDS A HUMAN FOR
# lego is run with --dns manual, so it prints a DNS TXT record that must be published in the DNS
# panel before validation can continue. New-AgentCert.ps1 shows that record and waits.
# See DOCS/20_CERTIFICATES.md.
#
# USAGE
#   powershell -File Renew-Certs.ps1 -Preflight     # check everything without contacting Let's Encrypt
#   powershell -File Renew-Certs.ps1 -ReplaceManagedCertificate -Email certificates@example.com
#   powershell -File Renew-Certs.ps1 -ReplaceManagedCertificate -Email certificates@example.com -Domain app.iproadvisers.com -Force
# -Email is the Let's Encrypt account address (or set IPRO_ACME_EMAIL on this PC once), as in New-AgentCert.ps1.
# -Preflight checks it too, so give it there as well when IPRO_ACME_EMAIL is not set.
#
# TO ADD A DOMAIN: add an entry to $Targets.

param(
    [string]$Domain,
    [int]$WithinDays = 30,
    [switch]$Force,
    [switch]$Preflight,
    [switch]$ReplaceManagedCertificate,
    [string]$Email = $env:IPRO_ACME_EMAIL
)

$ErrorActionPreference = "Continue"
$LegoDir = "C:\Users\admin\lego"

# 683 (O01-10): retired. Without the switch nothing is requested, uploaded or bound.
if (-not $Preflight -and -not $ReplaceManagedCertificate) {
    Write-Output "Renew-Certs.ps1 is RETIRED (2026-09-23): nothing was requested or changed."
    Write-Output ""
    Write-Output "app.iproadvisers.com and admin.iproadvisers.com carry App Service managed certificates,"
    Write-Output "which Azure renews by itself. This script would bind a 90-day Let's Encrypt certificate"
    Write-Output "over the self-renewing one."
    Write-Output ""
    Write-Output "If a certificate is close to its end, check the zone's CAA record (digicert.com must be"
    Write-Output "allowed) and the certificate's binding: DOCS/20_CERTIFICATES.md, 'When a managed"
    Write-Output "certificate does not renew'."
    Write-Output ""
    Write-Output "Only if a managed certificate cannot be issued at all, run it again with"
    Write-Output "-ReplaceManagedCertificate."
    exit 3
}

$Targets = @(
    @{
        Domain        = "app.iproadvisers.com"
        WebApp        = "ipro-prod-web"
        ResourceGroup = "ipro-production"
        # Newsletter image URLs point here. An expiry breaks images in already-delivered mail.
        Critical      = $true
    },
    @{
        Domain        = "admin.iproadvisers.com"
        WebApp        = "ipro-prod-admin"
        ResourceGroup = "ipro-prod-admin_group"
        Critical      = $false
    }
)

function Write-Step { param([string]$Text) Write-Output "`n=== $Text ===" }

function Get-RemainingDays {
    param([string]$HostName)
    $client = $null; $sslStream = $null
    try {
        $client = New-Object System.Net.Sockets.TcpClient
        $c = $client.BeginConnect($HostName, 443, $null, $null)
        if (-not $c.AsyncWaitHandle.WaitOne(10000, $false)) { return $null }
        $client.EndConnect($c)
        $sslStream = New-Object System.Net.Security.SslStream($client.GetStream(), $false, { $true })
        $sslStream.AuthenticateAsClient($HostName)
        $cert = [System.Security.Cryptography.X509Certificates.X509Certificate2]$sslStream.RemoteCertificate
        return [math]::Floor(($cert.NotAfter - (Get-Date)).TotalDays)
    } catch { return $null } finally {
        if ($sslStream) { $sslStream.Dispose() }
        if ($client) { $client.Dispose() }
    }
}

# ---------------------------------------------------------------- preflight

Write-Step "Preflight"
$fail = $false

if (Test-Path (Join-Path $LegoDir "lego.exe")) { Write-Output "  ok    lego.exe present" }
else { Write-Output "  FAIL  lego.exe missing from $LegoDir"; $fail = $true }

$azOk = $false
try {
    $acct = az account show --query "name" -o tsv 2>$null
    if ($LASTEXITCODE -eq 0 -and $acct) { Write-Output "  ok    az CLI signed in ($acct)"; $azOk = $true }
    else { Write-Output "  FAIL  az CLI not signed in -- run: az login"; $fail = $true }
} catch { Write-Output "  FAIL  az CLI not available"; $fail = $true }

$selected = if ($Domain) { $Targets | Where-Object { $_.Domain -eq $Domain } } else { $Targets }
if (-not $selected) { Write-Output "  FAIL  no target matching '$Domain'"; $fail = $true }

# TODO 738 (18): the request, the upload and the bind are New-AgentCert.ps1's work now; it must sit beside
# this script, and it needs the Let's Encrypt account address.
$agentCert = Join-Path $PSScriptRoot "New-AgentCert.ps1"
if (Test-Path $agentCert) { Write-Output "  ok    New-AgentCert.ps1 present beside this script" }
else { Write-Output "  FAIL  New-AgentCert.ps1 missing from $PSScriptRoot (copy it beside this script)"; $fail = $true }

$Email = ([string]$Email).Trim()
if ($Email -match '^[A-Za-z0-9._+-]+@[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)+$') { Write-Output "  ok    Let's Encrypt account address given" }
else { Write-Output "  FAIL  give the Let's Encrypt account address with -Email (or set IPRO_ACME_EMAIL)"; $fail = $true }

foreach ($t in $selected) {
    if ($azOk) {
        $hostnames = az webapp config hostname list --webapp-name $t.WebApp --resource-group $t.ResourceGroup --query "[].name" -o tsv 2>$null
        if ($LASTEXITCODE -eq 0 -and $hostnames -match [regex]::Escape($t.Domain)) {
            Write-Output "  ok    $($t.Domain): bound to $($t.WebApp) in $($t.ResourceGroup)"
        } else {
            Write-Output "  FAIL  $($t.Domain): not found on $($t.WebApp)/$($t.ResourceGroup)"; $fail = $true
        }
    }

    $days = Get-RemainingDays -HostName $t.Domain
    if ($null -ne $days) { Write-Output "  info  $($t.Domain): $days days remaining" }
    else { Write-Output "  warn  $($t.Domain): could not read current certificate" }
}

if ($fail) { Write-Output "`nPreflight FAILED -- fix the above before renewing."; exit 1 }
Write-Output "`nPreflight passed."
if ($Preflight) { exit 0 }

# ---------------------------------------------------------------- renew

foreach ($t in $selected) {
    $days = Get-RemainingDays -HostName $t.Domain
    if (-not $Force -and $null -ne $days -and $days -gt $WithinDays) {
        Write-Step "$($t.Domain): skipping ($days days left, threshold $WithinDays). Use -Force to override."
        continue
    }

    # TODO 738 (18): one child PowerShell per name, so New-AgentCert.ps1's own "exit" ends only itself. What it
    # prints (the TXT record to publish included) goes straight to this window. It makes its own
    # one-time certificate-file password; none is read or passed here.
    Write-Step "$($t.Domain): requesting, uploading and binding (New-AgentCert.ps1)"
    & powershell -NoProfile -ExecutionPolicy Bypass -File $agentCert -Domain $t.Domain -WebApp $t.WebApp -ResourceGroup $t.ResourceGroup -Email $Email
    if ($LASTEXITCODE -ne 0) {
        Write-Output "  FAIL  $($t.Domain): New-AgentCert.ps1 ended with code $LASTEXITCODE -- nothing more was done for this name."
        continue
    }

    $newDays = Get-RemainingDays -HostName $t.Domain
    if ($null -ne $newDays -and $newDays -gt 60) {
        Write-Output "  DONE  $($t.Domain) now has $newDays days remaining."
    } else {
        Write-Output "  warn  $($t.Domain) still reports $newDays days -- binding may need a moment, re-check with Check-CertExpiry.ps1"
    }
}

Write-Step "Finished"
Write-Output "Re-check any time with:  powershell -File $LegoDir\Check-CertExpiry.ps1"
