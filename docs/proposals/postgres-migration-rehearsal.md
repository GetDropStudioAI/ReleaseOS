# SQLite to Postgres migration report

Source `big.db` into schema `mig_861_8`

**Result: zero differences.** 22146 rows in 112 tables; 304 of 304 foreign keys validated; 292 triggers; 256 indexes; 5 audit chain(s) verified on both engines.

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
| AuditEvents | 20476 | 20476 | `6d6a6c332e2a283e` | `6d6a6c332e2a283e` | yes |
| Baselines | 40 | 40 | `5dbf80503d0aaad7` | `5dbf80503d0aaad7` | yes |
| Blockers | 9 | 9 | `16039b5c04fb4650` | `16039b5c04fb4650` | yes |
| BundledProducts | 103 | 103 | `528456ea71cf2906` | `528456ea71cf2906` | yes |
| CabAgendaItems | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CabAttendees | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CabDecisions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CabMeetingSeries | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CabMeetings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CatalogServices | 3 | 3 | `848683b6fe4a44d1` | `848683b6fe4a44d1` | yes |
| ChangeRecords | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ChangeRequests | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ChecklistTasks | 133 | 133 | `57f2b80f072c2b41` | `57f2b80f072c2b41` | yes |
| Clients | 12 | 12 | `9c3cfa48359c89ba` | `9c3cfa48359c89ba` | yes |
| CommDispatches | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CommSchedule | 66 | 66 | `dfc5efac107b72d4` | `dfc5efac107b72d4` | yes |
| CommTemplateLibrary | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| CommTemplates | 66 | 66 | `23fd4d77f159848e` | `23fd4d77f159848e` | yes |
| ConnectorState | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| DeploymentControlActions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| DeploymentEvents | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| DeploymentWindows | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Deployments | 8 | 8 | `0ef19a1a5d1e4d74` | `0ef19a1a5d1e4d74` | yes |
| EmailOutbox | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| EmailSuppressions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Environments | 6 | 6 | `e8bad3502ddff965` | `e8bad3502ddff965` | yes |
| ExecDigestRecipients | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ExecDigestSends | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ExecDigestSettings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ExportJobs | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ExternalLinks | 6 | 6 | `1480eff3fba4b0e0` | `1480eff3fba4b0e0` | yes |
| FreezeOverrides | 2 | 2 | `2f70fbcca6f2cc42` | `2f70fbcca6f2cc42` | yes |
| FreezeWindows | 3 | 3 | `405830df73c5687d` | `405830df73c5687d` | yes |
| GateTransitions | 250 | 250 | `d57d08c62ddde5dd` | `d57d08c62ddde5dd` | yes |
| GateWaivers | 5 | 5 | `8576c4f296d3c865` | `8576c4f296d3c865` | yes |
| GitHubInstallations | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GitHubManifestItems | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| GitHubManifests | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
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
| KnownIssues | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| MetricRollups | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| MetricSamples | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| MetricSnapshots | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| MilestoneDependencies | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| NotificationPreferences | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Notifications | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ParsePreviews | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| PirActions | 6 | 6 | `583d14fd988a38ab` | `583d14fd988a38ab` | yes |
| PostImplementationReviews | 8 | 8 | `ec45cd1d87bb47c9` | `ec45cd1d87bb47c9` | yes |
| ReleaseClientDates | 18 | 18 | `fc455f9166635103` | `fc455f9166635103` | yes |
| ReleaseTrains | 42 | 42 | `a28156772b79ef90` | `a28156772b79ef90` | yes |
| ReleaseTypes | 12 | 12 | `764555c7543b16d3` | `764555c7543b16d3` | yes |
| ReleaseVersions | 9 | 9 | `1345a0a8953a5cc6` | `1345a0a8953a5cc6` | yes |
| RunbookRuns | 36 | 36 | `56d6384764b014a9` | `56d6384764b014a9` | yes |
| RunbookSteps | 232 | 232 | `0d4960353b927321` | `0d4960353b927321` | yes |
| ScheduledReportRecipients | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ScheduledReportSends | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ScheduledReports | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ServiceNowCabObservations | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ServiceNowChanges | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ServiceNowWritebackSettings | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| SessionRevocations | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| StageGates | 132 | 132 | `3c6e6bcd91679442` | `3c6e6bcd91679442` | yes |
| StepDependencies | 168 | 168 | `6efeaa255bc1a5fe` | `6efeaa255bc1a5fe` | yes |
| StepExecutions | 216 | 216 | `703abcbcb46b359d` | `703abcbcb46b359d` | yes |
| SyncAlerts | 1 | 1 | `b027a718d7032a98` | `b027a718d7032a98` | yes |
| TeamMembers | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Teams | 6 | 6 | `e377aa83e0316d19` | `e377aa83e0316d19` | yes |
| TemplateCommSchedule | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TemplateGates | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TemplateMilestones | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TemplateSteps | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TemplateTasks | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| ThresholdBreaches | 5 | 5 | `63a87234b84f6394` | `63a87234b84f6394` | yes |
| TrainEnvironments | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TrainMilestones | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| TrainTemplates | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| UserSessionState | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Users | 5 | 5 | `e5c0e12b26547479` | `e5c0e12b26547479` | yes |
| WebhookDeliveries | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| WebhookDeliveryAttempts | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| WebhookDestinations | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| WebhookSubscriptions | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| WorkspaceMembers | 15 | 15 | `ffd12c4f052fb0d4` | `ffd12c4f052fb0d4` | yes |
| WorkspaceModules | 0 | 0 | `0000000000000000` | `0000000000000000` | yes |
| Workspaces | 5 | 5 | `fe3ea638745390ec` | `fe3ea638745390ec` | yes |

| Audit chain | Sealed rows | SQLite | Postgres |
|---|---:|---|---|
| default | 0 | Verified | Verified |
| loadws | 20000 | Verified | Verified |
| sealed1 | 300 | Verified | Verified |
| ws-cards | 0 | Verified | Verified |
| ws-pay | 0 | Verified | Verified |
