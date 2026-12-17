# Backup and Release Checklist

An internal ops reference, not an agent-facing manual — the actual, currently-followed process for backing up and shipping changes to IPRO Modern. Written to reflect real practice, not an aspirational ideal; gaps are called out explicitly rather than glossed over.

## Backup

### Code and docs (continuous — every commit)
- Every change lands as a commit on `origin/main` (`https://github.com/bmipro/IPRO_Modern.git`). This is the primary, always-current backup: as long as `git status` is clean and the last commit is pushed, code is safe.
- Documentation and decisions are folded into the same commit as the change they describe, not tracked separately:
  - New/changed feature → update the relevant numbered manual in `DOCS/` (see `DOCUMENTATION_STANDARD.md`).
  - Root-caused bug → add an incident entry to `DOCS/09_TROUBLESHOOTING.md`.
  - Roadmap status change or new idea → update `DOCS/IPRO_Project_Status_And_Roadmap.md`.
- **Verify before ending any work session**: `git status` shows a clean tree and the last commit is pushed.

### Snapshot backup (nightly + per milestone)
A dated zip of the exact committed state, kept independent of GitHub as a second copy:
```
git archive --format=zip -o "/c/Users/admin/OneDrive/Codex_Code_Bkup/IPRO_Modern_backup_$(date +%Y%m%d-%H%M%S).zip" HEAD
```
- Uses `git archive`, so it only includes tracked files at `HEAD` — no `bin`/`obj` build output, no local `publish-*-check` scratch folders, no `.git` internals. Typically ~30 MB.
- Lives in `C:\Users\admin\OneDrive\Codex_Code_Bkup\`, matching the existing naming convention (`IPRO_Modern_backup_YYYYMMDD-HHMMSS.zip`) used by every prior backup in that folder.
- Do this at the end of a session and again right after any significant milestone lands (a feature shipped and verified live) — not only at the very end.

**Then a second, local copy** — same archive, different failure mode. OneDrive is one account away from
being unavailable:
```
git archive --format=zip -o "/c/Users/admin/Documents/IPRO_Backups/IPRO_Modern_backup_$(date +%Y%m%d-%H%M%S).zip" HEAD
```
`C:\Users\admin\Documents\IPRO_Backups\` is deliberately **outside** the working tree. A reboot has
already wiped that tree once, so a "local" copy sitting next to the repo would be lost by the same
event it exists to survive. The path was undocumented until 2026-08-08 and no earlier local zip could
be found anywhere on disk, which suggests the step had been silently skipped — hence writing it down.

**Order matters:** reconcile `DOCS/TODO.md` → commit docs → push → OneDrive zip → local zip. The zips
are `git archive HEAD`, so anything uncommitted is simply absent from both.

### Refresh `DOCS/TODO.md` before the snapshot

The open-work list lives in `DOCS/TODO.md` **because that is the only copy that survives anything**.
The assistant's task tracker is tooling state: not a file, not in git, not in any backup here. If it
is lost, everything in it is lost — and this working directory plus the assistant's memory files have
already been wiped once by a reboot.

So before running the snapshot: reconcile `DOCS/TODO.md` against the live task list, mark or delete
what is finished, and commit it. A snapshot of a stale TODO is only marginally better than none —
and a stale "not yet fixed" line actively causes harm, having been re-raised as work on 2026-08-08
weeks after the thing was fixed.

### Database
- The production MySQL server (`ipro-mysql-prod`, resource group `ipro-production`, an Azure Database for MySQL Flexible Server) has **automated backups with 35-day retention** (raised from 7 by the owner on 2026-09-10; confirmed via `az mysql flexible-server show`). The window fills from that date: the earliest restore point was still 2026-09-02 on the day it was raised. Geo-redundant backup is currently **disabled** — the backup only survives a regional Azure outage if that's turned on, which it isn't today. Worth revisiting once real customer data volume justifies the extra cost.
- Point-in-time restore within that 35-day window is available directly through Azure (`az mysql flexible-server restore`). **Rehearsed 2026-09-10** (TODO 473): restore point 22:10 UTC, server Ready after 7 min 14 s, `ipro_crm` present, 27 clients and 2 agents on the copy and on production, the table deployed that afternoon present. Runbook below.

### Runbook: point-in-time restore to a throwaway server

Use this to recover data from any moment in the last 35 days without touching production. Everything here is read-only on production; the copy costs cents per hour and is deleted at the end.

1. **Pick the restore point** in UTC, at least ten minutes in the past and after `backup.earliestRestoreDate`
   (`az mysql flexible-server show -g ipro-production -n ipro-mysql-prod --query backup`).
2. **Restore** (the command returns when the server is Ready; 7 minutes at B1ms with the launch-era data):
   ```
   az mysql flexible-server restore -g ipro-production -n ipro-mysql-rehearsal --source-server ipro-mysql-prod --restore-time 2026-09-10T22:10:00Z
   ```
   The copy keeps the source's admin login and password, SKU and public-access setting. It does **not** copy the firewall rules.
3. **Confirm without a secret**: `az mysql flexible-server db list -g ipro-production -s ipro-mysql-rehearsal --query "[].name" -o tsv` lists `ipro_crm`.
4. **Look at the data** (the owner, with the admin password; the assistant never handles it): add your IP on the copy
   (portal → the server → Networking → Add current client IP → Save), then from a terminal
   ```
   & "C:\Users\admin\ipro-local\mysql-8.0.44-winx64\bin\mysql.exe" -h ipro-mysql-rehearsal.mysql.database.azure.com -u <admin login> -p --ssl-mode=REQUIRED ipro_crm
   ```
   and compare counts (`SELECT COUNT(*) FROM Clients; SELECT COUNT(*) FROM AgentUsers; SELECT MAX(CreatedAt) FROM Clients;`) with production or the Admin figures. Production's own firewall blocks the same client unless a rule is added there; if one is added for a check, remove it afterwards.
5. **Pull what you need.** For one agent's rows: `mysqldump` from the copy with `--where="AgentUserId=<id>"` per table (client-linked tables via `ClientId IN (...)`), then load into production with new ids. The client recycle bin (472) covers the common case, one deleted client, with no restore at all.
6. **Delete the copy** (owner's go): `az mysql flexible-server delete -g ipro-production -n ipro-mysql-rehearsal --yes`, then `az mysql flexible-server list -g ipro-production -o table` shows only `ipro-mysql-prod`.

Total on 2026-09-10: about 35 minutes including the data check.
- **Files** (`iprostorageprod`): blob soft delete and container soft delete (30 days) and blob versioning, all enabled by the owner on 2026-09-10. A file the app deletes can be undeleted in the Azure portal within 30 days.
- **Application level** (472, 2026-09-10): deleting a client moves it to a 30-day recycle bin the agent restores themselves (`ClientRecycleBin`); every other delete in the portal is still immediate. The nightly `client-recycle-bin-purge` job removes expired snapshots and only then their files.
- **Nightly logical dump** (474, 2026-09-11): the `database-dump` job writes a gzipped SQL dump of the whole database (every table's CREATE TABLE and rows; Hangfire's own tables excluded) to the **private** `db-backups` container at 06:15 UTC and removes dumps older than 30 days. It is written in-process (`DatabaseDump`) because Linux App Service has no mysqldump. SuperAdmin → **Backups** lists the files and can take a dump on demand. A file we own, independent of Azure's backups.
- **A dump and a schema change wait for each other** (683 batch 24, TODO 737). Since batch 24 (683, D01-13) the dump reads every table inside one read-only transaction, so the file shows the database as it stood at one moment (`DatabaseDump`, `START TRANSACTION WITH CONSISTENT SNAPSHOT, READ ONLY`). MySQL keeps a metadata lock on each table the dump has already read until the dump ends. A start-up schema change (an `ALTER TABLE` from a release or a restart) on such a table waits for the dump; a start-up repair step that is still waiting after 15 seconds (an index build: up to 120 seconds in all) gives up, is logged, and is made at the next start (`StartupGuard`). The other way round, a table whose structure changes before the dump reaches it makes MySQL refuse the read: that dump fails and the job's retry takes it again. So: no release and no restart while a dump runs (06:15 UTC nightly), and do not press **Run a dump now** on SuperAdmin's Backups page during a release.

### Runbook: restore from a nightly dump

1. Azure portal → `iprostorageprod` → Containers → `db-backups` → download the file you want (they are named `ipro_crm-YYYYMMDD-HHMMSS.sql.gz`, UTC).
2. Unzip it (7-Zip, or `gzip -d`).
3. Create an empty database on a throwaway server (the point-in-time runbook above creates one; or `CREATE DATABASE restore_test CHARACTER SET utf8mb4` on any MySQL 8) and replay it from the folder the file is in. In PowerShell (`<` does not work there; `source` does):
   ```
   & "C:\Users\admin\ipro-local\mysql-8.0.44-winx64\bin\mysql.exe" -h <host> -u <user> -p --ssl-mode=REQUIRED --default-character-set=utf8mb4 restore_test -e "source ipro_crm-20260911-061500.sql"
   ```
   The script disables foreign-key checks while it runs, so table order does not matter. Since 678 (2026-11-25) the
   dump escapes text the way mysqldump does (a NUL or Ctrl-Z in a stored value used to stop the mysql client half
   way); a dump made before that may need `--binary-mode` added. The restore was rehearsed on 2026-11-25 against a
   local MySQL 8.0 with the mysql client, a NUL and a Ctrl-Z included (TODO 678).
4. Query what you need and copy rows into production with new ids, or use the whole database as a rehearsal copy. Never replay a dump into production itself.

## Launch-day domain switch (477)

**DONE 2026-09-20.** All four names answer from `ipro-prod-web` with managed certificates (valid to
20 March 2027, self-renewing), and incoming mail for `@iproadvisers.com` was checked afterwards (the
owner's test message reached both of his mailboxes). The procedure as it was actually run, in the
order that avoids the three traps below, with the commands, the scripts and the day's timeline, is
**`DOCS/DOMAIN_SWITCH_RUNBOOK.md`** -- use that one for any name that already has a site, mail or a
zone somebody else set up. What follows is the plan as written before the day, kept for the
rehearsal notes.

The old public names -- `www.iproaccountants.com`, `iproaccountants.com`, `www.iproadvisers.com`,
`iproadvisers.com` -- resolve today (2026-09-11) to the old site at 66.102.128.65. At launch they
point at the new site. The app answers the iproadvisers.com pair with a permanent redirect to the
platform home; a brand name with a landing path (`iproaccountants.com` -> `/accountants`,
`ipromortgages.com` -> `/mortgage`, live since 2026-09-12) SERVES that page under its own name (484)
and redirects everything else on the name to the platform with the path kept, never the old path. The code is in place
(`PlatformAliasHosts`, first middleware in `IPRO.Web`); it does nothing until `App:AliasHosts` is set.

### Three traps the rehearsal could not show (found on the day, 2026-09-20)

The rehearsal domain was new, at GoDaddy, with no mail and no CAA records. The two real zones are old,
at the legacy web host (cPanel Zone Editor, `ns1/ns2.websiteservername.com`), and carried all three:

1. **Mail follows the bare name.** In both zones `MX 0` pointed at the bare domain and `mail` was a
   CNAME to it, so moving the bare name's A record to Azure would have sent every incoming message for
   `@iproadvisers.com` (support@, billing@, the owner's mailboxes) to a host that does not take mail.
   BEFORE any name moves: make `mail` an **A** record to the old server (66.102.128.65) -- an MX may
   not point at a CNAME -- THEN point `MX 0` at `mail.<domain>`; cPanel -> Email Routing stays "Local
   Mail Exchanger". Done in both zones on 20 September. Anything else that is a CNAME to the bare name
   moves with it (`ftp.iproaccountants.com` was one). The old records live in caches for their TTL
   (4 hours here), so the bare names move some hours AFTER the MX change, or mail can arrive late
   (late, not lost: a sending server retries).
2. **CAA.** Both zones list the certificate authorities allowed to issue for them (the host's AutoSSL
   put them there: Sectigo, Google, GlobalSign, Let's Encrypt). App Service's managed certificates
   come from **DigiCert**, which was not listed, so the certificate orders sat "in progress" and
   never issued -- while the switched names showed visitors a certificate warning. Add
   `CAA 0 issue "digicert.com"` on the bare domain (it covers `www` too) BEFORE switching; check with
   `https://dns.google/resolve?name=<domain>&type=CAA`. With it in place a certificate took about 13
   minutes. (This is also why the managed certificate "never issued" for `app.` in July -- TODO 505.)
