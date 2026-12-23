# Operations runbook

For the person who installs, runs and restores the Release Management app. Everything here is taken from the code and configuration as built; where a step has **not** been exercised on a real server yet it says so (see "Verified and not verified" at the end).

## 1. What runs, and what must be kept

One process: `ReleaseMgmt.Api`. It serves the API, the SignalR hub (`/hub/trains`) and the built React app (from `wwwroot`) on one port. There are background services inside it: backups, the notification scheduler, the sync poller and watchdog, the export worker (if present in your build), the session-state janitor and the server-clock broadcaster. There is nothing else to deploy: no database server, no message queue.

**State lives in files. All of these must be backed up, and the last four are NOT covered by the automatic database backup:**

| What | Default location | Config key | Covered by automatic backup? |
|---|---|---|---|
| SQLite database (WAL mode) | `data/releasemgmt.db` | `Db:Path` | Yes (every 15 minutes) |
| Backups | `data/backups/` | `Backup:Directory` | (they are the backups: copy them off the machine) |
| **Data Protection key ring** | `keys/` beside the database | `DataProtection:KeysDirectory` | **No** |
| **Connector credentials**, the webhook address key `webhook-url.hmackey` and the outbound webhooks' signing secrets `outbound-webhooks/` and the Slack app's bot token and signing secret `slack/` (REOS-173, `docs/SLACK.md`) (all encrypted with the key ring) | `secrets/` beside the database | `Sync:Credentials:Directory` | **No** |
| **Key-ring certificate** (PKCS#12), if you use one (section 4) | your choice, outside the app and data directories | `DataProtection:Certificate:Path` | **No** |
| **Evidence attachments** | `data/attachments/` | `Attachments:Directory` | **No** |
| **Generated exports** (evidence packs, reports; each file deleted 365 days after it was made, D35) | `data/exports/` | `Exports:Directory` | **No** |
| Logs | `logs/releasemgmt-YYYYMMDD.log` | `Logging:File` | No (diagnostic only) |

Why the key ring matters: connector credentials and webhook addresses are stored encrypted with keys from the key ring (webhook addresses in the database itself, D36). A database restored **without** the key ring works, but every stored connector credential and webhook address becomes unreadable and must be re-entered (the sync poller raises an authentication alert; a webhook delivery fails with "remove the destination and add it again"). The key ring and the `secrets/` directory are useless without each other, and must be kept away from the database backups' storage account if you want the encryption to mean anything. Since 2026-09-30 the key ring is itself encrypted at rest (D37, section 4): with a certificate, the ring is useless without the certificate's private key, which is a third thing to keep, separately.

## 2. Prerequisites

| | Needed to run | Needed to build |
|---|---|---|
| .NET 10 **ASP.NET Core runtime** | yes | (SDK: yes) |
| Node 22 | no | yes (builds the web app) |
| Python 3.9+ | no | only for `start.py` and the reference tests |

Time: keep the server clock correct (NTP). Every timestamp is UTC; the screens show times in `Display:TimeZone` (default `America/Chicago`, an IANA id; on Windows .NET maps it).

Installing the runtime (the server needs only the ASP.NET Core runtime, x64 or arm64; the build machine needs the SDK and Node). These are the vendors' standard commands; they have not been run on your servers (section 12):

| Server | Install | Check |
|---|---|---|
| Windows Server 2019 or later | `winget install Microsoft.DotNet.AspNetCore.10`, or the "ASP.NET Core Runtime 10.0" installer from https://dotnet.microsoft.com/download/dotnet/10.0 (the Hosting Bundle is only needed behind IIS) | `dotnet --list-runtimes` lists `Microsoft.AspNetCore.App 10.0.x` |
| Ubuntu / Debian | `sudo apt-get install -y aspnetcore-runtime-10.0 fonts-dejavu-core` (Ubuntu's own feed, or Microsoft's package feed on releases that lack it) | same |
| RHEL / Rocky / Alma | `sudo dnf install -y aspnetcore-runtime-10.0 dejavu-sans-mono-fonts` | same |
| macOS 13 or later | the "ASP.NET Core Runtime 10.0" `.pkg` installer (Arm64 for Apple silicon) from the same page; it installs `/usr/local/share/dotnet/dotnet` | same |

Fonts: PDFs use the operating system's fonts (Q-050b). Windows and macOS have the monospace fonts the exports look for; a minimal Linux server may have none, which is why the commands above add DejaVu Sans Mono. Without it, hashes and times in the PDFs print in the body font (still correct, less legible).

## 3. Build and publish

From a clean checkout of `main`:

```
cd src/ReleaseMgmt.Web && npm ci && npm run build      # writes the app into src/ReleaseMgmt.Api/wwwroot
cd ../..
dotnet publish src/ReleaseMgmt.Api -c Release -o publish
```

`publish/` is the deployable: copy it to the server (for example `C:\ReleaseMgmt\app`, `/opt/releasemgmt/app`, `/usr/local/releasemgmt/app`). Keep **data outside the app directory** so an upgrade never touches it (next section).

## 4. Configuration

Configuration comes from, in order of precedence: environment variables, `appsettings.Production.json` next to the app, `appsettings.json`. Environment variables use `__` for `:` (`Db__Path`, `Auth__Oidc__ClientSecret`).

**Secrets never go in `appsettings*.json` in git.** Supply `Auth:Oidc:ClientSecret` from an environment variable or the OS secret store. Connector credentials are entered in the app (Connectors screen) and stored encrypted, never in configuration.

Where the non-secret settings live: the publish output contains `appsettings.json` and `appsettings.Development.json` only, and an upgrade replaces the whole app directory (section 8). Do not edit the shipped `appsettings.json`. Put your settings either in the service's environment (section 5) or in an `appsettings.Production.json` whose master copy you keep **outside** the app directory (`/etc/releasemgmt/`, `C:\ReleaseMgmt\config\`) and copy into the app directory at every upgrade. Use the JSON file for `Auth:RoleMap` when a group name or id contains a character other than letters, digits and `_` (an Entra ID group object id has `-`): systemd ignores environment variable names like that, so the mapping would silently be missing and those people would be refused at sign-in.

Minimum for production:

| Key | Purpose |
|---|---|
| `ASPNETCORE_ENVIRONMENT=Production` | disables the development-only login and dev endpoints |
| `ASPNETCORE_URLS` | listen address, e.g. `http://127.0.0.1:6080` behind a reverse proxy |
| `Db:Path` | absolute path to the database file |
| `DataProtection:KeysDirectory`, `Sync:Credentials:Directory` | absolute paths, on the same volume you back up |
| `Backup:Directory`, `Attachments:Directory`, `Exports:Directory` | absolute paths |
| `Auth:Oidc:Authority`, `Auth:Oidc:ClientId`, `Auth:Oidc:ClientSecret` | organisational sign-in (OpenID Connect, authorization-code flow; the identity provider must return an `email` claim) |
| `Auth:RoleMap` | maps identity-provider groups or roles to the app roles `Viewer`, `RTE`, `ReleaseManager`, `GovernanceOfficer`. Only mapped values count: an IdP role named like an app role needs its own entry (`Auth:RoleMap:ReleaseManager=ReleaseManager`) |
| `Auth:DefaultRole` | empty (default): an identity in no mapped group or role is refused at sign-in. `Viewer`: such identities may sign in read-only (with Entra ID's default "assignment required: no", that is every member and guest of the tenant) |
| `Auth:PasswordResetUrl` | optional; absolute `https` URL of the identity provider's self-service reset page |
| `Display:TimeZone` | IANA zone shown beside UTC on screens, PDFs and messages, and used for business days |
| `Release:OnDemandOffsetDays` | calendar days (0 to 90, default 7) from a release's Standard date to the date an On-Demand client is offered on a CERT or Production release (D47, REOS-119, provisional: Q-119a). It applies to offered dates made after a change; dates already offered keep theirs and move with the release. Not a whole number from 0 to 90: the app refuses to start and names the key |
| `Analytics:FiscalYearStartMonth` | the month (1 to 12, default 1) a fiscal year starts in, for the quarters of the VP and Director analytics (REOS-121, provisional: Q-121a). 1 means calendar quarters, labelled `2026-Q3`; any other month labels them `FY2027-Q1` (the fiscal year is named for the year it ends in). Not a whole number from 1 to 12: the app refuses to start and names the key |
| `App:PublicBaseUrl` | optional (D52, REOS-139): the address people open the app at, e.g. `https://releaseos.example.com` (http or https, no user name or password, no query, no fragment; a path prefix is kept). Notifications, team webhooks and communications then end with a link back into the app. **Unset: no link is added** (the host name is never guessed). A malformed value stops the start, naming the key |
| `Workspace:DefaultName`, `Workspace:Region` | optional (REOS-104, Q-090e): the name (up to 100 characters) and region label (up to 60) of the default workspace, which holds every row from before workspaces. Set: applied at start and audited; unset: the stored value stays ("Default", no region, on a new database) |
| `Pdf:QuestPdfLicense` | **required for every PDF and the evidence pack** (OI-2, Q-050b): `Community`, `Professional` or `Enterprise`, whichever QuestPDF licence your organisation qualifies for (Community: under USD 1M annual revenue and not a public or government body; D17). There is no default. While it is unset, "Export" answers 422 `ExportLicence` naming this key and no pack can be generated, so set it before the pilot |
| `AllowedHosts` | **required outside Development.** The host name(s) users type, e.g. `releases.example.com` (`;`-separated; `*.example.com` is allowed). Any other `Host` header is answered 400, so a DNS-rebinding page cannot reach the app under its own name (SEC-E1). Nothing is shipped for it: while it is unset, empty or `*` the app **refuses to start** and logs `AllowedHosts is empty` / `AllowedHosts is "*"` (REOS-68, Q-SEC-E1). Development allows loopback names only (`appsettings.Development.json`) and is not checked |
| **Key ring protection** (D37, REOS-74) | required outside Development, or the app refuses to start and names these keys. **Linux / macOS:** `DataProtection:Certificate:Path` (a PKCS#12 file with an RSA key, readable only by the service account) and `DataProtection:Certificate:Password` **from the environment** (`DataProtection__Certificate__Password` in the service's environment file, or the OS secret store; a password found in an `appsettings*.json` file stops the start), or `DataProtection:Certificate:Thumbprint` (a certificate with its private key in the service account's CurrentUser `My` store, or LocalMachine `My`). **Windows:** nothing to set: DPAPI with the service account's **user** scope is used (only that account on that machine can read the keys); set a certificate as above instead if you need to restore onto another machine (recommended, see section 7), or `DataProtection:Dpapi:Scope=Machine` if several accounts must run the app. A pilot that accepts plain keys may set `DataProtection:AllowUnprotectedKeys=true`: the app then logs a Warning at every start |
| `Sync:AllowedHosts` | connector hosts (D38, REOS-75). Unset outside Development = `*.atlassian.net, *.service-now.com` on port 443 only. Setting it **replaces** that list: on-prem Jira Data Center or a ServiceNow custom domain must be listed (`jira.example.com:8443` for a port other than 443; `*.example.com` for subdomains). `*` alone allows any public host and port. Saving a connector on another host answers "not on the allowed list (Sync:AllowedHosts ...)" |
| `Sync:Nat64Prefixes` | only on an IPv6-only network whose NAT64 uses its own prefix (D40, REOS-77): the /96 prefix(es), e.g. `2001:db8:64::/96`, so addresses behind it are judged by the IPv4 they reach (connectors and webhooks). A malformed value stops the start, naming the key |
| `Proxy:KnownProxies`, `Proxy:KnownNetworks` | only when the TLS-terminating reverse proxy is **not** on the same host: its address(es), or CIDR network(s). A proxy on the same host (loopback) is trusted by default. Without this the app judges the proxy's address and scheme instead of the client's (SEC-E5) |
| `Ingest:RequestsPerSecond`, `Ingest:Burst`, `Ingest:FailedKeysPerMinute`, `Ingest:RejectionAuditsPerMinute` | the deployment ingest API's limits (REOS-110, section 14): calls per second and burst per key (defaults 100 and 200), refused keys per address per minute (30) and how many of them are audited (10) |
| `PublicApi:TokenRequestsPerSecond`, `PublicApi:TokenBurst`, `PublicApi:WorkspaceRequestsPerSecond`, `PublicApi:WorkspaceBurst`, `PublicApi:IdempotencyHours`, `PublicApi:DefaultPageSize`, `PublicApi:MaxPageSize` | the public API's limits and conventions (REOS-161 to 163, `docs/API_VERSIONING.md`): requests per second and burst per API token (20, 40) and per workspace (100, 200), how long an `Idempotency-Key` is kept (24 hours), and the page sizes of lists (50, at most 200). The buckets are in memory, so a restart refills them. Refused tokens share `Ingest:FailedKeysPerMinute` and `Ingest:RejectionAuditsPerMinute` |

Other keys, with their defaults, are listed by the code that reads them. Security limits added by the 2026-09-30 scan ([SECURITY_SCAN.md](SECURITY_SCAN.md)): `Limits:MaxRequestBodyBytes` (1 MiB; uploads keep their own caps), `Imports:MaxColumns` (200), `Imports:MaxOpenPreviewsPerUser` (5), `Exports:MaxOpenJobsPerUser` (10), `Exports:RetentionDays` (365, D35: a generated file is deleted that many days after it was made; its record and hash stay and its download answers 410), `Freeze:OverrideRequiresRequest` (true). Also: `Api:RequireIfMatch` (true), `Attachments:MaxBytes` (50 MB), `Audit:CsvMaxRows` (50,000), `Realtime:ServerTimeSeconds` (10), `Notifications:ScanSeconds` (30), `Notifications:Webhooks:*`, `Comms:Webhooks:*` (timeout 10 s), `Sync:PollSeconds` (300), `Sync:WindowPollSeconds` (60), `Sync:TimeoutSeconds`, `Sync:WatchdogSeconds`, `Sync:StaleAfterMinutes`, `Sync:AllowedHosts`, `Sync:AllowPrivateTargets` (false), `Connectors:{Jira|ServiceNow}:BaseUrl`, `Ics:MaxFailuresPerMinute` (60), `Seed:Demo` (false outside Development), `Auth:Session:IdleMinutes` (60), `Auth:Session:AbsoluteHours` (12, from sign-in), `Auth:SessionRecheckSeconds` (10), `Auth:Cookie:RequireHttps` (true outside Development: the session cookie is `__Host-releasemgmt.auth`, `Secure`, so browsers must reach the app over HTTPS), `Auth:DevLogin:Enabled` (Development only; default on unless `Auth:Oidc:Authority` is set). **Do not set `Seed:Demo=true` in production**: it inserts demonstration trains. **Never run a pilot or production host in Development** (`python start.py` defaults to it): Development maps an anonymous "sign in as any role" endpoint for callers on the same machine.

The first start creates the database, applies the migrations and seeds reference data. Outbound connections to Jira Cloud and ServiceNow, and to webhook destinations, are HTTPS only and refuse private addresses unless you explicitly allow them; the poller and webhook senders do not use an HTTP proxy.

## 5. Running it as a service

The app does not host itself as a Windows service or a systemd unit; run the published `ReleaseMgmt.Api` under a service manager. The commands below are standard for each platform; they have not been exercised on real servers yet (section 12).

**Linux (systemd).** Once, as root: a system account, the directories (app and data apart, so an upgrade never touches the data), then the environment file and the unit.

```
sudo useradd --system --home-dir /var/lib/releasemgmt --shell /usr/sbin/nologin releasemgmt
sudo install -d -o root -g root -m 755 /opt/releasemgmt /opt/releasemgmt/app          # copy publish/ here (section 3)
sudo install -d -o releasemgmt -g releasemgmt -m 750 /var/lib/releasemgmt /var/lib/releasemgmt/backups \
     /var/lib/releasemgmt/attachments /var/lib/releasemgmt/exports /var/log/releasemgmt
sudo install -d -o releasemgmt -g releasemgmt -m 700 /var/lib/releasemgmt/keys /var/lib/releasemgmt/secrets
sudo install -d -o root -g releasemgmt -m 750 /etc/releasemgmt                   # configuration: the service reads it, never writes it
```

`/etc/releasemgmt/env` (owned by root, mode 600; systemd reads it before dropping to the service account):

```
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_URLS=http://127.0.0.1:6080
AllowedHosts=releases.example.com
Db__Path=/var/lib/releasemgmt/releasemgmt.db
Backup__Directory=/var/lib/releasemgmt/backups
DataProtection__KeysDirectory=/var/lib/releasemgmt/keys
Sync__Credentials__Directory=/var/lib/releasemgmt/secrets
Attachments__Directory=/var/lib/releasemgmt/attachments
Exports__Directory=/var/lib/releasemgmt/exports
Logging__File=/var/log/releasemgmt/releasemgmt-.log
Display__TimeZone=America/Chicago
Pdf__QuestPdfLicense=Community
Auth__Oidc__Authority=https://login.microsoftonline.com/<tenant-id>/v2.0
Auth__Oidc__ClientId=<client-id>
Auth__Oidc__ClientSecret=<client-secret>
DataProtection__Certificate__Path=/etc/releasemgmt/keyring.pfx
DataProtection__Certificate__Password=<the PFX password>
```

`Auth:RoleMap` goes in `/etc/releasemgmt/appsettings.Production.json`, copied into the app directory (section 4), for example `{"Auth":{"RoleMap":{"<RTE group id>":"RTE","<Release Managers group id>":"ReleaseManager","<Governance group id>":"GovernanceOfficer","<Viewers group id>":"Viewer"}}}`.

`/etc/systemd/system/releasemgmt.service`:

```
[Unit]
Description=Release Management
After=network-online.target

[Service]
WorkingDirectory=/opt/releasemgmt/app
ExecStart=/usr/bin/dotnet /opt/releasemgmt/app/ReleaseMgmt.Api.dll
Restart=on-failure
User=releasemgmt
EnvironmentFile=/etc/releasemgmt/env

[Install]
WantedBy=multi-user.target
```

Create the key-ring certificate (below) before the first start, then `sudo systemctl daemon-reload && sudo systemctl enable --now releasemgmt`, and follow the log with `journalctl -u releasemgmt -f` (startup refusals, such as a missing `AllowedHosts`, are printed there). The `releasemgmt` user must own the data directories and nobody else should read `keys/` and `secrets/` (mode 700).

Key-ring certificate on Linux or macOS (once, before the first start; D37). A self-signed certificate is enough, it is only used to encrypt the keys:

```
sudo openssl req -x509 -newkey rsa:3072 -sha256 -days 3650 -nodes -subj "/CN=ReleaseMgmt key ring" \
     -keyout /etc/releasemgmt/keyring.key -out /etc/releasemgmt/keyring.crt
sudo openssl pkcs12 -export -inkey /etc/releasemgmt/keyring.key -in /etc/releasemgmt/keyring.crt \
     -out /etc/releasemgmt/keyring.pfx            # prompts for the export password
sudo shred -u /etc/releasemgmt/keyring.key
sudo chown root:releasemgmt /etc/releasemgmt/keyring.pfx; sudo chmod 640 /etc/releasemgmt/keyring.pfx   # the service reads it
```

then in the environment file (owned by root, mode 600): `DataProtection__Certificate__Path=/etc/releasemgmt/keyring.pfx` and `DataProtection__Certificate__Password=<the password>`. Copy `keyring.pfx` and its password to the place you keep recovery secrets (not next to the `keys/` backup). The first start logs `Data Protection key ring protection: certificate CN=ReleaseMgmt key ring (...)`; keys written before this step stay readable, every new key is encrypted.

**Windows Server** - use a service wrapper (WinSW or NSSM) around `dotnet.exe ReleaseMgmt.Api.dll` (or `ReleaseMgmt.Api.exe`), set the environment variables in the wrapper's configuration, run it as a dedicated service account, and restrict the data directories' ACLs to that account and administrators. The key ring is encrypted with DPAPI for that service account (D37): the account needs a loaded user profile (WinSW and NSSM services running as a real account have one; a virtual or managed service account also works). If you want to be able to restore onto another machine, import a key-ring certificate (with private key) into the service account's `Cert:\CurrentUser\My` store and set `DataProtection:Certificate:Thumbprint` instead; export it (with its private key, password protected) to your recovery-secrets store.

In an elevated PowerShell, once (the account `CORP\svc-releasemgmt` and the drive letters are examples):

```
New-Item -ItemType Directory C:\ReleaseMgmt\app, C:\ReleaseMgmt\config, D:\ReleaseMgmt\data\backups, D:\ReleaseMgmt\data\keys, `
  D:\ReleaseMgmt\data\secrets, D:\ReleaseMgmt\data\attachments, D:\ReleaseMgmt\data\exports, D:\ReleaseMgmt\logs
icacls D:\ReleaseMgmt /inheritance:r /grant:r "CORP\svc-releasemgmt:(OI)(CI)M" "Administrators:(OI)(CI)F" "SYSTEM:(OI)(CI)F"
icacls C:\ReleaseMgmt\config /inheritance:r /grant:r "CORP\svc-releasemgmt:(OI)(CI)RX" "Administrators:(OI)(CI)F" "SYSTEM:(OI)(CI)F"
```

Copy `publish\` into `C:\ReleaseMgmt\app`, and WinSW (`WinSW-x64.exe`, renamed `releasemgmt.exe`) with this `releasemgmt.xml` beside it in `C:\ReleaseMgmt\config` (the file holds the OIDC client secret, so the ACL above, Administrators and the service account only, is what protects it):

```
<service>
  <id>releasemgmt</id>
  <name>Release Management</name>
  <description>Release Management app (ReleaseMgmt.Api)</description>
  <executable>C:\Program Files\dotnet\dotnet.exe</executable>
  <arguments>C:\ReleaseMgmt\app\ReleaseMgmt.Api.dll</arguments>
  <workingdirectory>C:\ReleaseMgmt\app</workingdirectory>
  <startmode>Automatic</startmode>
  <onfailure action="restart" delay="10 sec"/>
  <env name="ASPNETCORE_ENVIRONMENT" value="Production"/>
  <env name="ASPNETCORE_URLS" value="http://127.0.0.1:6080"/>
  <env name="AllowedHosts" value="releases.example.com"/>
  <env name="Db__Path" value="D:\ReleaseMgmt\data\releasemgmt.db"/>
  <env name="Backup__Directory" value="D:\ReleaseMgmt\data\backups"/>
  <env name="DataProtection__KeysDirectory" value="D:\ReleaseMgmt\data\keys"/>
  <env name="Sync__Credentials__Directory" value="D:\ReleaseMgmt\data\secrets"/>
  <env name="Attachments__Directory" value="D:\ReleaseMgmt\data\attachments"/>
  <env name="Exports__Directory" value="D:\ReleaseMgmt\data\exports"/>
  <env name="Logging__File" value="D:\ReleaseMgmt\logs\releasemgmt-.log"/>
  <env name="Display__TimeZone" value="America/Chicago"/>
  <env name="Pdf__QuestPdfLicense" value="Community"/>
  <env name="Auth__Oidc__Authority" value="https://login.microsoftonline.com/&lt;tenant-id&gt;/v2.0"/>
  <env name="Auth__Oidc__ClientId" value="&lt;client-id&gt;"/>
  <env name="Auth__Oidc__ClientSecret" value="&lt;client-secret&gt;"/>
  <logpath>D:\ReleaseMgmt\logs</logpath>
  <log mode="roll-by-size"/>
</service>
```

Then `C:\ReleaseMgmt\config\releasemgmt.exe install`, set the log-on account (Services console, Log On tab, `CORP\svc-releasemgmt`; Windows grants it "Log on as a service"), and `Start-Service releasemgmt`. Put `Auth:RoleMap` in `C:\ReleaseMgmt\config\appsettings.Production.json` and copy it into `C:\ReleaseMgmt\app` (section 4). The wrapper writes its own log and the app's console output to `D:\ReleaseMgmt\logs` too (`<logpath>`; the service account cannot write to the config folder): look there first when the service will not start.

**macOS** - a `launchd` daemon. Developers on a laptop can use `python start.py` instead (see the README); that is not a production mode. Create a dedicated standard account with no login shell for the service (`_releasemgmt` below; use your Mac administrator's usual method for service accounts), the directories as on Linux under `/usr/local/releasemgmt/` (app) and `/Library/Application Support/ReleaseMgmt/` (data, owned by `_releasemgmt`, `keys` and `secrets` mode 700), and the key-ring certificate with the same `openssl` commands as on Linux, written to `/Library/Application Support/ReleaseMgmt/keyring.pfx` (owner root, group of `_releasemgmt`, mode 640). Then `/Library/LaunchDaemons/com.example.releasemgmt.plist`:

```
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>Label</key><string>com.example.releasemgmt</string>
  <key>ProgramArguments</key>
  <array><string>/usr/local/share/dotnet/dotnet</string><string>/usr/local/releasemgmt/app/ReleaseMgmt.Api.dll</string></array>
  <key>WorkingDirectory</key><string>/usr/local/releasemgmt/app</string>
  <key>UserName</key><string>_releasemgmt</string>
  <key>RunAtLoad</key><true/>
  <key>KeepAlive</key><dict><key>SuccessfulExit</key><false/></dict>
  <key>StandardErrorPath</key><string>/Library/Application Support/ReleaseMgmt/logs/stderr.log</string>
  <key>EnvironmentVariables</key>
  <dict>
    <key>ASPNETCORE_ENVIRONMENT</key><string>Production</string>
    <key>ASPNETCORE_URLS</key><string>http://127.0.0.1:6080</string>
    <key>AllowedHosts</key><string>releases.example.com</string>
    <key>Db__Path</key><string>/Library/Application Support/ReleaseMgmt/releasemgmt.db</string>
    <key>Backup__Directory</key><string>/Library/Application Support/ReleaseMgmt/backups</string>
    <key>DataProtection__KeysDirectory</key><string>/Library/Application Support/ReleaseMgmt/keys</string>
    <key>Sync__Credentials__Directory</key><string>/Library/Application Support/ReleaseMgmt/secrets</string>
    <key>Attachments__Directory</key><string>/Library/Application Support/ReleaseMgmt/attachments</string>
    <key>Exports__Directory</key><string>/Library/Application Support/ReleaseMgmt/exports</string>
    <key>Logging__File</key><string>/Library/Application Support/ReleaseMgmt/logs/releasemgmt-.log</string>
    <key>Display__TimeZone</key><string>America/Chicago</string>
    <key>Pdf__QuestPdfLicense</key><string>Community</string>
    <key>Auth__Oidc__Authority</key><string>https://login.microsoftonline.com/&lt;tenant-id&gt;/v2.0</string>
    <key>Auth__Oidc__ClientId</key><string>&lt;client-id&gt;</string>
    <key>Auth__Oidc__ClientSecret</key><string>&lt;client-secret&gt;</string>
    <key>DataProtection__Certificate__Path</key><string>/Library/Application Support/ReleaseMgmt/keyring.pfx</string>
    <key>DataProtection__Certificate__Password</key><string>&lt;the PFX password&gt;</string>
  </dict>
</dict>
</plist>
```

The plist holds secrets: `sudo chown root:wheel` it and `sudo chmod 600` it. Start with `sudo launchctl bootstrap system /Library/LaunchDaemons/com.example.releasemgmt.plist`, restart with `sudo launchctl kickstart -k system/com.example.releasemgmt`, stop with `sudo launchctl bootout system/com.example.releasemgmt`. `KeepAlive` restarts the app when it exits with an error, as `Restart=on-failure` does on Linux.

**Reverse proxy and TLS.** Terminate HTTPS at a reverse proxy (or configure a Kestrel certificate). The proxy must pass WebSocket upgrades for `/hub/trains`. **The proxy must not log request paths under `/api/v1/ics/`**: calendar feed tokens are carried in that path. The app itself keeps them out of its own logs.

**Health.** `GET /healthz` is anonymous and returns 200 `{status:"Healthy", db:"ok", backup:<last success time>, poller:{...}, watchdog:{...}}` or 503. `poller` and `watchdog` each give `state` (`disabled` when `Sync:Enabled=false`, `running`, or `stalled`), `lastCycleUtc` (the last pass of its timer loop) and `stalledAfterSeconds` (3 of its intervals: 900 s for the poller, 180 s for the watchdog). It is **503 when the database check fails or an enabled loop has stalled** (REOS-69, Q-069); restart the service and look for "loop ended" errors in the log. Point your monitor at it, and alert if `backup` is older than about 30 minutes.

## 6. Backups

Automatic: the app takes a consistent online backup of the database every **15 minutes** into `Backup:Directory`; the first backup of each UTC day is kept as a **nightly** for 30 days, the others for 2 days. A failed backup raises an alert (source `Backup`, kind `BackupFailed`) visible on the Sync health screen and in the inbox.

What you must add:

1. Copy `Backup:Directory` off the machine at least daily (a scheduled job to object storage or another host).
2. Back up `keys/`, `secrets/`, `attachments/` and `exports/` **as well**, at least daily, and whenever the key ring changes. Keep the key-ring backup and the database backup in separately access-controlled locations; the pair recovers everything, either alone does not. With a key-ring certificate (D37) the `keys/` copy is encrypted; keep the certificate (PFX and password) in a third place, your recovery-secrets store. With Windows DPAPI the `keys/` copy can only be read by the same account on the same machine: it is no use for a restore onto new hardware (section 7).
3. Test a restore (section 7) before relying on any of this and after any change to the paths.

Exports older than `Exports:RetentionDays` (365) are deleted by the app (D35); a file backup of `exports/` keeps them only as long as your backup retention does.

## 7. Restore

Assume the machine is lost. On a replacement host with the app installed and configured (same `Db:Path` etc.):

1. **Stop** the service.
2. Restore the **key ring** (`keys/`) and the **connector credentials** (`secrets/`, which also holds the webhook address key) from their backup, then `attachments/` and `exports/`. The key ring is encrypted (D37): configure the **same certificate** (`DataProtection:Certificate:Path` + password, or import it and set `DataProtection:Certificate:Thumbprint`) before starting. A ring protected with Windows DPAPI can only be read by the same service account on the same machine: on a new machine it cannot be read, so every connector credential and webhook address must be entered again; use a certificate if that is not acceptable. Do not delete key files, old ones included: data protected with an old key needs it.
3. Restore the database from the newest healthy backup file:

   ```
   dotnet ReleaseMgmt.Api.dll restore <path-to-backup-file> <Db:Path value>
   ```

   The command refuses a backup that fails SQLite's `integrity_check`, copies it over the target, and prints the integrity result. Backups are single self-contained files (not WAL mode).
4. Start the service. Check `GET /healthz`, sign in, open Sync health and confirm no authentication alert appears for the connectors (proof the key ring and credentials restored together). A database backup from before 2026-09-30 holds the webhook addresses in clear; the first start encrypts them (log line "Webhook addresses are now stored encrypted", one `ProtectUrl` audit row per destination). If `secrets/webhook-url.hmackey` was not restored, the start re-keys the addresses it can decrypt and logs a Warning naming any it cannot (re-add those).
5. Spot-check: the newest audit entry is close to the time of the backup; an evidence attachment downloads and its SHA-256 (shown on the gate) matches.

Recovery point: at most 15 minutes of changes are lost (the backup interval). Recovery time: measured by the timed drill in [DR_DRILL.md](DR_DRILL.md) (target: under 30 minutes for the whole procedure). Measured on a 4-core shared container: 3.6 s at 200 trains / 100k audit rows, 13.5 s for a 360 MB database plus 1 GB of attachments. Not measured on the pilot host: repeat it there. The drill also showed that nothing in the app backs up `keys/`, `secrets/` or `attachments/`; copy the database first, then attachments, and re-copy keys and secrets after any rotation or credential change.

The drill times only the part a script can do: from an empty host with the files already on it to the first healthy `/healthz` (Q-052d). The 30-minute target is for the whole procedure, so budget the parts around it too, and write your own measured figures into this table after the drill on the pilot host:

| Part of the restore | Budget | What makes it fit |
|---|---|---|
| Someone decides to restore and the operator starts | 5 min | an on-call rota that names who decides |
| A replacement host with the .NET runtime and the app installed (section 2, 3, 5) | 10 min | a standby host or VM image prepared **in advance**; building a server from nothing does not fit in 30 minutes |
| Fetch the newest backup and the `keys/`, `secrets/`, `attachments/` copies from off-box storage | 5 min | storage reachable from the replacement host; the time grows with the attachments' size, so measure it |
| Restore command, copies, start (the drill) | 1 min | measured: 3.6 s to 13.5 s |
| Checks in step 4 and 5 | 5 min | the sign-in account and the attachment to spot-check chosen beforehand |
| **Total** | **26 min** | |

## 8. Upgrading

1. Announce a short window; take a fresh backup (copy the newest file from `Backup:Directory`, or trigger by restarting is not needed) and copy `keys/` and `secrets/`.
2. Stop the service; keep the previous `publish` directory.
3. Replace the app directory with the new `publish` output (the data directories are elsewhere, so they are untouched), and copy your `appsettings.Production.json` back into it from its master copy if you use one (section 4).
4. If the release notes list a script in `db/upgrades/` that is newer than the database (Q-SEC-B8m), run each such script, in number order, with the
   service still stopped: `sqlite3 <Database path> < db/upgrades/NNN_name.sql`. Each script is one transaction, refuses to run against the wrong
   version, and ends by printing `PRAGMA foreign_key_check` (expect no rows) and `PRAGMA integrity_check` (expect `ok`). Anything else: restore the
   backup from step 1 and stop. If a script is missed, the app refuses to start and the log names the migrations it found ("created by an older build"). On a developer machine `start.py` does this step itself (backup first, then the scripts the database needs); on a server, run the scripts by hand as above.
5. Start the service. Schema migrations run automatically at startup; a failed migration stops the app with the error in the log, and nothing half-applied is served.
6. Verify `/healthz`, sign in, open a train.

| Script | Brings a database from | Change |
|---|---|---|
| `001_idp_identity_and_session_revocations.sql` | migrations `20260929110130_Schema` + `20260929110136_Triggers` | REOS-61/62: `Users.IdpIssuer`/`IdpSubject` (rebuilds `Users`), `SessionRevocations` |
| `002_webhook_urls_encrypted.sql` | migrations `20260930234604_Schema` + `20260930234616_Triggers` | REOS-73: records the new migrations only; the app encrypts `WebhookDestinations` at its next start (needs the key ring and `secrets/`, so restore both first) |
| `003_train_milestones.sql` | migrations `20261001030509_Schema` + `20261001030524_Triggers` | REOS-84: adds `TrainMilestones` and `IX_Milestones_Train` |
| `004_workspaces.sql` | migrations `20261001041930_Schema` + `20261001041948_Triggers` | REOS-104: workspaces. Adds `Workspaces` (with the default one) and `WorkspaceMembers`; every existing row moves into the default workspace and every user becomes a member of it with their role; rebuilds `Teams`, `Holidays`, `TrainTemplates`, `CommTemplateLibrary` and `ConnectorState` (names, days and connectors become unique per workspace); re-creates every trigger. Set `Workspace:DefaultName` before the first start if the default workspace should not be called "Default" |
| `005_workspace_roles.sql` | migrations `20261023032932_Schema` + `20261023032948_Triggers` | REOS-105: the Compliance-certifier, waiver-approver and freeze-override-approver rules read the role a person holds in the train's workspace. No table changes; a user without a membership joins the default workspace with their role first; re-creates every trigger |
| `006_release_model_deployments.sql` | migrations `20261023045651_Schema` + `20261023045703_Triggers` | REOS-107/109/110: release keys (`Workspaces.KeyPrefix`/`NextKeyNumber`; every existing release gets `RLS-n` in creation order), `ReleaseTrains` owner, team, branch, on-call and type, `BundledProducts.CatalogServiceId`; adds `ReleaseTypes`, `Environments`, `TrainEnvironments`, `CatalogServices`, `IngestKeys`, `Deployments`, `DeploymentEvents`; re-creates every trigger. Release types are seeded by the app at its next start |
| `007_telemetry_control_approvals_audit_chain.sql` | migrations `20261023111406_Schema` + `20261023111416_Triggers` | REOS-111 to 114: adds `MetricSamples`, `MetricRollups`, `ThresholdBreaches`, `DeploymentControlActions`, `ApprovalPolicies`, `ApprovalPolicyRequirements`, `Approvals`, `ApprovalDecisions`, `AuditChainHeads`; `Environments` threshold duration and canary window, `Deployments.StepStartedAt`/`AutoRollbackArmedAt`, `RunbookRuns` pause columns, `GateWaivers` decline columns, `AuditEvents.PrevHash`/`Hash`; rebuilds `SyncAlerts` (wider CHECKs, rows kept); re-creates every trigger. Existing audit rows are sealed by the app at its next start (hash chain, section 15), not by the script |
| `008_release_types_per_release.sql` | migrations `20261023142626_Schema` + `20261023142643_Triggers` | REOS-116: `ReleaseTypes.IsBeta` and `ReleaseTrains.BetaNumber`; the type called Beta becomes a Beta type; three triggers (a release has a type once its workspace has types, a Beta release has its number 1 to 3, a type that releases use cannot change its Beta setting). The app then gives every release without a type its workspace's Production type at its next start (audited, one row per release); to leave that out set `ReleaseTypes:SeedAtStart` to `false` |
| `009_clients_and_segments.sql` | migrations `20261024201636_Schema` + `20261024201644_Triggers` | REOS-118: adds `Clients` (empty to start); `ImportJobs` is rebuilt so its Kind CHECK accepts `Clients` (rows copied unchanged); four triggers (an On-Demand client has a CERT environment and a Standard client has none, and the environment belongs to the client's workspace). Nothing in the app needs a start-up step for it |
| `010_release_versions.sql` | migrations `20261024211850_Schema` + `20261024211901_Triggers` | REOS-117: adds `ReleaseVersions` and `UX_Trains_VersionSlot`, `ReleaseTrains.ReleaseVersionId`; `trg_Train_TypeRules_*` and `trg_Ws_ReleaseTrains_*` also read the version, `trg_Ws_ReleaseVersions_Update` is new (138 triggers with REOS-118's). No release is put in a version by the script. |
| `011_client_dates.sql` | migrations `20261025001928_Schema` + `20261025001939_Triggers` (after 010) | REOS-119: adds `ReleaseClientDates` (empty to start: an On-Demand client has no row until a planner schedules it or records a date, and a release shows the default offered date until then); four triggers (only an On-Demand client has its own date, a date keeps its release and client, rows stay in their workspace). Nothing in the app needs a start-up step for it |
| `012_template_governance.sql` | migrations `20261025024857_Schema` + `20261025024913_Triggers` (after 011) | REOS-122: adds `TemplateTasks` and `TemplateMilestones` (empty to start); `TrainTemplates` is rebuilt (rows copied unchanged; `UNIQUE (WorkspaceId, Name, VersionNo)` so a version keeps its template's name; new columns `CreatedByUserId`, `LastEditedByUserId` (empty for an existing template: nobody is recorded as its author), `VersionNo` (1), `SupersedesTemplateId`); `StageGates.TemplateLocked` (0) and `TrainMilestones.OffsetDays` (empty) are added in place; ten triggers are new (the approver is not the author, a locked Compliance gate, workspace boundaries) and one changes. No existing gate is locked and no existing milestone gets an offset. Nothing in the app needs a start-up step for it |
| `013_api_tokens.sql` | migrations `20261025034543_Schema` + `20261025034602_Triggers` (after 012), to `20261125184717_Schema` + `20261125184729_Triggers` | REOS-162 and REOS-163: adds `ApiTokens` (scoped public-API tokens; only the SHA-256 is kept) and `IdempotencyKeys` (stored results of public-API POSTs), both empty to start, with two indexes and four workspace triggers. No existing table, row or trigger changes. Nothing in the app needs a start-up step for it |

| `014_workspace_modules.sql` | migrations `20261125184717_Schema` + `20261125184729_Triggers` (after 013), to `20261126010001_Schema` + `20261126010017_Triggers` | REOS-174 (D56, D57, D63): adds `WorkspaceModules` (empty to start: no row means a module is off, so every add-on module is off after the upgrade). No trigger is new and no table is rebuilt. |
| `015_outbound_webhooks.sql` | migrations `20261126010001_Schema` + `20261126010017_Triggers` (after 014), to `20261126134858_Schema` + `20261126134908_Triggers` | REOS-164 (D61): adds `WebhookSubscriptions`, `WebhookDeliveries` and `WebhookDeliveryAttempts` (empty: nothing is posted anywhere until an administrator adds a webhook), six rules and four indexes. No existing table changes. |
| `016_cab.sql` | migrations `20261126134858_Schema` + `20261126134908_Triggers` (after 015), to `20261126225422_Schema` + `20261126225440_Triggers` | REOS-175/177 (D56, D63): adds the CAB module's five tables (`ChangeRequests`, `CabMeetings`, `CabAgendaItems`, `CabAttendees`, `CabDecisions`, empty to start) and 21 triggers (workspace boundary, append-only decisions, status moves, separation of duties). No table is rebuilt and no existing trigger is dropped. |
| `017_ai_audit.sql` | migrations `20261126225422_Schema` + `20261126225440_Triggers` (after 016), to `20261126235833_Schema` + `20261126235845_Triggers` | REOS-184 (D58): adds `AiActions` (the audit trail of AI-assisted actions: the draft, the model and version, hashes of the inputs, the human decision) and `AiWorkspaceSettings` (the workspace pause and opt-out, kept across restarts), both empty to start, with 5 triggers (workspace boundary, the record never changes, a decided action is final, never deleted) and 3 indexes. No table is rebuilt and no existing trigger is dropped. |
| `018_ai_allowance.sql` | migrations `20261126235833_Schema` + `20261126235845_Triggers` (after 017), to `20261127190737_Schema` + `20261127190749_Triggers` | REOS-185 (D57, D58): adds `AiAllowancePeriods` (one row per workspace per UTC month: included allowance, credit packs, used and reserved), `AiUsageLedger` (one row per AI call that asked for allowance) and `AiCreditPacks`, all empty to start (a workspace's first period opens at its next AI call; calls made before the upgrade are in `AiActions`, not the ledger), 15 triggers and six indexes. No existing table changes. |

| `019_email_delivery.sql` | migrations `20261127190737_Schema` + `20261127190749_Triggers` (after 018), to `20261128175433_Schema` + `20261128175456_Triggers` | REOS-167 (D61): adds `EmailOutbox` (every message and its delivery state), `EmailSuppressions` and `NotificationPreferences`, all empty to start; 7 triggers and 3 indexes; nothing existing changes. Email stays off until `Notifications:Smtp:Enabled` is set (`docs/EMAIL.md`). |
| `021_inbound_webhooks.sql` | migrations `20261129161251_Schema` + `20261129161302_Triggers` (after 020), to `20261129191625_Schema` + `20261129191647_Triggers` | REOS-166 (D61): adds `InboundWebhookEndpoints` and `InboundWebhookDeliveries` (empty: nothing is accepted from any tool until an administrator makes a receiver), 5 triggers and 3 indexes; nothing existing changes. Written against the state after 019 (020 is built in parallel; the coordinator re-chains). See `docs/WEBHOOKS.md` (Inbound). |
| `022_jira_writeback.sql` | migrations `20261129191625_Schema` + `20261129191647_Triggers` (after 021), to `20261202230711_Schema` + `20261202230733_Triggers` | REOS-168 (D61): adds `JiraWritebackSettings` and `JiraWritebacks` (empty: with no settings row write-back is OFF, so ReleaseOS writes nothing to Jira until a workspace administrator opts in), 8 triggers and 2 indexes, and rebuilds `InboundWebhookEndpoints` so its Source also accepts `Jira` (rows copied, its trigger and index and the one `InboundWebhookDeliveries` trigger that reads it re-applied). |
| `023_exec_digest.sql` | migrations `20261202230711_Schema` + `20261202230733_Triggers` (after 022), to `20261203021339_Schema` + `20261203021350_Triggers` | REOS-214 (D61): adds `ExecDigestSettings`, `ExecDigestRecipients` and `ExecDigestSends` (empty: with no settings row the executive weekly digest is OFF, so nothing is built, queued or mailed until an administrator opts in), 12 triggers and 2 indexes, and rebuilds `EmailOutbox` so its Category also accepts `ExecDigest` (rows copied, its four triggers and three indexes re-applied). |
| `024_milestone_slip.sql` | migrations `20261203021339_Schema` + `20261203021350_Triggers` (after 023), to `20261203165321_Schema` + `20261203165331_Triggers` | REOS-216: adds `MilestoneDependencies` (empty: no milestone depends on another until a planner says so), 3 triggers (same workspace only, no cycles, a dependency keeps its two milestones) and 1 index. No table is rebuilt and no row is touched; slip is read from the audit trail, never stored. |
| `025_scheduled_reports.sql` | migrations `20261203165321_Schema` + `20261203165331_Triggers` (after 024), to `20261203183156_Schema` + `20261203183222_Triggers` | REOS-217 (D61): adds `ScheduledReports`, `ScheduledReportRecipients` and `ScheduledReportSends` (empty: with no schedule nothing is built, queued or mailed until an administrator makes one and switches it on), 17 triggers and 3 indexes, and rebuilds `EmailOutbox` so its Category also accepts `ScheduledReport` (rows copied, its four triggers and three indexes re-applied). The executive digest's tables are not touched. |
| `026_servicenow_writeback.sql` | migrations `20261203183156_Schema` + `20261203183222_Triggers` (after 025), to `20261203232749_Schema` + `20261203232813_Triggers` | REOS-169 (D61, D64): adds `ServiceNowWritebackSettings`, `ServiceNowChanges` and `ServiceNowCabObservations` (all empty: with no settings row write-back is OFF, so ReleaseOS writes nothing to ServiceNow and calls nothing there until a workspace administrator opts in and names the change model), 13 triggers and 2 indexes. No existing table changes. 024 and 025 are not on main yet; the coordinator re-chains. |
| `027_github_app.sql` | migrations `20261203232749_Schema` + `20261203232813_Triggers` (after 026), to `20261204015145_Schema` + `20261204015209_Triggers` | REOS-170 (D61): adds `GitHubInstallations`, `GitHubRepositories`, `GitHubPullRequests`, `GitHubTags`, `GitHubManifests` and `GitHubManifestItems` (all empty: nothing is read from GitHub until an administrator stores the App's key and registers an installation), 18 triggers and 4 indexes. No table is rebuilt. The App's private key is a Data Protection file under `secrets/github-app/`: back it up with `secrets/` |
| `029_tenant_sso.sql` | migrations `20261204033411_Schema` + `20261204033431_Triggers` (after 028), to `20261204061411_Schema` + `20261204061423_Triggers` | REOS-200 (D45, D66): adds `TenantIdentityProviders`, `TenantIdpCertificates`, `TenantGroupRoleMappings`, `ScimTokens`, `ScimUsers`, `ScimGroups`, `ScimGroupMembers` and `SsoAssertionReplays` (all empty: a tenant has no connection until its administrator sets one up, so nobody's sign-in changes), 17 triggers and 6 indexes. No table is rebuilt and no existing trigger is dropped. Secrets are Data Protection files under `secrets/tenant-sso/`: back them up with `secrets/` and the key ring. See docs/SSO_SCIM.md. |
| `030_tenant_secrets.sql` | migrations `20261204061411_Schema` + `20261204061423_Triggers` (after 029), to `20261204124422_Schema` + `20261204124448_Triggers` | REOS-202: adds `TenantKeys` (a data key per tenant, stored only wrapped by a KMS-held key) and `SecretAccessLog` (append-only), both empty: no key exists until a tenant's first secret is written; 12 triggers and 2 indexes. No existing table is rebuilt. Design: docs/TENANT_SECRETS_DESIGN.md. |
| `031_job_queue.sql` | migrations `20261204124422_Schema` + `20261204124448_Triggers` (after 030), to `20261204144818_Schema` + `20261204144845_Triggers` | REOS-201: adds `Jobs` and `JobSchedules` (both empty: nothing is queued until a handler is switched to the queue with a `Jobs:Queue:*` key, `docs/JOB_QUEUE.md`, so nothing about the running app changes), 5 triggers and 5 indexes. No table is rebuilt and no row is touched. (Written against the state after 029; 030 is REOS-202's: the coordinator re-chains whichever merges second.) |
| `032_microsoft365.sql` | migrations `20261204144818_Schema` + `20261204144845_Triggers` (after 031), to `20261204232834_Schema` + `20261204232845_Triggers` | REOS-172 (D61): adds `Microsoft365Settings` and `Microsoft365Items` (both empty: with no settings row write-back is OFF, nothing is written to or called at Microsoft 365 until an administrator connects the Entra app), 15 triggers and 2 indexes. No table is rebuilt and no row is touched. |
| `033_slack.sql` | migrations `20261204232834_Schema` + `20261204232845_Triggers` (after 032), to `20261205020342_Schema` + `20261205020357_Triggers` | REOS-173: adds `SlackConnections`, `SlackUserLinks`, `SlackMessages` and `SlackEvents` (all empty, a connection starts Disabled: nothing is sent to or answered for Slack until an administrator connects and enables one), 25 triggers and 5 indexes. No table is rebuilt and no row is touched. |
| `034_github_protection.sql` | migrations `20261205020342_Schema` + `20261205020357_Triggers` (after 033), to `20261205050924_Schema` + `20261205050934_Triggers` | REOS-171: adds `GitHubProtectionApps`, `GitHubProtectionRules` and `GitHubProtectionDecisions` (all empty, an App starts Disabled, and the `deployment-gate` module is off: nothing is decided for GitHub until an administrator turns the module on, connects the protection App and enables it), 23 triggers and 5 indexes. No table is rebuilt and no row is touched. |
| `035_plans_billing.sql` | migrations `20261205050924_Schema` + `20261205050934_Triggers` (after 034), to `20261213213457_Schema` + `20261213213523_Triggers` | REOS-203 (D57): adds `TenantSubscriptions`, `TenantAddOns`, `BillingInvoices` and `BillingEvents` (all empty: with no subscription and `Billing:Enabled` off, which is the default, every module stays allowed and nothing is limited), 21 triggers and 5 indexes. No table is rebuilt and no row is touched. |
| `036_tenant_offboarding.sql` | migrations `20261213213457_Schema` + `20261213213523_Triggers` (after 035), to `20261214015211_Schema` + `20261214015235_Triggers` | REOS-205: adds `TenantOffboardings`, `OffboardingChecklistItems`, `TenantExports`, `TenantLegalHolds` and `TenantDeletionCertificates` (all empty: no tenant is offboarding and `Offboarding:Enabled` is off by default), 34 triggers and 5 indexes. No existing table changes. Operating the export, the deletion and the backup window: section 19 and `docs/OFFBOARDING.md`. |

Rollback: stop, put the previous `publish` directory back, restore the pre-upgrade database backup (section 7 step 3, because a newer schema may not run on an older build), start.

## 9. Connector credential rotation

Jira Cloud and ServiceNow credentials are entered on the **Connectors** screen (RTE or Release Manager); they are write-only and never shown again.

1. Create the new credential in the source system (a read-only service account/token; the app only reads keys, states and dates).
2. Connectors screen -> the connector -> enter the new credential -> **Test connection** (an inline result says whether it worked).
3. When the test passes, **Sync now** (or wait one poll interval), then revoke the old credential in the source system.
4. Sync health should show no open authentication alert; an alert clears itself after one clean cycle.

If a credential leaks: revoke it at the source first, then replace it as above. The Data Protection key ring itself rotates automatically (framework default: a new key roughly every 90 days; old keys stay so old data still decrypts): keep every key file in backups.

**Webhook addresses** (Teams, Slack, Generic) are secrets too (their path is the token) and are stored encrypted (D36). To rotate one: create the new webhook in Teams or Slack, add it on Sync health -> Webhook allowlist, point the team or template at it, then remove the old entry (a used entry stays as the record of past dispatches) and delete the old webhook in Teams or Slack. Rotate every webhook if a database backup taken **before 2026-09-30** (when addresses were still in clear) may have been exposed.

**Key-ring certificate** (D37). The certificate only encrypts the key files; its expiry date does not stop the app. To replace it (compromise, policy): create the new certificate as in section 5, set it as `DataProtection:Certificate:Path`/`Password` (or `Thumbprint`) and keep the **old** one readable as `DataProtection:Certificate:PreviousPath` + `DataProtection:Certificate:PreviousPassword` (or `DataProtection:Certificate:PreviousThumbprints`, comma-separated, with the old certificate left in the store), restart, and back up `keys/`. Keys created from then on are encrypted with the new certificate; keys written under the old one still need it, so keep the old certificate configured and in your recovery-secrets store for as long as those key files exist (they never expire from the ring: plan on keeping it). If the old certificate's private key leaked, treat the key ring as exposed: enter every connector credential and webhook address again after the change, so they are protected by a key the attacker cannot read. On Windows with DPAPI there is nothing to rotate; the service account's password change does not affect it.

## 10. Monitoring and alerts

- `/healthz` (process, database, last backup, sync poller and watchdog loops; 503 when one has stalled).
- **Per tenant (REOS-206, `docs/OBSERVABILITY.md`):** every log line ends with `[tenant=<id>]` (filter on it: `grep "tenant=tn-acme]"`); an SLO burn, a noisy neighbour or an integration quota raises a `Telemetry` alert in that tenant's own workspace; the Observability screen (module) and `GET /api/v1/observability/slo-report?scope=all` (operator) show every tenant; the public status page is `/status` (data: `/status.json`). Targets are provisional keys under `Observability:`.
- **Sync health** screen and the banner shown on every screen when a connector is failing or the sync engine has stalled; alerts also arrive in the inbox of RTEs and Release Managers.
- Notification failures, webhook failures (`Webhook/DeliveryFailed`), export failures (`Export/ExportFailed`, also when a file past its retention cannot be deleted) and backup failures are all alerts, never silent.
- At every start the log names the key-ring protection (`Data Protection key ring protection: ...`), or logs a **Warning** while `DataProtection:AllowUnprotectedKeys=true` is in use: fix that before the pilot ends.
- Security events are logged under the category `ReleaseMgmt.Security`: sign-in (who, role, method), sign-out, access denied (Warning: who, role, method, path) and sessions ended because the user was deactivated. A burst of `Access denied` lines from one user is worth a look.
- Logs: the `Logging:File` path, one file a day (default `logs/` under the working directory; section 5 sets `/var/log/releasemgmt/`, `D:\ReleaseMgmt\logs\` or `/Library/Application Support/ReleaseMgmt/logs/`). Request lines for the ICS feeds are kept out; connector URLs and webhook URLs are never logged.

## 11. Pilot checklist (human-led, with the pilot RTE)

The pilot itself is run with people, step by step, from [PILOT_GUIDE.md](PILOT_GUIDE.md): how a team's spreadsheet maps onto the screens, who does what, the Governance Officer's acceptance checklist for the evidence pack, and the sign-off record. The same path is rehearsed by an automated test on every CI run (`PilotDressRehearsalTests`, section 12), so a failure in the software shows up before the pilot does. Tick these with the pilot RTE and the Governance Officer for one real train:

- [ ] Users sign in with the organisation identity; roles are correct (RTE, Release Manager, Governance Officer, Viewer).
- [ ] Train created with its products, gates and owners; gate dates match the calendar.
- [ ] Checklists and the runbook are entered (bulk paste works for the team's real lists).
- [ ] Connectors point at the real Jira and ServiceNow; links show state; a deliberate wrong key shows a stale/broken link, not a silent gap.
- [ ] Go/No-Go recorded by a Release Manager; conditions have owners and expiries.
- [ ] A rehearsal run has been done and its rollback attested (High-risk trains).
- [ ] The live run: timings, forecast and the rollback-deadline alert behave as expected.
- [ ] Communications sent through the drawer; the log shows what was sent.
- [ ] Evidence gathered on gates; the evidence pack generated; **a Governance Officer accepts the pack** (this is the acceptance criterion of REOS-54).
- [ ] The release ran **without a spreadsheet**.
- [ ] A restore drill on the pilot host has been done (section 7) and its time recorded.

## 12. Verified and not verified

Verified by automated tests in this repository: the pilot's whole path for one release through the HTTP API with If-Match required (`PilotDressRehearsalTests`, REOS-54: template approval, train from template, change record, runbook, pasted checklists, four gates with segregation of duties, rehearsal and rollback attestation, Go/No-Go with a condition, live run, three messages, completion, hypercare, PIR, and the evidence pack and ZIP verified by SHA-256), the backup and restore code paths (`BackupTests`, green on Windows and macOS in CI), credentials never stored in the database, the health endpoint, configuration keys listed above (as read by the code), and the timed restore drill (see DR_DRILL.md).

Since 2026-09-30 also: export retention on a fake clock, the encrypted webhook addresses and the conversion of an older database, the key-ring certificate (a generated test certificate; on Windows the same test checks DPAPI), the connector host default and NAT64 prefixes. Run here on Linux; the same tests run on the Windows and macOS CI runners.

**Not verified on a real server yet:** the certificate commands in section 5, DPAPI under a real service wrapper account, the service definitions in section 5 (standard patterns, never run here on Windows Server, Linux or macOS servers), reverse-proxy WebSocket and logging configuration, OIDC against your identity provider, connectors against real Jira/ServiceNow tenants (CI never uses live tenants), and the pilot itself. Do these on a staging host first.

## 13. Keeping the CI action pins current (D39)

There is no Dependabot (decided 2026-09-30, REOS-76). The GitHub Actions in `.github/workflows/ci.yml` are pinned to commit SHAs with their tag as a comment (`uses: actions/checkout@<sha>   # v4`); they do not move by themselves. At least once a release train (and when GitHub announces a security fix for an action):

1. Check each action's releases page for a newer major or patch tag.
2. On a branch, change the line to the tag (`uses: actions/checkout@v5`), push, and let CI run.
3. Open the run, any job, the **Set up job** step: the runner logs `Download action repository 'actions/checkout@v5' (SHA:<40 hex>)`. That SHA is what the tag pointed to for this run.
4. Replace the tag with that SHA and keep the tag as the comment (`uses: actions/checkout@<sha>   # v5`), push, and check CI is green on both runners.
5. Run `npm audit` (in `src/ReleaseMgmt.Web` and `tests/e2e`) and `dotnet list package --vulnerable --include-transitive` at the same time; nothing reports them automatically either.

## 14. Deployment ingest keys and limits (REOS-110)

The deployment tool pushes deployments and events to `POST /api/v1/ingest/deployments` and `/api/v1/ingest/events` with an API key of its workspace (`Authorization: Bearer rk_…`).

- **Create** a key on the Admin side (`POST /api/v1/ingest-keys {name}`, RTE or Release Manager). The secret is in that one answer and nowhere else: only its SHA-256 is stored (`IngestKeys.KeySha256`), so a copy of the database or a backup holds nothing that can be used. Put it in the deployment tool's secret store. A lost key is replaced, not recovered.
- **Revoke** with `POST /api/v1/ingest-keys/{id}:revoke`; the key stops at the next request. Rotate by creating the new key, switching the tool, then revoking the old one. A key of an archived workspace stops working.
- **A bad key** (malformed, unknown, revoked) is 401 `InvalidIngestKey`, logged as a warning (`Ingest key refused … from <address>`, never the key) and audited as a host-wide `IngestKey/Rejected` row (the caller's address and the reason). Per address, `Ingest:FailedKeysPerMinute` (default 30) refusals are allowed a minute, after which that address gets 429 for the rest of the minute, and only the first `Ingest:RejectionAuditsPerMinute` (default 10) are audited, so a guessing client cannot fill the audit log. Behind a proxy that is not on the same host, `Proxy:KnownProxies` / `Proxy:KnownNetworks` (section 4) must be set, or every caller shares the proxy's address and one client's refusals slow all of them.
- **Rate limit** per key: `Ingest:RequestsPerSecond` (default 100) with a burst of `Ingest:Burst` (default 200); beyond it, 429 `RateLimited` with `Retry-After`. The buckets are in memory (a restart refills them). An event call carries up to 100 events, so the limit is on calls, not events.
- **Idempotency**: a deployment is identified by the tool's `externalId` (unique per workspace) and an event by its own `externalId` within the deployment; a replay answers 200 with `changed: false` / `duplicates: n` and writes nothing, not even an audit row.
- **Load**: 50 events/s for 3 s runs in `IngestApiTests.Fifty_events_a_second_are_accepted_without_slowing_the_app`; set `REOS_INGEST_LOAD_SECONDS` for a longer run (docs/LOAD_TEST.md section 6).


## 15. Telemetry, deployment control and automatic rollback (REOS-111, REOS-112)

- **Samples** arrive at `POST /api/v1/ingest/metrics` with the same ingest key as section 14 (up to `Telemetry:MaxSamplesPerCall`, default 200, per call; a replay is a no-op). A breach is judged inside the same transaction: a metric past its environment threshold for `ThresholdForSeconds` (default 120, set per environment) of *sample time*, not wall time, so a late batch does not invent one. Late samples older than the newest of their series are stored but not evaluated.
- **Retention**: samples are summarised into hourly rollups and deleted after `Telemetry:RetentionDays` (default 30) by the housekeeping worker (`Telemetry:MaintenanceMinutes`, default 60; `Telemetry:Maintenance:Enabled=false` stops it). A failed pass raises a `Telemetry/RetentionFailed` alert and is retried at the next pass.
- **Control webhook**: an environment names an outbound webhook destination (section 10, with its allowlist and address checks) and has its own signing key. Create or rotate it with `POST /api/v1/environments/{id}/control-webhook:signing-key` (Admin); the secret is in that one answer. It is kept in Data Protection files under `Sync:Credentials:Directory/control-webhooks/<workspace>/`, never in SQLite or appsettings. Back that directory up with the key ring (section 7).
- **Receiving side**: each call is a single POST (10 s timeout, `Control:Webhooks:TimeoutSeconds`; no retry, no redirects) with `X-ReleaseOS-Delivery` (the action id), `X-ReleaseOS-Timestamp` (Unix seconds) and `X-ReleaseOS-Signature: v1=<hex HMAC-SHA256(secret, "{timestamp}.{delivery}.{body}")>`. Verify the signature over the raw body, reject timestamps more than five minutes old, and treat a repeated delivery id as already done. `Control:Webhooks:AllowPrivateTargets=true` is for lab use only.
- **A control call that fails** (the tool refuses, times out, or the destination is unreachable) is a `Failed` row in the deployment's control history, a `Deployment/ControlFailed` alert and a live push, and the API answers 502 `ControlFailed`. Automatic rollback fires at most once per breach and stays armed when the call fails, so a person can retry; it disarms when a rollback is delivered. Calls left `Pending` by a host that stopped mid-call are closed as `Failed` within `Control:SweepSeconds` (default 60).
- A control call does not change the deployment's state: the deployment tool reports the new state back through the ingest API.

## 16. The audit hash chain and how to verify it (REOS-114)

- Every audit row is chained to the one before it in its workspace (host-wide rows form a chain of their own): `Hash = SHA-256(PrevHash + "\n" + canonical row)`, defined in `AuditChain.cs` and independently in `tools/verify_audit_chain.py`. A background sealer (`Audit:Seal:Enabled`, default true; `Audit:Seal:IntervalSeconds`, default 5) seals new rows in batches shortly after they commit, so a write never waits for it. Rows written before upgrade 007 are sealed at the first start.
- A full verification runs hourly (`Audit:Verify:IntervalMinutes`) and on demand: `GET /api/v1/audit/integrity?recheck=true`. The answer says `Verified` or `Failed` and, for a failure, the first row that does not verify and why. A failure raises an `Audit/IntegrityFailed` alert and a live push.
- **Offline check** of a database file or a backup copy, with no app running: `python3 tools/verify_audit_chain.py <file>` or `ReleaseMgmt.Api verify-audit <file>`. Exit 0: every chain verifies; 1: a chain is broken (the first bad row is printed); 2: the file could not be read.
- A tail deletion is detected because the chain head (last id and hash) is remembered in `AuditChainHeads`. The chain itself is unkeyed: someone with write access to the file who recomputes every later hash and the head is not detected by this check alone. The signed head anchors (next section, REOS-238) close that gap; keep the anchor files off the database host.
- If sealing is failing, the alert says so; the log keeps being written and sealed later (`pendingRows` in the integrity answer says how far behind it is).

### Signed head anchors and a Failed chain (REOS-238)

- **What they are.** Every `Audit:Anchor:IntervalMinutes` (15) the sealer writes each chain's sealed head (id, hash, count, time) as one signed line of `audit-anchors.jsonl` in `<Backup:Directory>/audit-anchors/`, and, if `Audit:Anchor:SinkDirectory` is set, the same line to a second copy. The signature is HMAC-SHA256 under a key that is **not in the database**: it is protected with Data Protection in `<Sync:Credentials:Directory>/audit-anchor/keys.json` (back it up with the key ring: without the ring the anchors cannot be checked). Each anchor also carries the signature of the one before it, so an anchor cannot be removed, repeated or put back later without the key. A chain is never anchored while it fails to verify.
- **What it catches.** A row rewritten and the chain sealed again, rows cut from the end (with the head moved back), a whole chain removed together with its head, an anchor log cut back to an older copy (needs the second copy), a forged or replayed line. It does **not** catch a change made after the last anchor and before the next one (up to the interval), nor an attacker who can write both the database and the anchor store: point `Audit:Anchor:SinkDirectory` at a place the database host's writer cannot change (a share with object lock, a mount owned by another account) and keep the directory in the off-site backup.
- **Where it shows.** The audit screen's integrity panel has a **Signed anchors** line (word and mark: Verified, Failed, Not anchored yet, Off); `GET /api/v1/audit/anchors` lists the latest anchors and the check; `GET /api/v1/audit/integrity` carries `anchor`; the CSV export names the head it was cut at in `X-Audit-Chain-Head-Id` and `X-Audit-Chain-Head-Hash`. Anchoring that cannot write (a full or read-only disk, a sink that is away) raises `Audit/IntegrityFailed` with the key `anchor` and a live push, retried every minute, and resolves itself.
- **When a chain says Failed (the first row is named; the message says "Anchor check" when it was the anchors that disagreed).** (1) Do not restart, restore or reseal anything yet: the evidence is the database file and the anchor files as they are. Copy both. (2) Run the offline check on the copy: `python3 tools/verify_audit_chain.py copy.db --anchors <audit-anchors.jsonl> [--anchors <the sink's copy>] [--key-file anchor.keys]`. If the chain itself fails, the first bad row is where the history was changed; if only the anchors fail, someone rewrote and sealed again from the row the message names or earlier. (3) Compare the primary log with the sink's copy: a shorter one was cut or replaced. (4) Find the last good anchor (the newest one whose row and hash match): everything up to it is intact; the rows after it are unproven. (5) Restore from the newest backup made before that anchor's time, replay nothing by hand, and raise the incident with the anchor files attached. (6) Rotate the key if it may have been read (service `AuditAnchorService.RotateKey`, or `Audit:Anchor:KeyRotationDays` for a schedule): old anchors still verify under the old key, which stays in `keys.json`.
- **Not anchored yet** is not a failure: a new chain gets its first anchor within one interval. **A purge of an offboarded tenant** writes a signed `Retired` record for each workspace chain it removes, so those chains are expected to be gone; the host-wide chain `*` is not retired (see Q-238 and REOS-239).

## 16. Outbound webhooks (REOS-164, D61)

What the receivers are told is in `docs/WEBHOOKS.md`; this is what an operator does.

- **Nothing is posted until a host is allowed.** Outside Development `Webhooks:Out:AllowedHosts` is empty by default and every address is refused (the screen says so and turns Add off). Name the receivers' hosts (`hooks.example.com`, `*.example.com`, optionally `:port`). Removing a host stops posting to it at the next attempt; its deliveries fail with that reason and are retried, then dead-lettered.
- **Secrets.** Each webhook's signing secret is a Data Protection file under `secrets/outbound-webhooks/{workspace}/`. Back it up with `secrets/` (section 6) and restore it with the key ring (section 7). After a restore without it, or with another key ring, deliveries fail with "the signing secret cannot be read"; rotate the secret on the screen and give the receiver the new one.
- **Alerts.** Persistent failure raises one `Webhook / DeliveryFailed` alert per webhook in Sync health (its count and text say how many deliveries were dead-lettered since the last good one); it resolves when a delivery succeeds. A failed pass of the sender itself raises the same alert keyed `worker`.
- **Size.** Finished deliveries (and their attempts) are deleted after `Webhooks:Out:RetentionDays` (30). Pending ones are never deleted. `Webhooks:Out:Worker:Enabled=false` stops the sender; events keep queueing and are sent when it is turned on.
- **Replay** after an outage: Management → Webhooks → Delivery log → filter Dead letter → open a delivery → Replay. Each replay is audited with the person who did it.

## 17. Per-tenant secret keys: upgrade, rotation, rewrap, shredding (REOS-202)

Connector credentials, the AI provider key and the GitHub App key are files in **envelope** form (`REOSENV1.`...), encrypted with a per-tenant data key that is stored in the database only *wrapped* by a key-encryption key (KEK). A database dump therefore holds no usable secret. Design: `docs/TENANT_SECRETS_DESIGN.md`. The service methods below exist; the operator endpoints and screen are the next story step, so until then they are run by a developer through `ITenantKeyService`.

**What to back up.** The database (wrapped data keys), `keys/` (the Data Protection ring), and `secrets/` **including `secrets/kek/`** (the local KEKs; with the default `Secrets:Kms:Provider=Local` they are what the wrapped keys need). Restore all three together (section 7): without the ring or `secrets/kek/` every credential reads as unreadable and must be entered again; the connector reports `AuthFailed` until then.

**First start after the upgrade.** Files written before REOS-202 (Data Protection blobs) are read as before and upgraded to envelopes at start-up (log line "Secrets upgraded to envelopes"). A file that cannot be read (key ring changed) is left exactly as it was and an alert `SyncEngine / IntegrityFailed` names it; enter that credential again. Check the **Sync health** screen after the first start. The upgrade is idempotent: a restart changes nothing.

**Rotating the data key** (new key version; old secrets keep reading; new writes use the new key): `RotateDataKeyAsync(tenantId, actor)`, then the sweep `SecretMigrator.ReencryptAsync(tenantId)` to move the existing files onto the new key. Do this on suspicion of a data-key leak (it does not help against a stolen KEK: rotate that as well). Audited (`TenantKey` Retired and Rotated rows) and logged (`SecretAccessLog` Rotate).

**Rotating the KEK (rewrap)**: `RewrapAsync(tenantId, actor)` or `RewrapAllAsync(actor)` for every tenant. No secret file is re-encrypted, there is no downtime (readers keep working during and after; older KEK versions stay usable), each re-wrapped key is audited (`Rewrapped`) and logged (`Rewrap`). Keep the previous backup of `secrets/kek/` until the next off-box copy has run. It is not scheduled automatically: run it on your key-rotation policy.

**Crypto-shredding a tenant** (offboarding; **irreversible**): `ShredAsync(tenantId, confirmSlug, reason, actor)` needs the tenant's slug typed back, a reason, and a named person (operator role; the endpoint enforces it). It destroys the KEK first (the local KEK files are overwritten and deleted; at a cloud KMS the key is scheduled for deletion), then marks every key `Destroyed` and clears the wrapped keys. Afterwards the tenant's secrets cannot be read or written again, **even with the key ring and with a database backup taken before the shred**. Before you shred: (1) confirm the tenant is the right one (the slug is the check); (2) **delete every off-box copy of `secrets/kek/` that still holds that tenant's `kek/{tenant}/` folder**: a shred cannot reach a copy you made earlier, and that copy plus an older database backup would still unwrap the keys; (3) tell the customer. After a shred the tenant row stays (keys are kept as evidence, Destroyed); removing the tenant is a separate procedure.

**Reading the evidence.** `AuditEvents` (EntityType `TenantKey` / `TenantKeys`) says who did what and when; `SecretAccessLog` lists every read, write, delete, rewrap, rotation, shred, migration and every refusal (`Denied`: a secret asked for from the wrong tenant) by secret **name**, never a value.

**Choosing the KMS.** `Secrets:Kms:Provider` is `Local` (default), `Aws`, `Azure` or `Gcp`. This build ships no cloud SDK: a cloud provider needs a host-registered `IAwsKmsClient`, `IAzureKeyVaultClient` or `IGcpKmsClient`; without one the service refuses to start and says which. `Secrets:DekCacheSeconds` (default 300) is how long a tenant's unwrapped data key stays in memory; a shred empties it at once in the process that did it, other processes within that time.
## 10. Background jobs (the durable queue)

`docs/JOB_QUEUE.md` is the design. Day to day: Integrations > **Background jobs** shows the queue's depth, running and retrying jobs and every **dead letter** (a job that used its attempts: it raised an alert, and waits for you to requeue or discard it). A dead letter's alert says which job and why; fix the cause first (a full export disk, a refused mail provider), then **Requeue**; **Discard** only when the work is no longer wanted.

- **Switching a service onto the queue:** set `Jobs:Queue:Email` and/or `Jobs:Queue:Exports` to `true` and restart. The in-process loop for that service does not start; the queue runs it. Switching back: unset the key and restart; jobs already queued stay and the old loop resumes (the email outbox and export rows are the record in both modes).
- **A stuck Running job:** a worker that dies leaves its job Running until its lease ends (`Jobs:LeaseSeconds`, 60 s), then the next worker takes it back and runs it again. Nothing to do.
- **Two hosts:** run both with the same database and the same configuration; each takes its own jobs, a schedule's slot fires once, a type never runs more than `Jobs:Concurrency:<type>` at once across both.
- **Housekeeping:** finished jobs are pruned after `Jobs:RetentionDays` (14); dead letters are never pruned.
- **Jira, ServiceNow, GitHub and webhook passes run per installation (REOS-228).** With `Jobs:Queue:Jira`, `:ServiceNow`, `:GitHub` or `:WebhooksOut` on, the scheduled job of the type (`jira.writeback`, `servicenow.writeback`, `github.protection`, `webhook.out.send`) is only the **fan-out**: it queues one job per installation, payload `{"installation":"<id>"}` (Jira and ServiceNow: the host of the connector's base URL; GitHub: the App installation's account login; webhooks: the subscription URL's host), and itself runs the workspaces that name none (no connector configured, which is the old host-wide pass; with no installation at all that is the only thing that runs). `Jobs:InstallationMax` (2) limits how many jobs run at once for **one** installation across tenants and hosts; other installations and other providers run in parallel. The four types' own ceiling defaults to 16 (`Jobs:Concurrency:<type>` overrides), so it no longer serialises them.
- **When one installation's pass fails** the alert is `SyncEngine/Stalled` (webhooks: `Webhook/DeliveryFailed`) keyed `<host key>:<installation>` and its text names the installation ("The Jira write-back pass failed for installation acme.atlassian.net: ..."), with the usual live push. Only that installation's job is retried (backoff, then dead letter); the others are unaffected, and a clean pass of that installation resolves its alert. Workspaces without a connector keep the old host-wide alert. To see what is queued: Integrations > Background jobs, the payload column shows the installation.

## 18. Regional stacks: configuration audit and restore (REOS-204)

On a SaaS stack, set `Residency:Enabled=true`, `Residency:StackRegion` and the region table (`infra/stack-config/<zone>.json` is the example); the host then refuses to start with any data, key, secret, attachment, backup or log location outside its region. Run `dotnet ReleaseMgmt.Api.dll residency-audit` after every configuration change (exit 1 on any finding). Restore a region **only from that region's backup root** (section 7 above), never from the other region's. The measured restore per region and the recovery objectives are in `docs/RESIDENCY.md` section 8. `python3 tools/infra_audit.py` audits the infrastructure code under `infra/` offline.

## 19. Tenant export, deletion and offboarding (REOS-205)

`docs/OFFBOARDING.md` is the design. Off unless `Offboarding:Enabled=true` (and then the job worker starts). Settings and defaults: `Offboarding:RetentionDays` 30, `Offboarding:BackupWindowDays` 35 (never below the nightly backups' 30 days), `Offboarding:ExportDownloadDays` 30, `Retention:AuditYears` 7.

- **An export** is Management > Offboarding > Request a full export. It is a job of the tenant (Integrations > Background jobs shows it). `Done` means the archive was imported into a clean in-memory instance and reproduced the data; a `Failed` export names why (a missing or altered evidence file; a failed check) and raises `Export/ExportFailed` `tenant-export:<id>`. Files: `<Offboarding:ExportDirectory or <exports>/tenant-exports>/<tenant id>/<export id>.zip`, or, with residency on, inside the tenant's region. Verify one by hand: `unzip -p export.zip SHA256SUMS | (cd to the unpacked folder; sha256sum -c)`.
- **A deletion** is only ever a recorded request (typed name). The `tenant.delete` job (owned by the default tenant) runs at the earliest date and hourly while due. It refuses, changing nothing, before the date and under a legal hold (`All`), and says why. A dead letter (Integrations > Background jobs) means it failed after retries: read the job's last error, fix it, Requeue. It is one transaction: a failure leaves the tenant exactly as it was.
- **A legal hold** is placed and released by an administrator of the default tenant (Management > Offboarding > Legal holds (operator), or `POST /api/v1/operator/tenants/{id}/legal-holds` and `:release`). Do this before the date. A hold of scope `Audit` keeps the audit rows past 7 years; `All` also stops the deletion.
- **The deletion certificate** (Management > Offboarding, or `GET /api/v1/offboarding`) is the proof: what was removed, what was kept and why, the export it followed, when backups age out, a SHA-256 over its content. It is immutable.
- **Backups.** Backups made before a deletion still hold the data until they age out (30 days; the offboarding's window is 35). After that date the hourly maintenance checks the backup directory and alerts `Backup/RetentionFailed` `tenant-backups:<offboarding id>` while any older backup remains. **After a restore** from a backup older than a deletion the tenant is back: look in `TenantOffboardings` for `Status='Deleted'` rows (they are in the restored database only if it is newer than the deletion) and for each deleted tenant that has live rows again, open a new offboarding for it and carry it through the same steps, or purge by hand under the operator's authority and record why. A deleted offboarding is final and cannot be re-run (Q-205g).
- **Upgrading** to 036: `db/upgrades/036_tenant_offboarding.sql` (section 8); no existing table changes.


## 21. The Playwright suite on Postgres (REOS-227)

`E2E_DB=postgres` runs the whole `tests/e2e` suite against a host started on Postgres (`Db:Provider=Postgres`); unset is the SQLite default, unchanged.

**Locally.** Needs the `psql` client and a server (PostgreSQL 16 is what CI uses). For a throwaway one: `initdb -D /tmp/pgdata -A trust`, then `pg_ctl -D /tmp/pgdata -o '-p 5432 -k /tmp' start` (as a non-root user). Then, from `tests/e2e`: `E2E_DB=postgres E2E_PG_DSN=postgresql://postgres:postgres@localhost:5432/postgres npx playwright test` (add `--shard=N/3` to split it). `run-app.mjs` drops and recreates the database `reos_e2e` on that admin URL every run and starts the host through `start.py`. Build the web app first (`npm run build` in `src/ReleaseMgmt.Web`) or `csp.spec.ts`, which checks the built app, is skipped.

**CI.** `.github/workflows/e2e-postgres.yml`: Ubuntu, a `postgres:16` service container, chromium, 3 shards, `fail-fast: false`. It runs on pull requests touching `src/`, `db/` or `tests/e2e/`, on pushes to main and nightly at 03:47 UTC. It is **not** a required check yet (see `docs/QUESTIONS.md`, REOS-227); each shard uploads its Playwright report as `playwright-postgres-shard-N`.

**What is skipped, and why.** Only specs that need a SQLite-only feature (tenant deletion and the audit purge; the tenant export and the built-in backup run on Postgres since REOS-230, and analytics was ported in REOS-198), which answer 501 `NotSupportedOnProvider` on Postgres. They are tagged with `sqliteOnly(test, reason)` (`tests/e2e/db-provider.ts`), and `skip-reporter.ts` lists every one with its reason at the end of the run, so a skip is never silent. A spec that merely fails on Postgres is never tagged: it is a defect to fix.

**Reading a failure.** Open the shard's report artifact; the host log is in the `logs` folder of the same artifact. A failure that shows only on Postgres is a provider difference (collation and case, row order of equal keys, a type the provider returns differently): reproduce it with the single spec and `E2E_DB=postgres` before changing anything, then confirm the same spec on SQLite.

## 20. The container image (REOS-223)
- **Build** (from the repository root; no push, no registry, no credentials): `python3 tools/build_image.py [--tag releasemgmt:local]` or `docker build -t releasemgmt:local .`. Three stages: `web` (Node 22, `npm run build`, Vite writes `wwwroot`), `publish` (.NET 10 SDK, `dotnet publish`; `db/schema.sql` is embedded by the Infrastructure project), `runtime` (ASP.NET 10, no SDK). `.dockerignore` denies everything and allows back only the sources, `db/schema.sql`, `db/analytics.sql`, `db/upgrades` and the two token files the web build imports.
- **What is inside:** the app in `/app`, `db/upgrades/` and `db/schema.sql` in `/app/db` (the default of `migrate --expand-only`, so `docker run <image> migrate --expand-only` needs no flag), user `releasemgmt` (uid 10001, never root), port 6080, `HEALTHCHECK` on `/healthz` (curl, 40 s start period).
- **Run-time inputs (nothing is baked in):** mount a volume on `/app/data` (database `Db__Path`, backups, attachments, exports, key ring). Outside Development the host refuses to start without `AllowedHosts`, a Data Protection certificate and the other settings of section 4; pass them as environment variables or mounted files. Credentials never go in the image, an `ENV` or an `ARG`.
- **Smoke test:** `python3 tools/build_image.py --smoke` builds, starts the container (Development environment, no secrets), waits for `/healthz` 200, checks the uid is not 0 and runs `migrate --expand-only` against a throwaway database inside the image. Exit 3 means no docker daemon answered: nothing was built.
- **Verified:** the Dockerfile and `.dockerignore` are linted offline by `tests/tools/test_dockerfile.py` (stages, USER, HEALTHCHECK, `db/upgrades` copied, no secret in `ENV`/`ARG`). **Not verified:** the image has never been built or run (the session that wrote it had a docker CLI but no daemon), the smoke test has never run, and there is no CI build step yet (CI-free by design of this story; a workflow step is open).
## 20. First apply of the regional stacks (REOS-220)

**Status: written, never executed.** Nothing in this section has been run against a cloud account. Creating accounts, running `terraform plan` against a real account, `apply`, and any running cost are **spending decisions that belong to the owner** (`docs/QUESTIONS.md` Q-220). The steps below are what a person with an approved account does, in order. Expect the first plan to be rejected in places (`terraform validate` does not know instance classes, engine versions, quotas or account limits: Q-204h).

### 20.1 Before anyone types `apply` (owner decisions, all open: Q-220a to Q-220g)
1. A written **go for spending**, with a monthly ceiling. The estimate is `python3 tools/infra_cost.py` (about 1 200 USD a month for both regions on the author's assumed prices, an ESTIMATE and not a quote; check it in the provider's pricing calculator first).
2. **One cloud account per zone** (or one organisation with one account per zone), a billing alarm at the ceiling, and a named person who holds the break-glass credentials. Credentials are never committed and never go into SQLite or `appsettings` (CLAUDE.md rule 11); use short-lived role assumption (SSO) for the person running Terraform.
3. **A state bucket per zone, created by hand once, inside that zone** (`us-` for US, `eu-` for EU): private, versioned, encrypted, with locking enabled (S3 native lock file or a lock table; the backend block is `backend "s3" {}` and takes its values from `backend.hcl`). The state holds the generated database master password, so only the Terraform role may read it.
4. **A certificate** (ACM, public, issued **in the stack's own region**) and the domain it covers for each zone; DNS validation records created by whoever owns the domain.
5. **A container image** in that zone's own registry, referenced by digest. The repository has no Dockerfile (REOS-204 F10), and the application cannot run on the managed Postgres until REOS-198 has an application provider: **a first apply creates infrastructure that cannot yet serve the product.** Plan to apply the stacks with a placeholder image only if the owner accepts paying for idle infrastructure (Q-220f).
6. **The outbound-path gap** (finding F13 in `docs/reviews/REOS-220.md`): the module has no NAT gateway, VPC endpoints or route tables, so tasks in the private subnets cannot pull the image or reach the queue, key service or secrets. Fix the module (and re-run the audit and the tests) before the first apply, not after.

### 20.2 Ordered steps (repeat for `eu` and `us`; the zones are independent, do `eu` first only if the owner says so)
1. `git checkout` the commit that CI is green on; confirm `python3 tools/infra_audit.py --validate` and `python3 tests/tools/test_infra.py` pass locally.
2. `cd infra/envs/<zone>` and `cp backend.hcl.example backend.hcl`; set `bucket` (the zone's state bucket), `key`, `region` (an `eu-`/`us-` region; the audit checks it). `backend.hcl` is not committed.
3. Authenticate as the Terraform role of **that zone's account** (`aws sts get-caller-identity` must show the expected account id and the zone's region before going on).
4. `terraform init -backend-config=backend.hcl`.
5. `terraform plan -var image=<digest> -var certificate_arn=<arn> -out=plan.tfplan`. Read the whole plan. Stop and fix the module on any error (provider rejections are expected). The plan must show **no resource outside the zone's region** and a `terraform_data.residency_guard`.
6. **Approval:** the owner (or the person they named in Q-220) reads the plan summary and the estimate, and writes "approved, plan <hash of plan.tfplan>" in the Jira story. Nobody applies without it.
7. `terraform apply plan.tfplan` (the saved plan, never a fresh one). The database (Multi-AZ) takes 20 to 40 minutes.
8. Record the outputs (`database_endpoint`, `load_balancer_dns_name`) in the story; create the DNS record for the domain pointing at the load balancer.
9. Fill the secret `<name>/app` (database host role password, connector client secrets) from the secret store by the person who holds them: never by Terraform variable.
10. Run `dotnet ReleaseMgmt.Api.dll residency-audit` with the stack configuration (`infra/stack-config/<zone>.json`) against the live paths, and `python3 tools/infra_audit.py`. Acceptance needs both clean.
11. Run the restore drill per region against the managed database (point-in-time restore into a **new** instance in the same region, measure time to usable and rows lost against the objectives in `docs/RESIDENCY.md` section 8) and record the numbers in the story. Delete the drill instance afterwards.
12. Record the first full month's bill against the estimate (`python3 tools/infra_cost.py`) and write the difference into `docs/RESIDENCY.md`.

### 20.3 Variables
| Variable | Where | Default | Who decides |
|---|---|---|---|
| `aws_region` | `envs/<zone>` | `us-east-1`, `eu-central-1` (must start with the zone) | owner (Q-220b) |
| `image` | `envs/<zone>` | none, required, digest-pinned | whoever builds the image |
| `certificate_arn` | `envs/<zone>` | none, required | domain owner |
| `active_color` | `envs/<zone>` | `blue` | release procedure (`docs/BLUE_GREEN.md`) |
| `db_instance_class`, `db_allocated_storage_gb`, `db_backup_retention_days`, `api_desired_count`, `log_retention_days` | module | `db.m7g.large`, 100, 14, 2, 90 | owner, after the first measurement |
| `enable_cdn` | `envs/<zone>` | us on, eu off | owner (`docs/RESIDENCY.md` section 6) |

### 20.4 Rollback and failure
- **A plan or apply that fails part way** leaves a partial stack and a state file that matches it. Fix the cause and re-plan; do not delete resources by hand. Do not run `terraform destroy` to "start again" (below).
- **Deletion protection is on** for the database and buckets are versioned and not force-destroyed: `destroy` will refuse, deliberately. To remove a stack the owner approves, in writing, turning protection off for that one apply. The final snapshot (`<name>-pg-final`) stays in the zone; KMS keys have a 30-day deletion window; secrets a 30-day recovery window. Data in a destroyed stack is recoverable only inside those windows.
- **A bad application release** is rolled back by traffic (`active_color`, `docs/BLUE_GREEN.md`), not by Terraform.
- **Stop the spend** (owner call): scale `api_desired_count` to 0 and stop nothing else; the Multi-AZ database and NAT are the bulk of the bill and cannot be paused without losing the "HA" claim. A full teardown follows the paragraph above.

### 20.5 Who approves what
Owner: the spend, the accounts, the region choice, the plan approval in step 6, any teardown. Person running Terraform: steps 1 to 5 and 7 to 8. Secret holder: step 9. Release Manager: nothing here until the first blue/green release.

### 20.6 Cost estimate
`python3 tools/infra_cost.py [--zone us|eu] [--json]` reads `infra/` and prints a monthly figure per region. Unit prices and usage are assumptions written in the script (list prices from memory, a flat EU multiplier, 100 GB egress, 500 GB storage, one NAT gateway), never a quote. Change the usage with `--nat-gateways`, `--egress-gb`, `--s3-gb`, `--log-gb`, `--waf-million-requests`, `--alb-lcu`, `--eu-multiplier`. Test: `python3 tests/tools/test_infra_cost.py`.

## 22. The .NET test suites on Postgres (REOS-226)

`REOS_TEST_PROVIDER=Postgres` with `REOS_PG_DSN=postgresql://<user>:<password>@<host>:5432/<db>` runs the Infrastructure and Api xUnit suites against Postgres 16 instead of SQLite (the database named in the DSN must exist; the harness clones a database per test class from it). Unset is the SQLite default, unchanged. Domain and DrDrill take no provider (Domain has no database, DrDrill rehearses SQLite file recovery), so they run the same either way.

**Locally.** Postgres needs `max_connections=3000` (one cloned database per Api host, pool of 12) and the Linux host `sysctl -w fs.inotify.max_user_instances=8192`. `fsync=off` makes it faster. Infrastructure takes about 2 minutes; the Api project several hours in one process, so slice it by class as CI does.

**CI.** `.github/workflows/dotnet-postgres.yml`: Ubuntu, 4 parts (`infrastructure`, `api-1`..`api-3`, the Api chunks come from `tools/test_chunks.py` exactly as in `ci.yml`), `fail-fast: false`. It runs on pull requests touching `src/`, `tests/`, `db/`, on pushes to main and nightly at 04:17 UTC. The Postgres server is started by a step (`docker run ... postgres:16 -c max_connections=3000`), not by `services:`, because GitHub service containers cannot be given a command. Chromium is not installed. **Not a required check yet** (`docs/QUESTIONS.md`, Q-226f); a failing part is a provider difference to fix, never a test to skip.

**What is skipped.** Only tests tagged `[SqliteOnlyFact]`/`[SqliteOnlyTheory]`, each with its reason, reported as Skipped (`dotnet test --filter "Category=SqliteOnly"` lists them). The complete list with reasons, and which are by design, is in `docs/reviews/REOS-226.md` (round 3).

## 23. Running on Postgres: collation, backups, upgrades, export (REOS-230)

**Collation (required).** Create the database byte ordered: `CREATE DATABASE reos TEMPLATE template0 ENCODING 'UTF8' LC_COLLATE 'C' LC_CTYPE 'C.UTF-8'` (or `initdb --locale=C`; a managed service: choose collation `C`). SQLite orders and compares text by bytes; a locale collation (`en_US.UTF-8`, the usual default) orders `ORDER BY Name` differently, so lists and the "by team and type" metrics would come out in another order than on SQLite and than the services' own in-memory ordinal sort (Q-198c). The start **checks it every time**: it logs a warning and keeps one open SyncAlert (source `SyncEngine`, kind `Mismatch`, key `postgres-collation`, shown on the alerts page and pushed over SignalR) while `datcollate` is not `C`, `POSIX` or `C.*`; the alert resolves at the first start after the database is recreated. The app does not refuse to start: moving a live database to another collation is a dump and restore, which is the operator's decision. CI creates its Postgres with `--locale=C`.

**Backups.** With `Db:Provider=Postgres` the built-in backup runs `pg_dump --format=custom` of the whole database into `Backup:Directory` (`releasemgmt-<time>.dump`, one `releasemgmt-nightly-<time>.dump` per UTC day), same cadence (15 minutes, or the durable queue with `Jobs:Queue:Backup`), same retention (rolling 2 days, nightly 30), same alert (`Backup/BackupFailed`) as SQLite. Each dump is checked with `pg_restore --list` and deleted if the check fails. It needs `pg_dump` and `pg_restore` of the **server's major version** on the PATH (a dump from a newer client may not restore into an older server) (or `Backup:Postgres:PgDump` and `Backup:Postgres:PgRestore`); a missing binary is a failed backup with that reason. The password goes to the child through `PGPASSWORD`, never on its command line. A dump is a consistent logical copy, **not point-in-time recovery**: where RPO matters, also run the database service's WAL archiving or PITR. Restore a dump into a new empty database with `pg_restore --no-owner --dbname <new database> <file>` (`PgBackupRunner.Restore` does the same after checking the file), start the app against it, then copy back the key ring, credentials and attachments as in section 7.

**Upgrades.** SQLite databases are upgraded by the numbered scripts in `db/upgrades` (section 8). The Postgres schema is generated from `db/schema.sql`, so its upgrade is generated too: with `Db:Postgres:Upgrade=Expand` a start on an older schema compares the live catalog with the schema this build generates and applies the difference in one transaction (new tables, columns, constraints, indexes, seed rows; every rule is dropped and re-created in file order), and writes the new schema hash. `Expand` refuses, and changes nothing, when the difference would remove or reshape anything the old build still uses (a dropped table, column or constraint, a changed column type) or when a new NOT NULL column has no default and its table has rows (it names each reason; give those rows a value, then start again). `Db:Postgres:Upgrade=Maintenance` also drops what the new schema no longer has: run it in a maintenance window, as for SQLite scripts 001 to 027. The default (unset) keeps the earlier behaviour: an older schema stops the start with the reason. Take a dump first.

**Tenant export.** Works on both providers. On Postgres the clean-instance check imports the archive into a scratch schema (`reos_verify_<id>`) of the same database, built from the same generated schema, and drops it afterwards; the role needs `CREATE` on the database. Tenant **deletion** and the audit **purge** are still SQLite-only (501 `NotSupportedOnProvider`, Q-230e).
