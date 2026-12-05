# Plans, entitlements and billing (REOS-203, D57)

D57: **a platform tier per tenant with included builder seats, unlimited approvers and viewers, and add-on modules (CAB, AI).** Prices are published; core features are never metered; there is no per-release pricing. Every number below is a **provisional default** (D57 says the price points are hypotheses: customer interviews first). They live in configuration (`Billing:*`), never in code, and the page `/pricing` renders them for anyone, signed in or not (`GET /api/v1/billing/prices`).

## What is sold

| | Team | Business | Enterprise |
|---|---|---|---|
| Workspaces | 1 | 5 | 50 |
| Builder seats included | 5 | 25 | 100 |
| Extra builder seat (a year) | USD 600 | USD 480 | USD 360 |
| Features | core governance | + executive analytics, audit export, single sign-on | + SCIM, regional data, SIEM streaming, SLA |
| Included modules | none | none | CAB |
| Price a year (a month) | USD 6,000 (600) | USD 20,000 (2,000) | USD 60,000 (6,000), **quoted** |

Add-ons (a year, per tenant): **CAB module** USD 2,400, **AI module** USD 1,200. **AI credit packs** (the one metered thing, on top of the AI module's included monthly allowance; 1 credit = 1 US cent of provider cost, `AiCredits`): 500 credits USD 50, 2,500 credits USD 225, 10,000 credits USD 800. A free trial is 14 days; a failed payment has a 7-day grace period. Currency USD.

**Builder seats are counted, not stored:** an active person who is an RTE, Release Manager or Governance Officer in a workspace of the tenant uses one seat (in several workspaces still one). **Approvers and viewers are free.** Core release governance is on every plan.

## Where the prices and limits are set

`src/ReleaseMgmt.Api/appsettings.json`, section `Billing` (a deployment overrides any key the usual way, e.g. `Billing__Plans__0__AnnualPriceCents`). A configured list **replaces** the default list; a missing list keeps the default (`BillingOptions.Default()`, kept equal to the shipped file by a test). A configuration that cannot work (no plans, a duplicate key or rank, an unknown floor plan, a pack with no credits, a bad currency) **stops the start** with every problem named.

| Key | Default | Meaning |
|---|---|---|
| `Billing:Enabled` | `false` | Off: nothing is limited and every module is allowed, exactly as before billing existed (self-hosted default). On: the tenant's subscription decides. |
| `Billing:Provider` | `sandbox` | The only provider adapter in this build (an in-process fake). Any other value stops the start: no real provider is called anywhere. |
| `Billing:Currency`, `TrialDays`, `GraceDays`, `TrialIncludesAddOns`, `FloorPlan` | `USD`, 14, 7, `true`, `team` | `FloorPlan`: whose limits apply to a tenant with no live plan. |
| `Billing:MaintenanceMinutes` | 15 | How often the worker applies due downgrades and switches off modules a plan no longer includes. |
| `Billing:Plans:*` | Team, Business, Enterprise | `Key`, `Name`, `Summary`, `Rank` (orders upgrades and downgrades), `MaxWorkspaces`, `IncludedBuilderSeats`, `Features`, `IncludedModules`, `AnnualPriceCents`, `MonthlyPriceCents`, `ExtraSeatAnnualCents`, `ExtraSeatMonthlyCents`, `SelfService`. Money is integer cents. |
| `Billing:AddOns:*` | cab, ai | `ModuleKey`, `AnnualPriceCents`, `MonthlyPriceCents`. |
| `Billing:CreditPacks:*` | three packs | `Key`, `Name`, `Credits`, `PriceCents`. |

## How it behaves

- **Phases** (read from the stored state and the clock, never stored): *None* (nothing bought), *Trial*, *TrialEnded*, *Active*, *Grace* (a payment failed, everything still works until the grace date), *Lapsed* (grace ended unpaid), *Canceled*. Outside a held plan (None, TrialEnded, Lapsed, Canceled) the **floor plan's limits** apply and no add-on is entitled; the core product keeps working and **nothing already in use is switched off by a limit**: a limit only stops an *addition*.
- **Limits** (checked inside the service's own transaction, with a 422 that names the limit, what is used and the way up): a new workspace, a new builder (adding a person, changing a role from Viewer, creating the account), and the plan features single sign-on and SCIM. The message names the next plan that fits and whether seats can be bought.
- **Upgrade** applies at once and is charged the difference of the price list. **Downgrade** is refused with exactly what to remove if what is in use does not fit; otherwise it is scheduled for the end of the paid period (a trial downgrades at once); a scheduled downgrade that no longer fits when the day comes is cancelled, audited and raised as an alert, and the larger plan stays.
- **Modules follow the plan:** enabling a module asks the plan (`IModuleEntitlements`, now `PlanModuleEntitlements`); cancelling an add-on, a trial that ended, a lapsed or cancelled plan and a downgrade switch the module off in every workspace of the tenant (audited `DisableByPlan`, data kept).
- **Credit packs** are bought for one workspace, need the AI module, and are granted exactly once when the invoice is Paid (`AiCreditPacks`, `Source = Billing`, `Reference` = the invoice reference).
- **Provider events** arrive at `POST /api/billing/v1/events` (anonymous; the signature is the credential), are recorded once per `(provider, event id)`, find their tenant by the subscription they name (never by the request), and an event for a subscription we do not have answers 404 and raises a `Webhook/Mismatch` alert; a bad signature is 401 and a `Webhook/AuthFailed` alert. `POST /api/v1/billing:reconcile` repairs a missed event from the provider's own invoice list, with the same code and audit as the event.
- **Everything is audited** in the tenant's audit trail: `Subscription` (StartTrial, Subscribe, Upgrade, SchedulePlanChange, CancelPlanChange, ApplyScheduledChange, ScheduledChangeBlocked, SetExtraSeats, PaymentFailed, PaymentRecovered, Cancel, CanceledByProvider, Reconcile), `SubscriptionAddOn` (Add, Cancel), `BillingInvoice` (CreditPackPurchased), `WorkspaceModule` (DisableByPlan).

## Tables (upgrade 035) and the provider seam

`TenantSubscriptions` (one live subscription per tenant), `TenantAddOns`, `BillingInvoices`, `BillingEvents`; 21 triggers (canceled and paid are final; what was sold never changes; one event, one record; nothing deleted; tenant rules) and 5 indexes; all carry `TenantId` and no `WorkspaceId` (`docs/TENANCY.md`). `IBillingProvider` (`src/ReleaseMgmt.Domain/Billing/BillingProvider.cs`) is the seam; `SandboxBillingProvider` is the fake with controls for a declined card, an open invoice, a failed renewal, a missed webhook and a provider-side cancellation. A real adapter keeps its keys in the secret store (CLAUDE.md rule 11).

Judgement calls and what is not built: `docs/QUESTIONS.md`, Q-203.
