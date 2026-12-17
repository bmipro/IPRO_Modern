# ops/

Operational scripts that run on the maintenance machine rather than inside either app.

## Important: these are copies, not the live files

The scheduled task and any manual run execute the copies in **`C:\Users\admin\lego\`**, alongside
`lego.exe`, the account key, and the issued certificates -- none of which belong in git.

The copies here exist so the scripts are versioned, reviewable, and covered by the repo backups.
**If you edit one, copy it to the other**, or they will drift and the version you are reading will
not be the version that runs.

```bash
copy C:\Users\admin\lego\Check-CertExpiry.ps1 ops\Check-CertExpiry.ps1
copy C:\Users\admin\lego\Renew-Certs.ps1      ops\Renew-Certs.ps1
copy C:\Users\admin\lego\New-AgentCert.ps1    ops\New-AgentCert.ps1
```

A change to `Check-CertExpiry.ps1`, `Renew-Certs.ps1` or `New-AgentCert.ps1` takes effect only after the file
is copied to the maintenance PC's script folder (`C:\Users\admin\lego\`): until then the PC runs the old one.
The scheduled task "IPRO Certificate Expiry Watch" must exist on that PC, or nothing watches the certificates
from outside; check it in one line: `Get-ScheduledTask -TaskName "IPRO Certificate Expiry Watch" | Get-ScheduledTaskInfo`
(it shows the last and the next run; an error means the task is not there).

No script here contains a secret. TODO 738 (18): each run of `New-AgentCert.ps1` makes its own certificate-file
password, uses it for that run and forgets it; no script or file on the PC holds one. (It used to be read out
of `run_app.ps1` / `run_admin.ps1` in the lego folder, which held it in plain text; neither is needed any more.)

## Contents

| Script | Purpose |
|---|---|
| `Check-CertExpiry.ps1` | Daily TLS expiry watchdog. Run by the "IPRO Certificate Expiry Watch" scheduled task. It only looks; its alert says what to check (the CAA record, the binding), not to renew by hand. |
| `Renew-Certs.ps1` | **RETIRED 2026-09-23.** It renewed the two **platform** certs with Let's Encrypt. Both names carry App Service managed certificates since then, which renew themselves; running it would bind a 90-day certificate over them. It stops at once unless `-ReplaceManagedCertificate` is given (`-Preflight` still runs; it needs `-Email` or `IPRO_ACME_EMAIL` as well, and `New-AgentCert.ps1` beside it); with the switch it runs `New-AgentCert.ps1` for each platform name. See [DOCS/20_CERTIFICATES.md](../DOCS/20_CERTIFICATES.md), "When a managed certificate does not renew". |
| `New-AgentCert.ps1` | Issues a first certificate for **any** custom domain — an agent's, on their own registrar. |
| `Run-TestPart.ps1` | Runs one of the four parts of the test suite on GitHub (`.github/workflows/tests.yml`). Not for the PC. |
| `domain-switch/` | Git Bash helpers for moving an existing public name onto the platform: `dns-check.sh` (read-only: mail on the bare name, the `asuid` records, CAA, a lagging DNS host), `cert-order.sh` and `cert-wait.sh` (managed certificates; they change production, so the owner's go first). Unlike the scripts above these are the live files, run from the repo. The procedure is [DOCS/DOMAIN_SWITCH_RUNBOOK.md](../DOCS/DOMAIN_SWITCH_RUNBOOK.md). |
| `sql/` | Read-only SELECTs the owner runs on production himself (Azure Cloud Shell). `certificate-name-collisions.sql` (591) lists domain names that share an old certificate name in Azure; no rows back is the good answer. |
| `share-cards/` | `make_share_cards.py` (Python with Pillow) draws the three 1200x627 social share cards in `src/IPRO.Web/wwwroot/images/share/` from the logo, the brand colours and each page's own headline. Run it from the repo; the designer can instead replace the three PNGs under the same names. |

### When an agent binds a custom domain: do nothing

Agent domains are fully automatic. The agent adds one CNAME, the domain check binds the hostname and
requests an Azure App Service Managed Certificate, and that certificate issues within minutes, binds
itself, and **renews itself thereafter**. Proven on two advisers' domains (July 2026) and a third, say
`www.example.test` (August 2026).

`New-AgentCert.ps1` is a **fallback for when that genuinely fails**, not the standard path. Reach for it
only after the 3-hour alert from `DomainAutomationJob` fires, and only after checking that the managed
certificate does not already exist:

```
az webapp config ssl list -g <rg> --query "[?contains(hostNames, 'www.their-domain.ca')].{name:name, thumbprint:thumbprint}" -o table
```

It finds the managed certificate by the address it was made for, under either of its names (since 591 a new
one is `managed--www-their-domain-ca-<16 letters and digits>`; an older one `managed-www-their-domain-ca`).
If that returns a thumbprint, **bind it — do not issue a new certificate.**

> On 2026-08-06 this check was skipped. A managed certificate for `www.example.test` was issuing normally;
> a Let's Encrypt certificate was issued by hand and bound over the top, replacing a self-renewing
> certificate with a 90-day manual chore. It was rebound to the managed certificate the same day.

If you do use it: give the Let's Encrypt account address with `-Email` (a role address, never a personal
one; or set `IPRO_ACME_EMAIL` on the PC), and give `-Domain` as the whole bound name (`www.their-domain.ca`,
not `their-domain.ca`). The script refuses a name that is not bound as typed, and it no longer uploads a
certificate file left by an earlier run. It deletes the `.pfx` file once the upload has been tried: nobody
knows that file's one-time password afterwards, and Azure holds the certificate.

The Let's Encrypt certificate does not auto-renew, so add the domain to `$Domains` in
`Check-CertExpiry.ps1` *and* `DefaultDomains` in `src/IPRO.Scheduler/CertificateExpiryJob.cs`.
When the watchdog's alert names it, renew it by running `New-AgentCert.ps1` again for that name
(the alert says so; its CAA and binding checks are for the two platform names).

Full context, including why certificate expiry now breaks newsletter images retroactively, is in
[DOCS/20_CERTIFICATES.md](../DOCS/20_CERTIFICATES.md).