3. **The host's nameservers hand out old and new answers side by side for a while** after every save
   (ten to forty-five minutes on the day; the serial number flips between reads). Azure's own DNS check
   refused `www.iproadvisers.com` twice for that reason and accepted it on the third try. Read the
   zone from its own nameservers several times before believing either answer, and give a new or
   changed record a TTL of 300 so a correction takes minutes.

Useful on the day: binding a name needs only its `asuid` TXT record, so all four names were bound and
`App__AliasHosts` set BEFORE any visitor moved, and each name was proved against the app directly with
`curl -k --resolve <name>:443:40.89.19.0 https://<name>/` (the certificate check is skipped for that
one test only; after the certificate is bound, the same command without `-k` is the proof).

Order on the day, owner's actions marked:

1. **Owner, DNS panel:** for each of the four names add the App Service verification record
   `TXT asuid.<name>` = the app's custom-domain verification id (Azure portal → ipro-prod-web →
   Custom domains → the id shown there); in cPanel the Name box takes `asuid` and `asuid.www`, the
   Record box the 64-character id. On `iproadvisers.com` leave the SPF, DKIM and
   `ms-domain-verification` records alone: they carry the ACS email domain. (The MX does NOT: it is
   the owner's own mailboxes at the legacy host -- see trap 1.)
2. **Owner's go, then CLI or portal:** bind the four hostnames to `ipro-prod-web` and create an App
   Service managed certificate for each (portal: Custom domains → Add → managed certificate).
3. **Owner's go, App Service configuration:** `App__AliasHosts` =
   `www.iproadvisers.com,iproadvisers.com,www.iproaccountants.com=/accountants,iproaccountants.com=/accountants`
   on ipro-prod-web (the app restarts once). **The setting already exists since 2026-09-12 with
   `www.ipromortgages.com=/mortgage,ipromortgages.com=/mortgage` (483, the rehearsal on the new
   domain): read it first (`az webapp config appsettings list ... --query "[?name=='App__AliasHosts'].value"`)
   and APPEND the four live names to that value -- setting only the four would drop the mortgage
   entries.** Under Git Bash prefix the command with `MSYS_NO_PATHCONV=1` so the `=/path` parts
   are not rewritten as Windows paths.
4. **Owner, registrar, the moment of the switch:** `www` names → `CNAME ipro-prod-web.azurewebsites.net`;
   apexes → `A` the app's inbound IP (Custom domains page shows it; 40.89.19.0 on 2026-09-11) --
   or an ALIAS/ANAME record to `ipro-prod-web.azurewebsites.net` if the registrar supports one.
5. **Verify, all four names (493):** `curl -sI https://www.iproaccountants.com/` and the apex answer
   `200` with the accountants page (its title in the body; since 484 a brand name serves its landing
   page in place); `curl -sI https://www.iproaccountants.com/Account/Register` answers `301` to the
   same path on the platform; `www.iproadvisers.com` and `iproadvisers.com` answer `200` with the
   HOME page under their own name since 507 (2026-09-21: the entries are written `name=/`; the page's
   canonical tag names `https://www.iproadvisers.com/`), and a deep path on them `301` to the platform --
   before 507 the pair answered `301` with `Location: https://app.iproadvisers.com/`. A name that answers the "Website not published yet" page
   AFTER step 3 is a typo in `App__AliasHosts`, not the in-between state. Mail from
   `@iproadvisers.com` still authenticates (send one to a Gmail address and check "signed-by").
   Confirmed 2026-09-17 and worth keeping true: **HTTPS Only is on** for ipro-prod-web, so a plain
   `http://` visit to a brand name is redirected by the front end before the app sees it (the app's
   own redirect would land on the platform host and lose the brand).

Rollback is the DNS records back to 66.102.128.65; the bindings and the setting can stay.

Rehearsed 2026-09-12 on ipromortgages.com, end to end (483): GoDaddy's authoritative servers showed
the four records within a minute of saving, `hostname add` verified both names at once, each managed
certificate took a few minutes, the alias setting's restart about a minute. Two things worth knowing
on the day: GoDaddy pre-creates a `www` CNAME (edit it, a name takes one CNAME), and between the DNS
change and the alias setting the app answers the name with its "Website not published yet" page,
which is the normal in-between state, not a fault. And the certificate step: `az webapp config ssl create`
printed a JSON traceback and the certificate list showed nothing for a few minutes, yet both
certificate resources HAD been created (a second create then fails as a duplicate). Read the
resource by name (`.../Microsoft.Web/certificates/<hostname>`) until it carries a thumbprint, then
`az webapp config ssl bind --certificate-thumbprint <thumb> --ssl-type SNI`; the front ends pick the
binding up within a minute or two.

## SuperAdmin behind Microsoft Entra sign-in (482)

Since 2026-09-12 the admin site (`ipro-prod-admin`, resource group `ipro-prod-admin_group`,
admin.iproadvisers.com) sits behind App Service Authentication with the Microsoft identity provider.
A browser reaching any page is sent to login.windows.net for the owner's tenant first; the
SuperAdmin username/password login is the second gate. API-style callers get 401.

**What stays open, and why it matters:** `/health` and `/health/version` are excluded from
authentication. The deploy workflow's verify step (`main_ipro-prod-admin.yml`) and the host watch
read `/health/version` anonymously; with the exclusion missing they answer 401 and the deploy is
declared failed. If the admin site ever answers 401 on that path, check the exclusion before
anything else:

```
az webapp auth show -n ipro-prod-admin -g ipro-prod-admin_group --query properties.globalValidation
MSYS_NO_PATHCONV=1 az webapp auth update -n ipro-prod-admin -g ipro-prod-admin_group --excluded-paths "/health,/health/version"
```

The portal's Edit dialog has no field for excluded paths; the CLI takes them as ONE comma-joined
argument, and under Git Bash the `MSYS_NO_PATHCONV=1` prefix is required or `/health` arrives as
`C:/Program Files/Git/health`. The change takes about a minute to apply; no restart needed.

**Who can pass the first gate:** the enterprise application `IPRO SuperAdmin sign-in` has
Assignment required = Yes and only the owner assigned (Microsoft Entra ID -> Enterprise
applications -> the app -> Properties, then Users and groups). Adding a second administrator means
assigning them there AND creating their SuperAdmin login.

**The client secret has an end date** (the date is in the private notes). When it lapses the
Microsoft sign-in stops with an error page. Renew it before then: Microsoft Entra ID -> App registrations ->
`IPRO SuperAdmin sign-in` -> Certificates & secrets -> new client secret, then on the admin site
Authentication -> the Microsoft provider -> Edit -> paste the new secret (it is stored in the
`MICROSOFT_PROVIDER_AUTHENTICATION_SECRET` app setting, never in the repo).

**Lock-out recovery (the owner's own account unavailable):** Authentication -> Edit ->
App Service authentication = Disabled removes the first gate; the SuperAdmin login keeps
protecting the site meanwhile. Re-enable once the account is back.

## Release (shipping a change to production)

Rewritten 2026-12-07 (683, audit 2026-11-26, O02-17 and O01-04). This section used to say "there is no staging
environment, every push to `main` deploys straight to production". That stopped being true on 2026-10-17 (585).

**A push to `main` deploys STAGING only.** Production changes only when the owner starts a release by hand and
approves it. A green run after a push means staging has the commit and nothing more: production still serves
the previous release until the steps below are done.

What a push to `main` starts (`.github/workflows/`):

- `staging.yml` builds the commit and deploys it to the two staging apps (`ipro-staging-web`,
  `ipro-staging-admin`), then waits until each one answers `/health/version` with that commit. Staging has its
  own database and storage, sends email only to test addresses and takes only PayPal sandbox money.
- `tests.yml` ("Tests") runs the whole test suite on GitHub for that commit, in four parts at the same time
  (`ops/Run-TestPart.ps1`); all four must pass. Staging does not wait for it; a production release does.

### The release, step by step

1. **Before the push:** the full test run on the work PC passed, `git status` shows only the intended files, and
   nothing staged could hold a secret. Commit with a message that says why.
2. **Push to `origin/main`, once.** Do not push again while the staging deploy is running.
3. **Staging:** wait for the "Deploy main to STAGING" run to finish, then read the commit staging serves from
   `/health/version` on the staging portal. That full 40-character SHA is the one to release. Check the change
   on staging (a screen, on desktop and phone width, for a UI change).
4. **Tests:** wait until the "Tests" run for that commit has passed on GitHub.
5. **The owner releases the portal:** GitHub -> Actions -> "Build and deploy ASP.Net Core app to Azure Web App -
   ipro-prod-web" -> **Run workflow** -> paste the full SHA. The run refuses the commit unless ALL of these hold:
   - it is a full 40-character SHA;
   - the commit is on `main`;
   - the staging portal is serving exactly that commit at that moment;
   - the commit has a passed "Tests" run on GitHub (a commit from before the Tests workflow existed is let
     through with a warning).

   Then the deploy job waits for **the owner's approval in the "production" environment**. Without the approval
   nothing is deployed.
6. **The owner releases SuperAdmin** the same way with the same SHA: "... - ipro-prod-admin" (its staging check
   reads the staging SuperAdmin app). The two workflows share one queue, so the second waits for the first.
7. **Check both production hosts:** `https://app.iproadvisers.com/health/version` and
   `https://admin.iproadvisers.com/health/version` must both answer the released SHA. Each workflow checks its
   own host before it reports success; reading both by hand is the check that neither run was skipped.
   `/health` only says the app is up, never which build.
8. **If a schema change was involved**, confirm the new container started cleanly; a green run means the new
   build answers, not that every start-up step succeeded:
   ```
   az webapp log download --name ipro-prod-web --resource-group ipro-production --log-file weblogs.zip
   ```
   then check the day's `..._docker.log` for `"Site started."` with no `ContainerTimeout` or crash-loop entries in
   between, and the day's `..._containerStream.log` for an unhandled exception at start-up.
9. **Write it down:** the released SHA, the time and the SHA it replaced (the way back, below) go in the release
   notes the same day. The to-do list and the hand-overs live in the private notes repository (`DOCS/README.md`).

A run that was refused (step 5) is started again with **Run workflow** and the right SHA once the cause is fixed.

**A red "Tests" run or staging build that stops at restore with NU1902, NU1903 or NU1904** (683, O01-07) means a package iPro
uses got a High or Critical security advisory; the code did not change. The advisory list is read at every build, so
the same commit can pass in the morning and stop in the afternoon. Two ways out: (1) pin the fixed version of the
package named in the error in `Directory.Packages.props`, run the tests, push; (2) for an advisory with no fixed
version yet, a single build can be let through with `-p:IproFailOnVulnerablePackage=false` on the work PC
(`dotnet build IPRO.sln -p:IproFailOnVulnerablePackage=false`); on GitHub the same is one line in the workflow or in
`Directory.Build.props`, removed again with the fix. The two production release workflows already build with that
switch off: a commit that passed its "Tests" run is never held back, and a rollback is never blocked, by an advisory
published afterwards.

**Production PayPal is live** (real money since the launch in September 2026). Anything that moves money is tried on staging, never
on production.

### The way back after a bad release (O01-04)

Know this before it is needed. **Starting "Run workflow" with the previous release's SHA is refused while staging
serves the newer commit**: the guard in step 5 asks that staging serve exactly the SHA being released, and after a
bad release staging serves the bad one. The workflows have no switch that skips this check. Two ways satisfy it:

1. **Put staging back on the previous release, then release it** (no new commit):
   1. GitHub -> Actions -> "Deploy main to STAGING" -> open the run that deployed the PREVIOUS release's commit ->
      **Re-run all jobs**. A re-run builds the commit of the original run, so staging serves the previous SHA
      again when it finishes (ten to fifteen minutes). GitHub allows a re-run for 30 days after the run first ran.
   2. Read `/health/version` on the staging portal: it must answer the previous release's full SHA.
   3. The owner runs the portal workflow, then the SuperAdmin workflow, with that SHA, and approves each (steps
      5 and 6). The commit is on `main` and already has its passed "Tests" run, so the other checks hold.
   4. Check `/health/version` on both production hosts (step 7).
2. **Revert on `main`** (always possible, slower): `git revert` the bad commit, push, wait for the staging deploy
   AND a passed "Tests" run of the new commit, then release the new commit's SHA (steps 3 to 7). The "Tests" run is
   the long part.

Limits, said plainly:

- Way 1 had not been rehearsed on this repository when this was written (2026-12-07). The first use is the
  rehearsal; do it once on a quiet day.
- Going back changes the CODE only. A start-up schema change the bad release made stays in the database. Releases
  add columns and tables and do not remove them, so the previous build normally runs on the newer schema; when a
  release says otherwise, its notes name the oldest commit that may still be released. Check that before choosing
  the SHA.
- After the way back, staging and `main` disagree (way 1) until the next push. Fix forward from there.

## Known gaps (honest, not yet addressed)

- **No one-click way back.** The way back above is by hand, takes two approvals, and its first variant is not yet
  rehearsed. The release workflows have no "skip the staging check" input (audit finding O01-04).
- **No automated smoke test after a deploy.** Each workflow checks that the released commit answers
  `/health/version`; nothing opens a page. The browser suite in `e2e/` is run by hand against the host named in
  `IPRO_BASE_URL` (audit finding O01-18).
- **The local test database is MySQL 8.0** while staging and production run 8.4 (audit finding O01-20): a
  difference between the two shows first on staging.
- **Geo-redundant database backup is off** (see Database above).
- ~~**Database point-in-time restore has never actually been tested** in this project~~ Rehearsed 2026-09-10
  (runbook above).
