# Sub-processors (REOS-222)

Every external service the application can call, what data goes to it, where it can run, and the state of the agreement. **No agreement below is signed. Signing is a legal and owner task; nothing here claims one is.** This file is the working inventory behind the published list in `docs/RESIDENCY.md` section 5 (the audit `tools/infra_audit.py` keeps the two in step with the code's outbound hosts). The questions only the owner can answer are `Q-222a` to `Q-222g` in `docs/QUESTIONS.md`.

"Config key" is where the endpoint is set. "Enforced by" is the code that refuses a wrong-region endpoint when `Residency:Enabled` is true (`ResidencyPolicy.EnsureEndpointAllowed`, `ResidencyPolicy.AuditEndpoints`, and `tools/infra_audit.py` on `infra/stack-config/*.json`).

## Services that carry tenant content and have a per-region endpoint

| Service | Used when | Data sent | Region options | Config key (default = today's endpoint) | EU endpoint | Enforced by | Agreement status |
|---|---|---|---|---|---|---|---|
| Email, SendGrid | `Notifications:Email:Provider=SendGrid` and email enabled (default provider is SMTP to an operator relay) | Recipient address, release title and key, decision text, calendar invites, report attachments | US (`api.sendgrid.com`); EU through a regional (EU) subuser: `api.eu.sendgrid.com` | `Notifications:Email:ApiBase`, default `https://api.sendgrid.com`; approved hosts `Residency:Endpoints:<region>:Email:SendGrid` | Built in as the EU default host. **Works only with an EU-regional SendGrid account**: unverified, Q-222a | Start-up guard refuses an EU stack whose ApiBase is not an approved host; `infra/stack-config/eu.json` sets the EU host | **Not signed, owner action** |
| Email, SMTP relay | `Notifications:Email:Provider=Smtp` (default) | Same as above | Wherever the operator runs the relay | `Notifications:Email:Smtp:Host` | Operator's own EU relay | **Not checked by code**: the host is an operator-chosen name, not a provider endpoint. Operations control (Q-222c) | The operator's own contract, **not signed, owner action** |
| AI, Anthropic (Messages and Batches API) | Workspace opted in to AI and `Ai:Provider` is not `fake`. Off by default | Prompt content after redaction (release, risk and readiness text the workspace allows) | US (`api.anthropic.com`). **No EU endpoint is approved**: the vendor's regional options (data residency at the vendor, or a cloud provider's EU region) need the owner's decision | `Ai:Anthropic:BaseUrl`, default `https://api.anthropic.com`; approved hosts `Residency:Endpoints:<region>:Ai:Anthropic` | **None by default.** An EU stack refuses the AI call before any request leaves (no approved host). Set the EU host once chosen (Q-222b) | `AnthropicAiClient` guard at call time; start-up guard refuses an explicit non-approved `Ai:Anthropic:BaseUrl` | **Not signed, owner action** |

## Hosting and platform

| Service | Used for | Data | Region options | Where configured | Enforced by | Agreement status |
|---|---|---|---|---|---|---|
| Amazon Web Services (compute, Postgres, cache, queue, key service, WAF, logs) | Hosting the regional stacks | All tenant data | US `us-east-1`, EU `eu-central-1` (Multi-AZ inside the region) | `infra/envs/{us,eu}` | `tools/infra_audit.py` (one region per stack, no replication or copy) | **Not signed, owner action**; the choice of AWS itself is open (Q-204b) |
| Object storage (S3: attachments, backups, log buckets) | Attachments, backups, load balancer logs | Uploaded files, backup copies, request logs | Same region as the stack, single-region keys | `infra/modules/region` (`Attachments:Directory`, `Backup:Directory` are mounts of the region's buckets) | Residency policy paths and infra audit (versioning, lifecycle, no replication) | Covered by the AWS agreement: **not signed, owner action** |
| CloudFront CDN (optional) | Static web assets only | No tenant data; visitor IP addresses reach edge locations | Edge locations are global; `PriceClass_100`; off in the EU stack | `enable_cdn` in `infra/envs/*` | Infra audit (the list must agree with `enable_cdn`) | Covered by the AWS agreement: **not signed, owner action**; whether edge IP processing outside the EU is acceptable is open |

## Customer-directed connectors

The customer connects its own account and chooses what is sent. The call leaves from the tenant's stack; the customer's account region is the customer's. These are not endpoints the residency policy can approve (the customer picks the account), so they carry no `Residency:Endpoints` entry. The agreement is between the customer and the vendor; ReleaseOS needs a documented position on whether it is a sub-processor of the customer for these (Q-222d).

| Service | Hosts the code calls | Data | Region options | Config key | Agreement status |
|---|---|---|---|---|---|
| Jira (Atlassian Cloud) | `api.atlassian.com`, `auth.atlassian.com`, the customer's `*.atlassian.net` | Issue keys, fields mapped by the customer, write-back comments and fields | Atlassian data residency is the customer's setting | `Connectors:Jira:Writeback:ApiBase`, `AuthBase` | **Not signed, owner action** |
| ServiceNow | The customer's instance host | Change numbers and mapped fields, write-back | The customer's instance | Connector settings (per customer) | **Not signed, owner action** |
| GitHub | `api.github.com`, or a GitHub Enterprise Server host | Repository, pull request and check metadata read; branch-protection reads | github.com is US; Enterprise Cloud with data residency or a self-hosted server is the customer's choice | `GitHub:ApiBaseUrl`, `GitHub:AllowedHosts` | **Not signed, owner action** |
| Slack | `slack.com`, `hooks.slack.com` (response URLs) | Notification text, slash-command replies | The customer's workspace | `Slack:ApiBaseUrl`, `Slack:ResponseHosts` | **Not signed, owner action** |
| Microsoft 365 (Graph, sign-in) | `graph.microsoft.com`, `login.microsoftonline.com` | Calendar events, users and groups read, mail the customer maps | The customer's tenant geography | Microsoft 365 connector settings | **Not signed, owner action** |

## Not built (rows to add when they exist)
Payment processor (REOS-203 has only the `sandbox` adapter), support desk, product analytics, error reporting. None is called today.

## What the code guarantees, and what it cannot
- With `Residency:Enabled`, an EU stack **refuses to start** with an email provider endpoint that is not on its approved list, and **refuses an AI call** (final, not retried, before any request is made) to a host that is not on its list. The EU list for AI is empty until the owner approves a path. A self-hosted install (`Residency:Enabled=false`) is unaffected: nothing is checked and today's endpoints stay the defaults.
- The check is on the **host name** the configuration points at. It cannot tell where a vendor processes data behind a name: that is what the agreement and the vendor's regional account setting are for (for SendGrid, the account must really be EU-regional; a US account called through the EU host is the vendor's decision, not a thing this code can see).
- An SMTP relay and every customer-directed connector are outside the endpoint check by design.
