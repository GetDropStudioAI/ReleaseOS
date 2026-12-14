# SQLite to Postgres migration report

Source `big.db` into schema `mig_2487_8`

**Result: zero differences.** 22147 rows in 143 tables; 466 of 466 foreign keys validated; 576 triggers; 340 indexes; 5 audit chain(s) verified on both engines.

| Table | Source rows | Target rows | Source digest | Target digest | Equal |
|---|---:|---:|---|---|---|
| AffectedCIs | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| AiActions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| AiAllowancePeriods | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| AiCreditPacks | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| AiUsageLedger | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| AiWorkspaceSettings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ApiTokens | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ApprovalDecisions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ApprovalPolicies | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ApprovalPolicyRequirements | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Approvals | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Attachments | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| AuditChainHeads | 2 | 2 | `69788c33a6efefd1` | `69788c33a6efefd1` | yes |
| AuditEvents | 20476 | 20476 | `605bd245cac71421` | `605bd245cac71421` | yes |
| Baselines | 40 | 40 | `59db476f397d636e` | `59db476f397d636e` | yes |
| BillingEvents | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| BillingInvoices | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Blockers | 9 | 9 | `16039b5c04fb4650` | `16039b5c04fb4650` | yes |
| BundledProducts | 103 | 103 | `528456ea71cf2906` | `528456ea71cf2906` | yes |
| CabAgendaItems | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CabAttendees | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CabDecisions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CabMeetingSeries | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CabMeetings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CatalogServices | 3 | 3 | `51d067a90026ddd9` | `51d067a90026ddd9` | yes |
| ChangeRecords | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ChangeRequests | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ChecklistTasks | 133 | 133 | `57f2b80f072c2b41` | `57f2b80f072c2b41` | yes |
| Clients | 12 | 12 | `306fa13c5767a328` | `306fa13c5767a328` | yes |
| CommDispatches | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CommSchedule | 66 | 66 | `dfc5efac107b72d4` | `dfc5efac107b72d4` | yes |
| CommTemplateLibrary | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CommTemplates | 66 | 66 | `23fd4d77f159848e` | `23fd4d77f159848e` | yes |
| ConnectorState | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| DeploymentControlActions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| DeploymentEvents | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| DeploymentWindows | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Deployments | 8 | 8 | `873aadb70d1d24ff` | `873aadb70d1d24ff` | yes |
| EmailOutbox | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| EmailSuppressions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Environments | 6 | 6 | `b1caf5cffd5f7f59` | `b1caf5cffd5f7f59` | yes |
| ExecDigestRecipients | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ExecDigestSends | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ExecDigestSettings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ExportJobs | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ExternalLinks | 6 | 6 | `1480eff3fba4b0e0` | `1480eff3fba4b0e0` | yes |
| FreezeOverrides | 2 | 2 | `2f70fbcca6f2cc42` | `2f70fbcca6f2cc42` | yes |
| FreezeWindows | 3 | 3 | `d7cd2670fe61736f` | `d7cd2670fe61736f` | yes |
| GateTransitions | 250 | 250 | `d57d08c62ddde5dd` | `d57d08c62ddde5dd` | yes |
| GateWaivers | 5 | 5 | `8576c4f296d3c865` | `8576c4f296d3c865` | yes |
| GitHubInstallations | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GitHubManifestItems | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GitHubManifests | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GitHubProtectionApps | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GitHubProtectionDecisions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GitHubProtectionRules | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GitHubPullRequests | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GitHubRepositories | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GitHubTags | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GoNoGoConditions | 2 | 2 | `3a078fcab8176b6c` | `3a078fcab8176b6c` | yes |
| GoNoGoDecisions | 38 | 38 | `825063c45402a6f3` | `825063c45402a6f3` | yes |
| Holidays | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| IcsTokens | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| IdempotencyKeys | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ImportJobs | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| InboundWebhookDeliveries | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| InboundWebhookEndpoints | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| IngestKeys | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| JiraWritebackSettings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| JiraWritebacks | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| JobSchedules | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Jobs | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| KnownIssues | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| MetricRollups | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| MetricSamples | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| MetricSnapshots | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Microsoft365Items | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Microsoft365Settings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| MilestoneDependencies | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| NotificationPreferences | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Notifications | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| OffboardingChecklistItems | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ParsePreviews | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| PirActions | 6 | 6 | `7d2b9b7fb1cbd269` | `7d2b9b7fb1cbd269` | yes |
| PostImplementationReviews | 8 | 8 | `e85ff2ebf77e008e` | `e85ff2ebf77e008e` | yes |
| ReleaseClientDates | 18 | 18 | `8b262918182dac98` | `8b262918182dac98` | yes |
| ReleaseTrains | 42 | 42 | `20cde0aa219dc796` | `20cde0aa219dc796` | yes |
| ReleaseTypes | 12 | 12 | `a5d0c57807bb9db8` | `a5d0c57807bb9db8` | yes |
| ReleaseVersions | 9 | 9 | `91373993e7597a7f` | `91373993e7597a7f` | yes |
| RunbookRuns | 36 | 36 | `56d6384764b014a9` | `56d6384764b014a9` | yes |
| RunbookSteps | 232 | 232 | `0d4960353b927321` | `0d4960353b927321` | yes |
| ScheduledReportRecipients | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ScheduledReportSends | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ScheduledReports | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ScimGroupMembers | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ScimGroups | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ScimTokens | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ScimUsers | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| SecretAccessLog | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ServiceNowCabObservations | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ServiceNowChanges | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ServiceNowWritebackSettings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| SessionRevocations | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| SlackConnections | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| SlackEvents | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| SlackMessages | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| SlackUserLinks | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| SsoAssertionReplays | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| StageGates | 132 | 132 | `3c6e6bcd91679442` | `3c6e6bcd91679442` | yes |
| StepDependencies | 168 | 168 | `6efeaa255bc1a5fe` | `6efeaa255bc1a5fe` | yes |
| StepExecutions | 216 | 216 | `703abcbcb46b359d` | `703abcbcb46b359d` | yes |
| SyncAlerts | 1 | 1 | `45b5b4a8089d0807` | `45b5b4a8089d0807` | yes |
| TeamMembers | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Teams | 6 | 6 | `a77e26d6625bc075` | `a77e26d6625bc075` | yes |
| TemplateCommSchedule | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TemplateGates | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TemplateMilestones | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TemplateSteps | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TemplateTasks | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TenantAddOns | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TenantDeletionCertificates | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TenantExports | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TenantGroupRoleMappings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TenantIdentityProviders | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TenantIdpCertificates | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TenantKeys | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TenantLegalHolds | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TenantOffboardings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TenantSubscriptions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Tenants | 1 | 1 | `ca70c28a8ef0a931` | `ca70c28a8ef0a931` | yes |
| ThresholdBreaches | 5 | 5 | `ebb2fa339e91908d` | `ebb2fa339e91908d` | yes |
| TrainEnvironments | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TrainMilestones | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TrainTemplates | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| UserSessionState | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Users | 5 | 5 | `16c35186d99c2cf4` | `16c35186d99c2cf4` | yes |
| WebhookDeliveries | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| WebhookDeliveryAttempts | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| WebhookDestinations | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| WebhookSubscriptions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| WorkspaceMembers | 15 | 15 | `da4f88061af4402d` | `da4f88061af4402d` | yes |
| WorkspaceModules | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Workspaces | 5 | 5 | `f6b35d121dbef72e` | `f6b35d121dbef72e` | yes |

| Audit chain | Sealed rows | SQLite | Postgres |
|---|---:|---|---|
| default | 0 | Verified | Verified |
| loadws | 20000 | Verified | Verified |
| sealed1 | 300 | Verified | Verified |
| ws-cards | 0 | Verified | Verified |
| ws-pay | 0 | Verified | Verified |
